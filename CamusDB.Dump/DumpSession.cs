
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;
using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>
/// Runs the dump over every selected database, one connection each, and decides where the output goes:
/// a single stream (standard output or <c>--output</c>) that holds every database one after another, or
/// one file per database under <c>--output-directory</c>.
/// </summary>
internal sealed class DumpSession
{
    /// <summary>
    /// Names Windows resolves to a device rather than to a file, whatever extension follows them. A
    /// database called <c>NUL</c> would otherwise be dumped to <c>NUL.sql</c>, which discards every byte.
    /// </summary>
    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Where the <c>CREATE USER</c> statements go under <c>--output-directory</c>, before the extension.</summary>
    private const string UsersFileName = "users";

    /// <summary>Where the <c>GRANT</c> statements go under <c>--output-directory</c>, before the extension.</summary>
    private const string GrantsFileName = "grants";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Options opts;

    /// <summary>Written at the end to standard error, so warnings survive a dump sent to standard output.</summary>
    private readonly List<(string Database, DumpWarnings Warnings)> collected = [];

    /// <summary>
    /// What the account export leaves out (see <see cref="UserDumper"/>). Kept apart from the databases, because
    /// it belongs to none of them, and each warning names its account. Written at the end with the others.
    /// </summary>
    private readonly DumpWarnings accountWarnings;

    /// <summary>What the choice of databases has to say. It belongs to the run, not to one database.</summary>
    private readonly DumpWarnings databaseListWarnings;

    /// <summary>Guards the shared-directory warning, which belongs in the output once per run.</summary>
    private bool directoryWarned;

    /// <summary>Whether every output — the file, the files under the directory, or standard output — is gzip.</summary>
    private bool gzip;

    /// <summary>The extension of each file written under <c>--output-directory</c>.</summary>
    private string FileExtension => gzip ? ".sql.gz" : ".sql";

    public DumpSession(Options opts)
    {
        this.opts = opts;
        accountWarnings = new DumpWarnings(opts.Strict);
        databaseListWarnings = new DumpWarnings(opts.Strict);
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        // A single stream is opened once and shared by every database; one file per database is opened
        // inside the loop instead, and null here marks that mode.
        TextWriter? shared = null;

        try
        {
            if (!string.IsNullOrEmpty(opts.Output) && !string.IsNullOrEmpty(opts.OutputDirectory))
                throw new DumpException("--output and --output-directory cannot both be given.");

            gzip = ResolveCompression();

            // Fixed before the first statement goes out, so every table of every database is read at the
            // same instant rather than at whatever moment its own scan happened to start.
            PointInTime? pointInTime = PointInTime.Resolve(opts);

            List<string> databases = await DatabaseCatalog.ResolveAsync(opts, databaseListWarnings, cancellationToken).ConfigureAwait(false);

            // Read before any output file is opened, so a run that cannot read the accounts fails
            // before it writes a dump that would be missing them.
            UserExport? users = opts.AllUsers || opts.Users.Any()
                ? await UserDumper.FetchAsync(opts, accountWarnings, cancellationToken).ConfigureAwait(false)
                : null;

            if (users is not null && !string.IsNullOrEmpty(opts.OutputDirectory))
                RequireExportFileNamesFree(databases, FileExtension);

            if (string.IsNullOrEmpty(opts.OutputDirectory))
                shared = OpenSharedOutput();

            if (DumpProgress.IsWanted(opts))
            {
                // Everything that writes to the terminal on its own goes first. Written while the bars
                // redraw, the password prompt and the warnings are torn apart by them.
                ConnectionFactory.Prepare(opts);

                if (!string.IsNullOrEmpty(opts.OutputDirectory))
                    CreateOutputDirectory(opts.OutputDirectory);

                await DumpProgress.RunAsync(
                    progress => WriteDumpAsync(databases, pointInTime, users, shared, progress, cancellationToken))
                    .ConfigureAwait(false);
            }
            else
            {
                await WriteDumpAsync(databases, pointInTime, users, shared, DumpProgress.None, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (DumpException exception)
        {
            await Console.Error.WriteLineAsync("camus-dump: " + exception.Message).ConfigureAwait(false);
            return 1;
        }
        // Not labelled a server error: from CamusDB.Client 0.12 the driver raises some of these itself,
        // before anything is sent — CADB0519 refuses credentials bound for a plaintext remote endpoint.
        catch (CamusException exception)
        {
            await Console.Error.WriteLineAsync($"camus-dump: error {exception.Code}: {exception.Message}").ConfigureAwait(false);

            if (Hint(exception) is { } hint)
                await Console.Error.WriteLineAsync("camus-dump: " + hint).ConfigureAwait(false);

            return 1;
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync("camus-dump: cancelled.").ConfigureAwait(false);
            return 1;
        }
        // Everything else — a gRPC RpcException, an IOException on the output file, an
        // UnauthorizedAccessException on the output directory — used to escape as a stack trace, which
        // in a cron pipeline buries the real failure and skips the clean exit code below. The type name
        // is kept in the message so a genuine defect is still recognisable.
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync($"camus-dump: {exception.GetType().Name}: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            if (shared is not null)
            {
                await shared.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                if (!ReferenceEquals(shared, Console.Out))
                    await shared.DisposeAsync().ConfigureAwait(false);
            }

            ReportWarnings();
        }

        return 0;
    }

    /// <summary>
    /// Writes the accounts, every database, and the grants, in that order, to <paramref name="shared"/>
    /// or, when it is null, to one file each under <c>--output-directory</c>.
    /// </summary>
    private async Task WriteDumpAsync(
        List<string> databases,
        PointInTime? pointInTime,
        UserExport? users,
        TextWriter? shared,
        DumpProgress progress,
        CancellationToken cancellationToken)
    {
        // Accounts come first: a GRANT needs its account, and so does anything else granted later.
        if (users is not null)
        {
            if (shared is not null)
                users.WriteUsers(shared);
            else
                await WriteExportFileAsync(UsersFileName, users.WriteUsers).ConfigureAwait(false);
        }

        foreach (string database in databases)
        {
            DumpWarnings warnings = new(opts.Strict);
            collected.Add((database, warnings));

            progress.DatabaseStarted(database);

            TextWriter output = shared ?? OpenDatabaseFile(database);

            try
            {
                await DumpDatabaseAsync(database, pointInTime, output, warnings, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                if (!ReferenceEquals(output, shared))
                    await output.DisposeAsync().ConfigureAwait(false);
            }

            progress.DatabaseCompleted();
        }

        // Grants come last: each one resolves its object to an immutable id, so the database or the
        // table it covers has to exist by the time it runs.
        if (users is not null)
        {
            if (shared is not null)
                users.WriteGrants(shared);
            else
                await WriteExportFileAsync(GrantsFileName, users.WriteGrants).ConfigureAwait(false);
        }
    }

    private async Task DumpDatabaseAsync(
        string database,
        PointInTime? pointInTime,
        TextWriter output,
        DumpWarnings warnings,
        DumpProgress progress,
        CancellationToken cancellationToken)
    {
        EditionConnection opened = await EditionCatalog.OpenAsync(opts, DatabaseSelector.Parse(database), cancellationToken).ConfigureAwait(false);
        await using CamusConnection connection = opened.Connection;

        // With --no-data there are no rows to read, at any instant.
        if (!opts.NoData)
            EditionCatalog.CheckPointInTime(opened.Selector, opened.Edition, pointInTime, warnings);

        // After the check, which can stop the dump: the note says what the dump holds.
        EditionCatalog.NoteSelection(opened, warnings);

        // A dump spanning several tables is only self-consistent if every table is read from the same
        // snapshot; a serializable read-only transaction gives that without taking locks against writers.
        // It covers one database: a transaction belongs to the connection, and each database has its own.
        CamusTransaction? transaction = opts.SingleTransaction
            ? await connection.BeginTransactionAsync(CamusTransactionOptions.Snapshot).ConfigureAwait(false)
            : null;

        try
        {
            Dumper dumper = new(connection, transaction, opts, opened.Selector, pointInTime, output, warnings, progress);

            await dumper.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (transaction is not null)
            {
                // The dump wrote nothing, so the snapshot is released rather than committed.
                await transaction.RollbackAsync().ConfigureAwait(false);
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Refuses an <c>--output-directory</c> run where a database would be dumped to the same file as the
    /// accounts or the grants. Both are written as <c>&lt;name&gt;.sql</c> in one directory, so a
    /// database called <c>users</c> and the account export claim the same name, and one would overwrite
    /// the other. The comparison ignores case, because so do several file systems.
    /// </summary>
    /// <exception cref="DumpException">A selected database is named after an export file.</exception>
    private static void RequireExportFileNamesFree(List<string> databases, string extension)
    {
        foreach (string database in databases)
        {
            if (!string.Equals(database, "users", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(database, "grants", StringComparison.OrdinalIgnoreCase))
                continue;

            throw new DumpException(
                $"the database '{database}' and the account export would both be written to " +
                $"'{database}{extension}' under --output-directory, and one would overwrite the other. " +
                "Dump that database on its own with --database and --output, or export the accounts in a " +
                "separate run.");
        }
    }

    /// <summary>
    /// Writes one of the two account files under <c>--output-directory</c>, with the same permissions and
    /// the same symbolic-link refusal as a database file.
    /// </summary>
    private async Task WriteExportFileAsync(string fileName, Action<TextWriter> write)
    {
        CreateOutputDirectory(opts.OutputDirectory!);

        TextWriter output = OpenDumpFile(Path.Combine(opts.OutputDirectory!, fileName + FileExtension));

        try
        {
            write(output);
        }
        finally
        {
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Decides whether the dump is gzip. An explicit <c>--compress</c> wins; without it, an
    /// <c>--output</c> name that ends in <c>.gz</c> asks for gzip, because a plain dump under that name
    /// is a file every tool that reads it gets wrong.
    /// </summary>
    /// <exception cref="DumpException">The method is unknown, or gzip would go to a terminal.</exception>
    private bool ResolveCompression()
    {
        switch (opts.Compress?.Trim().ToLowerInvariant())
        {
            case null or "":
                return opts.Output?.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) == true;

            case "none":
                return false;

            case "gzip":
                break;

            default:
                throw new DumpException($"unknown --compress method '{opts.Compress}'. Use gzip or none.");
        }

        // Compressed bytes on a terminal are noise at best, and at worst escape sequences the terminal
        // acts on.
        if (string.IsNullOrEmpty(opts.Output) && string.IsNullOrEmpty(opts.OutputDirectory) && !Console.IsOutputRedirected)
            throw new DumpException(
                "a compressed dump is not written to a terminal. Redirect standard output to a file or a pipe, or pass --output.");

        return true;
    }

    /// <summary>
    /// The stream every database goes to when there is only one: <c>--output</c>, or standard output.
    /// Standard output is gzip-wrapped like a file, and gets a writer of its own so that disposing it
    /// writes the gzip trailer.
    /// </summary>
    private TextWriter OpenSharedOutput()
    {
        if (!string.IsNullOrEmpty(opts.Output))
            return OpenDumpFile(opts.Output);

        return gzip ? CreateWriter(Console.OpenStandardOutput()) : Console.Out;
    }

    /// <summary>
    /// The <c>&lt;database&gt;.sql</c> file a database is dumped to under <c>--output-directory</c>. The name
    /// comes from the server, so it is checked against the file system's rules rather than trusted to be a
    /// usable — or contained — file name.
    /// </summary>
    private TextWriter OpenDatabaseFile(string database)
    {
        if (database.Length == 0
            || database is "." or ".."
            || database.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || database.Contains(Path.DirectorySeparatorChar)
            || database.Contains(Path.AltDirectorySeparatorChar)
            || WindowsDeviceNames.Contains(database)
            || database.EndsWith('.')
            || database.EndsWith(' '))
        {
            throw new DumpException(
                $"database '{database}' cannot be written under --output-directory: its name is not a usable file name. " +
                "Exclude it with --exclude-database, or dump it on its own with --database and --output.");
        }

        CreateOutputDirectory(opts.OutputDirectory!);

        return OpenDumpFile(Path.Combine(opts.OutputDirectory!, database + FileExtension));
    }

    /// <summary>
    /// Creates <c>--output-directory</c> so that only its owner can list or read it, and warns when a
    /// directory that already exists is writable by anybody else. That is the condition the file guards
    /// in <see cref="OpenDumpFile"/> exist for: another local user who can write into the directory can
    /// place a name there before the dump does.
    /// </summary>
    private void CreateOutputDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (directoryWarned)
            return;

        UnixFileMode mode = File.GetUnixFileMode(path);

        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0)
            return;

        directoryWarned = true;

        Console.Error.WriteLine(
            $"camus-dump: warning: '{path}' is writable by other users. A dump holds every row of the " +
            "database. Write it to a directory only its owner can write to.");
    }

    /// <summary>
    /// Opens a dump file for writing, with restrictive permissions and no symbolic link followed.
    ///
    /// <para>A dump holds the whole database, so the file is created readable and writable by its owner
    /// only, rather than by whatever the process umask allows. A file that already exists keeps its own
    /// mode through a truncation, so the mode is applied a second time on the open handle.</para>
    ///
    /// <para>A symbolic link is refused rather than followed. A dump job often runs as a privileged user
    /// and writes into a directory shared with others; a link placed at the name the dump is about to use
    /// would otherwise be followed, and the file at the far end truncated and overwritten.</para>
    /// </summary>
    private TextWriter OpenDumpFile(string path)
    {
        RefuseSymbolicLink(path);

        FileStreamOptions options = new()
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };

        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        FileStream stream = new(path, options);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        return CreateWriter(stream);
    }

    /// <summary>
    /// The text writer over an output stream, through gzip when the dump is compressed. Disposing the
    /// writer finishes the gzip member and closes <paramref name="stream"/>.
    /// </summary>
    private TextWriter CreateWriter(Stream stream)
    {
        if (gzip)
            stream = new GzipOutputStream(stream);

        return new StreamWriter(stream, Utf8NoBom);
    }

    private static void RefuseSymbolicLink(string path)
    {
        FileSystemInfo? target;

        try
        {
            target = File.ResolveLinkTarget(path, returnFinalTarget: false);
        }
        catch (FileNotFoundException)
        {
            // Nothing is there yet, so the dump creates the file itself.
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        if (target is null)
            return;

        throw new DumpException(
            $"'{path}' is a symbolic link to '{target.FullName}'. It is refused rather than followed, " +
            "because a dump would truncate and overwrite whatever is at the far end. " +
            "Write to a real path, or leave --output out to write the dump to standard output.");
    }

    private void ReportWarnings()
    {
        bool several = collected.Count > 1;

        databaseListWarnings.Report(Console.Error);
        accountWarnings.Report(Console.Error);

        foreach ((string database, DumpWarnings warnings) in collected)
            warnings.Report(Console.Error, several ? database : null);
    }

    /// <summary>
    /// What the user can do about a server error, when the error code alone does not say it.
    ///
    /// <para><c>CADB0847</c> (<c>SnapshotTooOld</c>): the dump reads every table at one instant, and the
    /// server no longer keeps the history of that instant. This occurs when <c>--as-of</c> is older than
    /// the retention age, or when the dump runs for longer than the retention age. A server older than
    /// this error code gave such a read as an empty table, or as a retry that failed again.</para>
    /// </summary>
    private static string? Hint(CamusException exception) => exception.Code switch
    {
        "CADB0847" => "the server no longer keeps the history of the instant the dump reads at. Use a newer --as-of. " +
                      "If the dump runs for longer than the retention age, increase kahuna.persistent_revision_retention_age_seconds on the server.",
        _ => null,
    };
}
