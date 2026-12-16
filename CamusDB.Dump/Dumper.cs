
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text;
using System.Text.RegularExpressions;
using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>
/// Writes the SQL that reproduces a database: its table definitions, the indexes on each table, and the
/// rows themselves.
/// </summary>
internal sealed partial class Dumper
{
    private readonly CamusConnection connection;

    private readonly CamusTransaction? transaction;

    private readonly Options opts;

    /// <summary>The database, and the schema edition of it, that this dumper reads — what its connection is scoped to.</summary>
    private readonly DatabaseSelector database;

    private readonly TextWriter output;

    private readonly DumpWarnings warnings;

    private readonly DumpProgress progress;

    // Latched false the first time a server rejects WITHOUT INDEXES, so an older server costs one
    // failed statement for the whole dump rather than one per table.
    private bool serverRendersIndexFreeDdl = true;

    // In the default REST row form, JSON null and SQL NULL are the same token, so a jsonb document that
    // is only JSON null reads as SQL NULL. A server and driver that support jsonbAsText keep the two
    // apart, as gRPC always does. True only when this dump reads over REST and the probe in RunAsync
    // found the loss. See NoteJsonbNullOverRest.
    private readonly bool overRest;

    private bool restLosesJsonNull;

    /// <summary>The instant the rows are read at, or null when the dump reads the latest data.</summary>
    private readonly PointInTime? pointInTime;

    public Dumper(CamusConnection connection, CamusTransaction? transaction, Options opts, DatabaseSelector database, PointInTime? pointInTime, TextWriter output, DumpWarnings warnings, DumpProgress progress)
    {
        this.connection = connection;
        this.transaction = transaction;
        this.opts = opts;
        this.database = database;
        this.pointInTime = pointInTime;
        this.output = output;
        this.warnings = warnings;
        this.progress = progress;
        this.overRest = ConnectionFactory.Describe(opts, database.ToString()).Protocol == "rest";
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        (string endpoint, _, string protocol) = ConnectionFactory.Describe(opts, database.ToString());

        List<string> tables = await ResolveTablesAsync(cancellationToken).ConfigureAwait(false);

        if (!opts.NoData)
            await CheckColumnTypesAsync(tables, cancellationToken).ConfigureAwait(false);

        if (overRest && !opts.NoData)
            restLosesJsonNull = await ProbeRestLosesJsonNullAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, List<string>> definitions = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<ForeignKeyReference>> references = new(StringComparer.OrdinalIgnoreCase);

        // Every definition is read before anything is written, because the foreign keys in them decide
        // the order of the tables and, in a table that references itself, the order of its rows. With
        // neither CREATE TABLE nor INSERT in the dump, there is nothing whose order matters.
        if (!opts.NoCreateTable || !opts.NoData)
        {
            foreach (string table in tables)
            {
                List<string> ddls = await ReadTableDefinitionsAsync(table, cancellationToken).ConfigureAwait(false);

                definitions[table] = ddls;
                references[table] = ddls.SelectMany(ForeignKeyOrder.Parse).ToList();
            }

            tables = OrderByForeignKeys(tables, references);
        }

        progress.TablesResolved(tables.Count);

        List<SequenceInfo> sequences = await ReadSequencesAsync(tables, definitions, cancellationToken).ConfigureAwait(false);
        List<SequenceInfo> freeStanding = sequences.Where(s => s.OwnedBy is null).ToList();
        List<ExtensionInfo> extensions = await ReadExtensionsAsync(cancellationToken).ConfigureAwait(false);
        List<FunctionInfo> functions = await ReadFunctionsAsync(cancellationToken).ConfigureAwait(false);
        List<TriggerInfo> triggers = await ReadTriggersAsync(tables, cancellationToken).ConfigureAwait(false);

        List<ProcedureInfo> procedures = await ReadProceduresAsync(cancellationToken).ConfigureAwait(false);
        PublicExecuteCatalog publicExecute = await ReadPublicExecuteAsync(extensions, functions, procedures, cancellationToken).ConfigureAwait(false);

        NoteInlineSettings(functions, triggers, procedures);

        if (!opts.NoHeader)
        {
            string? serverVersion = await ReadServerVersionAsync(cancellationToken).ConfigureAwait(false);

            WriteHeader(endpoint, protocol, serverVersion, tables, sequences, extensions, functions, triggers, procedures);
        }

        // With --all-databases the pair is not optional: each section has to create its database and then
        // point the client at it, or everything that follows would land in whichever database the client
        // happened to connect to. Both take the name without the edition, which belongs to the source.
        if (opts.CreateDatabase || opts.AllDatabases)
        {
            output.WriteLine($"CREATE DATABASE IF NOT EXISTS {SqlLiteral.Identifier(database.Name, "database")};");
            output.WriteLine($"USE {UseTarget(database.Name)};\n");
        }

        // The server refuses to drop a table that another table references, so every child is dropped
        // before its parent: all the drops come first, in the reverse of the creation order.
        if (opts.AddDropTable && !opts.NoCreateTable && tables.Count > 0)
        {
            for (int i = tables.Count - 1; i >= 0; i--)
                output.WriteLine($"DROP TABLE IF EXISTS {SqlLiteral.Identifier(tables[i], "table")};");

            // After the tables, whose column defaults may draw from them. An owned sequence goes with its table.
            foreach (SequenceInfo sequence in freeStanding)
                output.WriteLine(SequenceCatalog.DropStatement(sequence));

            // Before the functions, which a procedure's body may call.
            foreach (ProcedureInfo procedure in procedures)
                output.WriteLine(ProcedureCatalog.DropStatement(procedure));

            // After the tables, whose CHECK constraints may call them, and before the extensions: the
            // server refuses to drop a function that a table or a view still calls.
            foreach (FunctionInfo function in functions)
                output.WriteLine(FunctionCatalog.DropStatement(function));

            // Last, and each one before the extensions it requires: the server refuses to drop an extension
            // that a table, another extension, a view or a trigger still uses. A dumped trigger goes with its
            // table; views, and the triggers of tables outside the dump, are not dropped, so one on the target
            // that uses an extension stops the load here, by name. IF EXISTS
            // keeps a target that never installed the extension loadable.
            for (int i = extensions.Count - 1; i >= 0; i--)
                output.WriteLine(ExtensionCatalog.DropStatement(extensions[i]));

            output.WriteLine();
        }

        // Before the sequences and the tables: a column default, a CHECK constraint or a trigger can use
        // an extension, and the server resolves the name when the table is created.
        if (!opts.NoCreateTable)
            WriteStatements(extensions.SelectMany(extension => ExtensionCatalog.CreateStatements(extension, publicExecute.StatementFor(extension))));

        // After the extensions, whose names a function may not take, and before the tables, for the
        // same reason as the extensions: a CHECK constraint or a column default can call a function.
        if (!opts.NoCreateTable)
            WriteStatements(functions.SelectMany(function => FunctionCatalog.CreateStatements(function, opts.User, publicExecute.StatementFor(function))));

        WriteFreeStandingSequences(freeStanding);

        foreach (string table in tables)
        {
            progress.TableStarted(table);

            List<string> indexStatements = opts.NoIndexes
                ? []
                : await DumpIndexesAsync(table, cancellationToken).ConfigureAwait(false);

            List<SequenceInfo> owned = sequences
                .Where(s => string.Equals(s.OwnerTable, table, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!opts.NoCreateTable)
            {
                WriteTableDefinitions(definitions[table]);
                WriteStatements(owned.SelectMany(SequenceCatalog.OwnedStatements));
            }

            if (!opts.DeferIndexes)
                WriteIndexes(indexStatements);

            if (!opts.NoData)
            {
                List<ForeignKeyReference> selfReferences = references[table]
                    .Where(r => string.Equals(r.ParentTable, table, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool overrideIdentity = definitions.TryGetValue(table, out List<string>? ddls)
                    && ddls.Any(ddl => GeneratedAlwaysIdentity().IsMatch(ddl));

                await DumpTableDataAsync(table, selfReferences, overrideIdentity, cancellationToken).ConfigureAwait(false);
            }

            if (opts.DeferIndexes)
                WriteIndexes(indexStatements);

            if (!opts.NoData)
                WriteStatements(owned.Select(SequenceCatalog.PositionStatement).OfType<string>());

            progress.TableCompleted();
        }

        // After every table and its rows: a trigger that existed during the load would fire for each
        // loaded row, and its SQL can write a table that comes later in the dump.
        WriteStatements(triggers.Select(TriggerCatalog.CreateStatement));

        // After the functions, which a procedure's body may call. Nothing else in the dump needs a procedure.
        WriteStatements(procedures.SelectMany(procedure => ProcedureCatalog.CreateStatements(procedure, publicExecute.StatementFor(procedure))));

        if (!opts.NoHeader)
            WriteFooter();
    }

    /// <summary>
    /// The database name as <c>USE</c> takes it, which is the bare name. <c>USE</c> is read by the client
    /// rather than the server — it is a shell command in camus-cli, which takes a bare name — so the
    /// backticks the rest of the dump uses would be part of the name here. Every identifier is checked
    /// against the CamusDB grammar, so a bare name is always writable.
    /// </summary>
    private static string UseTarget(string database)
    {
        SqlLiteral.RequirePlainIdentifier(database, "database");

        return database;
    }

    /// <summary>
    /// The sequences the dump restores (see <see cref="SequenceCatalog"/>). A server without sequences
    /// has nothing to restore, and the dump says so once.
    /// </summary>
    private async Task<List<SequenceInfo>> ReadSequencesAsync(
        List<string> tables, Dictionary<string, List<string>> definitions, CancellationToken cancellationToken)
    {
        if (opts.NoCreateTable && opts.NoData)
            return [];

        List<SequenceInfo>? all = await SequenceCatalog.ReadAsync(CreateCommand, cancellationToken).ConfigureAwait(false);

        if (all is null)
        {
            warnings.Note(
                "sequences-unsupported",
                "this server does not answer SHOW SEQUENCES, so the dump carries no sequences.");
            return [];
        }

        bool filtered = opts.Tables.Any(t => t.Trim().Length > 0) || opts.ExcludeTables.Any(t => t.Trim().Length > 0);

        return SequenceCatalog.Select(all, tables, definitions, filtered);
    }

    /// <summary>
    /// The C# extensions the dump installs (see <see cref="ExtensionCatalog"/>). Read only when the dump
    /// writes table definitions, since only those can depend on an extension. A user who may not read
    /// <c>SHOW EXTENSIONS</c> gets a dump without extensions, and the dump says so once.
    /// </summary>
    private async Task<List<ExtensionInfo>> ReadExtensionsAsync(CancellationToken cancellationToken)
    {
        if (opts.NoCreateTable)
            return [];

        List<ExtensionInfo>? extensions = await ExtensionCatalog.ReadAsync(CreateCommand, cancellationToken).ConfigureAwait(false);

        if (extensions is null)
        {
            warnings.Note(
                "extensions-unreadable",
                "SHOW EXTENSIONS was refused (it requires a superuser), so the dump installs no C# extensions; " +
                "run CREATE EXTENSION for each one on the target before loading the dump.");
            return [];
        }

        return extensions;
    }

    /// <summary>
    /// The inline SQL functions the dump creates (see <see cref="FunctionCatalog"/>). Read only when the
    /// dump writes table definitions, like the extensions. A user who may not read <c>SHOW FUNCTIONS</c>
    /// gets a dump without functions, and the dump says so once.
    /// </summary>
    private async Task<List<FunctionInfo>> ReadFunctionsAsync(CancellationToken cancellationToken)
    {
        if (opts.NoCreateTable)
            return [];

        List<FunctionInfo>? functions = await FunctionCatalog.ReadAsync(CreateCommand, cancellationToken).ConfigureAwait(false);

        if (functions is null)
        {
            warnings.Note(
                "functions-unreadable",
                "SHOW FUNCTIONS was refused (it requires SELECT or CREATE on the database), so the dump creates no inline functions; " +
                "run CREATE FUNCTION for each one on the target before loading the dump.");
            return [];
        }

        return functions;
    }

    /// <summary>
    /// Tells the user which server settings the load needs. A CamusDB server refuses
    /// <c>CREATE FUNCTION</c>, <c>CREATE TRIGGER</c> and <c>CREATE PROCEDURE</c> with
    /// <c>LANGUAGE csharp</c> unless <c>inline_functions_enabled</c>, <c>inline_triggers_enabled</c> and
    /// <c>inline_procedures_enabled</c> are set, and the default configuration sets none of them. Without
    /// them the load stops at the first such statement.
    /// </summary>
    private void NoteInlineSettings(List<FunctionInfo> functions, List<TriggerInfo> triggers, List<ProcedureInfo> procedures)
    {
        List<string> settings = [];

        if (functions.Count > 0)
            settings.Add("inline_functions_enabled");

        if (triggers.Any(t => string.Equals(t.Form, "csharp", StringComparison.OrdinalIgnoreCase)))
            settings.Add("inline_triggers_enabled");

        if (procedures.Count > 0)
            settings.Add("inline_procedures_enabled");

        if (settings.Count == 0)
            return;

        warnings.Note(
            "inline-settings",
            $"The dump creates inline C# code. Set {string.Join(" and ", settings.Select(s => s + ": true"))} in the configuration of the target server " +
            "before you load the dump; the default configuration leaves them off, and the server then refuses the statements.");
    }

    /// <summary>
    /// The row triggers of the dumped tables (see <see cref="TriggerCatalog"/>). Read only when the dump
    /// writes table definitions. A user who may not read <c>SHOW TRIGGERS</c> gets a dump without
    /// triggers, and the dump says so once, as it does when an inline trigger changes owner on the target
    /// or has no owner on the source.
    /// </summary>
    private async Task<List<TriggerInfo>> ReadTriggersAsync(List<string> tables, CancellationToken cancellationToken)
    {
        if (opts.NoCreateTable || tables.Count == 0)
            return [];

        List<TriggerInfo>? triggers = await TriggerCatalog.ReadAsync(CreateCommand, tables, cancellationToken).ConfigureAwait(false);

        if (triggers is null)
        {
            warnings.Note(
                "triggers-unreadable",
                "SHOW TRIGGERS was refused (it requires SELECT or ALTER on the database), so the dump creates no triggers; " +
                "run CREATE TRIGGER for each one on the target after loading the dump.");
            return [];
        }

        List<string> reowned = triggers.Where(t => TriggerCatalog.ChangesOwner(t, opts.User)).Select(t => t.Table + "." + t.Name).ToList();

        if (reowned.Count > 0)
            warnings.Note(
                "triggers-change-owner",
                $"The inline triggers {string.Join(", ", reowned)} had another owner; the user who loads the dump owns them on the target, " +
                "and their SQL runs with that user's rights.");

        List<string> ownerless = triggers.Where(TriggerCatalog.HasNoOwner).Select(t => t.Table + "." + t.Name).ToList();

        if (ownerless.Count > 0)
            warnings.Note(
                "triggers-without-owner",
                $"The inline triggers {string.Join(", ", ownerless)} had no owner, because they were created while authentication was off; " +
                "with authentication on, the source server refuses their SQL (CADB0846). The user who loads the dump owns them on the target, " +
                "and their SQL runs with that user's rights. Check each body before you load the dump, or leave out the trigger.");

        return triggers;
    }

    /// <summary>
    /// The inline procedures the dump creates (see <see cref="ProcedureCatalog"/>). Read only when the dump
    /// writes table definitions, like the functions. A user who may not read <c>SHOW PROCEDURES</c> gets a
    /// dump without procedures, and the dump says so once, as it does when a procedure has no owner on the
    /// source.
    /// </summary>
    private async Task<List<ProcedureInfo>> ReadProceduresAsync(CancellationToken cancellationToken)
    {
        if (opts.NoCreateTable)
            return [];

        List<ProcedureInfo>? procedures = await ProcedureCatalog.ReadAsync(CreateCommand, cancellationToken).ConfigureAwait(false);

        if (procedures is null)
        {
            warnings.Note(
                "procedures-unreadable",
                "SHOW PROCEDURES was refused (it requires SELECT or CREATE on the database), so the dump creates no inline procedures; " +
                "run CREATE PROCEDURE for each one on the target after loading the dump.");
            return [];
        }

        List<string> ownerless = procedures.Where(ProcedureCatalog.HasNoOwner).Select(p => p.Name).ToList();

        if (ownerless.Count > 0)
            warnings.Note(
                "procedures-without-owner",
                $"The inline procedures {string.Join(", ", ownerless)} had no owner, because they were created while authentication was off; " +
                "with authentication on, the source server refuses their SQL (CADB0852). The user who loads the dump owns them on the target, " +
                "and their SQL runs with that user's rights. Check each body before you load the dump, or leave out the procedure.");

        return procedures;
    }

    /// <summary>
    /// What every user may execute (see <see cref="PublicExecuteCatalog"/>). Read only when the dump creates
    /// something that it applies to. The dump says once which procedures it does not open.
    /// </summary>
    private async Task<PublicExecuteCatalog> ReadPublicExecuteAsync(
        List<ExtensionInfo> extensions, List<FunctionInfo> functions, List<ProcedureInfo> procedures, CancellationToken cancellationToken)
    {
        if (extensions.Count == 0 && functions.Count == 0 && procedures.Count == 0)
            return PublicExecuteCatalog.Default;

        PublicExecuteCatalog publicExecute = await PublicExecuteCatalog.ReadAsync(CreateCommand, cancellationToken).ConfigureAwait(false);

        List<string> keptClosed = procedures.Where(p => ProcedureCatalog.HasNoOwner(p) && publicExecute.IsOpen(p)).Select(p => p.Name).ToList();

        if (keptClosed.Count > 0)
            warnings.Note(
                "procedures-kept-closed",
                $"The inline procedures {string.Join(", ", keptClosed)} had no owner and were open to every user. The dump does not write " +
                "GRANT EXECUTE ... TO PUBLIC for them, because that would give every user the rights of the user who loads the dump. " +
                "Give each one an owner on the target with ALTER PROCEDURE ... OWNER TO, then run the GRANT.");

        return publicExecute;
    }

    /// <summary>
    /// Creates the free-standing sequences, before the first table: a column default can draw from one,
    /// and CREATE TABLE refuses a default that names a sequence that does not exist yet.
    /// </summary>
    private void WriteFreeStandingSequences(List<SequenceInfo> sequences)
    {
        List<string> statements = [];

        foreach (SequenceInfo sequence in sequences)
        {
            if (!opts.NoCreateTable)
            {
                statements.Add(SequenceCatalog.CreateStatement(sequence, opts.IfNotExists));

                if (SequenceCatalog.CommentStatement(sequence) is string comment)
                    statements.Add(comment);
            }

            if (!opts.NoData && SequenceCatalog.PositionStatement(sequence) is string position)
                statements.Add(position);
        }

        WriteStatements(statements);
    }

    private void WriteStatements(IEnumerable<string> statements)
    {
        bool any = false;

        foreach (string statement in statements)
        {
            output.WriteLine(statement);
            any = true;
        }

        if (any)
            output.WriteLine();
    }

    /// <summary>The version of this tool, as the header and the errors name it.</summary>
    private static string ToolVersion => typeof(Dumper).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>
    /// Stops the dump of this database, before its first line, when a table has a column of a type that
    /// this tool does not know. See <see cref="ColumnTypeCatalog"/>. Without this check, a column type
    /// newer than the tool could be dumped as NULL with no error.
    /// </summary>
    /// <exception cref="DumpException">A column has a type that this tool does not know.</exception>
    private async Task CheckColumnTypesAsync(List<string> tables, CancellationToken cancellationToken)
    {
        foreach (string table in tables)
        {
            List<ColumnTypeInfo> columns = await ColumnTypeCatalog.ReadAsync(CreateCommand, table, cancellationToken).ConfigureAwait(false);

            if (ColumnTypeCatalog.FindUnknown(columns) is not { } unknown)
                continue;

            throw new DumpException(
                $"table '{table}' has the column '{SafeForComment(unknown.Field)}' of type {SafeForComment(unknown.Type)}, which camus-dump {ToolVersion} " +
                "does not know, so it cannot write the values of that column. Update camus-dump (dotnet tool update -g CamusDB.Dump). " +
                "To dump the other tables, leave out this one with --exclude-table. To dump the table definitions without rows, use --no-data.");
        }
    }

    /// <summary>
    /// The version that the server reports in its node stats, or null when it does not report one. With
    /// authentication on, node stats need a superuser or the MONITOR privilege, and a server older than
    /// node stats does not have the call. The version is information for the header only, so no failure
    /// here stops the dump.
    /// </summary>
    private async Task<string?> ReadServerVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            CamusNodeStats stats = await connection.GetNodeStatsAsync(cancellationToken).ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(stats.Node.Version) ? null : SafeForComment(stats.Node.Version);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Server text for a <c>--</c> comment line or an error. A dump runs as SQL when it is restored, and a
    /// line break would end the comment and make the rest of the text a statement. So each character
    /// that is not printable ASCII becomes <c>?</c>, and the text is cut to 100 characters.
    /// </summary>
    private static string SafeForComment(string text)
    {
        StringBuilder sb = new(Math.Min(text.Length, 100));

        foreach (char c in text.AsSpan(0, Math.Min(text.Length, 100)))
            sb.Append(c is >= ' ' and <= '~' ? c : '?');

        return sb.ToString();
    }

    private void WriteHeader(
        string endpoint, string protocol, string? serverVersion, List<string> tables, List<SequenceInfo> sequences, List<ExtensionInfo> extensions,
        List<FunctionInfo> functions, List<TriggerInfo> triggers, List<ProcedureInfo> procedures)
    {
        output.WriteLine($"-- camus-dump {ToolVersion}");
        output.WriteLine($"-- Host: {endpoint}    Database: {database}    Protocol: {protocol}");
        output.WriteLine($"-- Server version: {serverVersion ?? "unknown (the server did not answer the node stats call)"}");
        output.WriteLine($"-- Tables: {(tables.Count == 0 ? "(none)" : string.Join(", ", tables))}");

        if (sequences.Count > 0)
            output.WriteLine($"-- Sequences: {string.Join(", ", sequences.Select(s => s.Name))} (positions are current, not as of the point in time)");

        if (extensions.Count > 0)
            output.WriteLine($"-- Extensions: {string.Join(", ", extensions.Select(e => e.Name + " " + e.Version))} (the target server must load these builds)");

        if (functions.Count > 0)
            output.WriteLine($"-- Functions: {string.Join(", ", functions.Select(f => f.Name))} (the target server needs inline_functions_enabled; a body is between dollar quotes and holds semicolons)");

        if (triggers.Count > 0)
            output.WriteLine($"-- Triggers: {string.Join(", ", triggers.Select(t => t.Table + "." + t.Name))} (created after the rows; an inline trigger needs inline_triggers_enabled on the target)");

        if (procedures.Count > 0)
            output.WriteLine($"-- Procedures: {string.Join(", ", procedures.Select(p => p.Name))} (the target server needs inline_procedures_enabled)");

        if (opts.AllDatabases)
            output.WriteLine($"-- One section of an --all-databases dump. The USE below switches to {database.Name}; a client that does not read USE has to connect to it directly.");

        if (opts.SingleTransaction)
            output.WriteLine("-- Consistent snapshot: serializable read-only transaction");

        if (pointInTime is not null)
        {
            string requested = pointInTime.Requested is null ? "" : $" (requested as {pointInTime.Requested})";

            output.WriteLine($"-- Point in time: {pointInTime.Timestamp}{requested}");
            output.WriteLine($"-- Rows read with AS OF SYSTEM TIME '{pointInTime.Timestamp}'; table definitions and indexes are current.");
        }
        else if (!opts.SingleTransaction)
        {
            output.WriteLine("-- Point in time: latest committed data (--no-as-of)");
        }

        output.WriteLine();
    }

    private void WriteFooter()
    {
        output.WriteLine("-- Dump completed");

        foreach (string summary in warnings.Summaries())
            output.WriteLine("-- WARNING: " + summary);

        // Keeps the next database's header off the last line of this one when several share a stream.
        output.WriteLine();
    }

    /// <summary>
    /// The tables to dump: everything in the database, or the <c>--table</c> selection, minus anything
    /// <c>--exclude-table</c> names. Names are matched case-insensitively, as CamusDB compares identifiers.
    /// </summary>
    private async Task<List<string>> ResolveTablesAsync(CancellationToken cancellationToken)
    {
        HashSet<string> excluded = new(opts.ExcludeTables.Select(t => t.Trim()).Where(t => t.Length > 0), StringComparer.OrdinalIgnoreCase);

        List<string> requested = opts.Tables.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

        List<string> tables = requested.Count > 0
            ? requested
            : await FetchTablesAsync(cancellationToken).ConfigureAwait(false);

        return tables.Where(table => !excluded.Contains(table)).ToList();
    }

    private async Task<List<string>> FetchTablesAsync(CancellationToken cancellationToken)
    {
        using CamusCommand cmd = CreateCommand("SHOW TABLES");
        using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        List<string> tables = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            tables.Add(reader.GetString(reader.GetOrdinal("tables")));

        return tables;
    }

    /// <summary>
    /// Puts each table after the tables its foreign keys reference, so a loader that enforces them
    /// accepts the dump. See <see cref="ForeignKeyOrder"/>.
    ///
    /// <para>A table outside the dump cannot be put in order. A <c>--table</c> or an
    /// <c>--exclude-table</c> can leave out a parent, and the load then needs that parent to exist
    /// already, with the rows its children reference. That is reported, not refused, because a dump of
    /// some tables onto a database that has the rest is a valid use.</para>
    /// </summary>
    private List<string> OrderByForeignKeys(List<string> tables, Dictionary<string, List<ForeignKeyReference>> references)
    {
        HashSet<string> included = new(tables, StringComparer.OrdinalIgnoreCase);

        foreach (string table in tables)
        {
            foreach (string parent in references[table].Select(r => r.ParentTable).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (included.Contains(parent))
                    continue;

                warnings.Note(
                    $"foreign-key-parent-missing|{table}|{parent}",
                    $"table '{table}' references table '{parent}', which this dump does not include. "
                    + $"Before you load the dump, make sure that '{parent}' exists and holds the rows that '{table}' references.");
            }
        }

        List<string> ordered = ForeignKeyOrder.OrderTables(tables, references, out List<string> cycle);

        if (cycle.Count > 0)
        {
            warnings.Note(
                "foreign-key-table-cycle",
                $"the foreign keys of the tables {string.Join(", ", cycle)} form a cycle, so no order of the "
                + "tables satisfies them. These tables are written last, in their original order, and the load "
                + "can fail on them. The server refuses such a cycle, so the schema probably changed during the dump.");
        }

        return ordered;
    }

    /// <summary>
    /// Opens the reader for the table DDL, asking for the index-free form when the dump defers index
    /// builds. A server that predates <c>WITHOUT INDEXES</c> rejects the statement; the dump then
    /// falls back to the full DDL and warns, because continuing silently would produce a file whose
    /// <c>--defer-indexes</c> is inert — the very defect this option was fixed for.
    ///
    /// <para>Only a syntax error (<c>CADB0406</c>) means the server lacks the clause: every server
    /// version reports an unknown clause that way. Any other error is a failure to show this table,
    /// such as a default the server cannot render, and it stops the dump with its own message. A
    /// broader catch reported it as <c>defer-indexes-unsupported</c>, turned deferral off for the
    /// rest of the dump, and then failed on the same error.</para>
    /// </summary>
    private async Task<CamusDataReader> ReadTableDefinitionAsync(string table, CancellationToken cancellationToken)
    {
        string quoted = SqlLiteral.Identifier(table, "table");

        if (opts.DeferIndexes && serverRendersIndexFreeDdl)
        {
            try
            {
                using CamusCommand deferred = CreateCommand("SHOW CREATE TABLE " + quoted + " WITHOUT INDEXES");

                return await deferred.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (CamusException exception) when (exception.Code == "CADB0406")
            {
                serverRendersIndexFreeDdl = false;

                warnings.Note(
                    "defer-indexes-unsupported",
                    "--defer-indexes had no effect: this server does not support "
                    + "SHOW CREATE TABLE ... WITHOUT INDEXES, so each table's indexes are declared in its "
                    + "CREATE TABLE and are built as the rows load. Upgrade the server to defer them.");
            }
        }

        using CamusCommand cmd = CreateCommand("SHOW CREATE TABLE " + quoted);

        return await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the table DDL. When the dump writes it, each statement is checked and prepared here, so a
    /// definition that is refused stops the dump before its first line is written. With
    /// <c>--no-create-table</c> the text is read only for its foreign keys, and is returned as the
    /// server sent it.
    ///
    /// <para>With <c>--defer-indexes</c> the DDL is requested as
    /// <c>SHOW CREATE TABLE … WITHOUT INDEXES</c>. Without that, the DDL declares every secondary
    /// index inline as a <c>KEY</c> clause, the index is built before the first row and maintained
    /// row by row, and relocating the <c>CREATE INDEX</c> statements after the data achieves nothing
    /// — which is exactly what the option did before. The primary key is still rendered: it is part
    /// of the table definition and cannot be created by a later <c>CREATE INDEX</c>.</para>
    /// </summary>
    private async Task<List<string>> ReadTableDefinitionsAsync(string table, CancellationToken cancellationToken)
    {
        using CamusDataReader reader = await ReadTableDefinitionAsync(table, cancellationToken).ConfigureAwait(false);

        List<string> definitions = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string ddl = reader.GetString(reader.GetOrdinal("Create Table")).TrimEnd();

            definitions.Add(opts.NoCreateTable ? ddl : PrepareTableDefinition(ddl, table));
        }

        return definitions;
    }

    /// <summary>
    /// Checks one statement from <c>SHOW CREATE TABLE</c> and puts it in the form the dump writes.
    /// </summary>
    private string PrepareTableDefinition(string ddl, string table)
    {
        ValidateTableDefinition(ddl, table);

        // A DEFAULT or a COMMENT in the definition is a string literal the server wrote in the plain
        // form, so one ending in a backslash would break the loader that reads the dump. See SqlText.
        if (!SqlText.TryMakeLiteralsUnambiguous(ddl, out ddl, out string? problem))
            throw new DumpException(Refuse(table, problem!));

        if (!ddl.EndsWith(';'))
            ddl += ";";

        if (opts.IfNotExists && ddl.StartsWith("CREATE TABLE ", StringComparison.Ordinal))
            ddl = "CREATE TABLE IF NOT EXISTS " + ddl["CREATE TABLE ".Length..];

        return ddl;
    }

    private void WriteTableDefinitions(List<string> definitions)
    {
        foreach (string ddl in definitions)
            output.WriteLine("{0}\n", ddl);
    }

    /// <summary>
    /// The secondary indexes on a table, as <c>CREATE INDEX IF NOT EXISTS</c> statements.
    ///
    /// <para>They are emitted even though <c>SHOW CREATE TABLE</c> also renders them inline as
    /// <c>KEY</c>/<c>UNIQUE KEY</c> clauses: <c>IF NOT EXISTS</c> makes them a no-op when the table DDL
    /// already created them, and they are what a dump taken with <c>--no-create-table</c> — or replayed
    /// with <c>--defer-indexes</c>, so the rows load before the indexes are built — has to rely on. The
    /// primary key is skipped; it belongs to the table definition and cannot be created separately.</para>
    /// </summary>
    private async Task<List<string>> DumpIndexesAsync(string table, CancellationToken cancellationToken)
    {
        using CamusCommand cmd = CreateCommand("SHOW INDEXES FROM " + SqlLiteral.Identifier(table, "table"));
        using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        List<(string Name, string Create, string? Comment)> indexes = [];

        // A server that tells an unset comment (NULL) from an empty one ('') reports NULL for the primary
        // key, which cannot carry a comment. An older server reports '' for both. There an empty comment
        // cannot be told from none, so it is left out, as before.
        bool emptyIsAComment = false;

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = reader.GetString(reader.GetOrdinal("Key_name"));
            string? comment = NullableString(reader, "Comment");

            if (comment is null)
                emptyIsAComment = true;

            // The primary index is internal ("~pk") and is not a legal identifier to re-create.
            if (name.StartsWith('~'))
                continue;

            if (string.Equals(OptionalString(reader, "Index_type"), "GIN", StringComparison.OrdinalIgnoreCase))
            {
                string ginColumns = ColumnList(reader, "Columns");

                if (ginColumns.Length > 0)
                    indexes.Add((name, CreateGinIndex(table, name, ginColumns), comment));

                continue;
            }

            bool unique = reader.GetString(reader.GetOrdinal("Non_unique")) == "0";
            string columns = IndexKeyColumnList(reader);
            string include = ColumnList(reader, "Include");

            if (columns.Length == 0)
                continue;

            StringBuilder sb = new();

            sb.Append("CREATE ");

            if (unique)
                sb.Append("UNIQUE ");

            sb.Append("INDEX IF NOT EXISTS ")
              .Append(SqlLiteral.Identifier(name, "index"))
              .Append(" ON ")
              .Append(SqlLiteral.Identifier(table, "table"))
              .Append(" (")
              .Append(columns)
              .Append(')');

            if (include.Length > 0)
                sb.Append(" INCLUDE (").Append(include).Append(')');

            indexes.Add((name, sb.Append(';').ToString(), comment));
        }

        List<string> statements = [];

        foreach ((string name, string create, string? comment) in indexes)
        {
            statements.Add(create);

            // CREATE INDEX has no inline COMMENT clause, so a commented index needs a second
            // statement. It is emitted next to its index rather than collected separately, so the
            // two move together when --defer-indexes relocates the index build after the rows.
            if (comment is not null && (comment.Length > 0 || emptyIsAComment))
            {
                statements.Add(
                    "COMMENT ON INDEX "
                    + SqlLiteral.Identifier(table, "table") + "." + SqlLiteral.Identifier(name, "index")
                    + " IS " + SqlLiteral.Quote(comment) + ";");
            }
        }

        return statements;
    }

    /// <summary>
    /// The statement for a GIN index over a <c>jsonb</c> column.
    ///
    /// <para><c>SHOW INDEXES</c> reports such an index with <c>Index_type</c> <c>GIN</c>. A plain
    /// <c>CREATE INDEX</c> would ask for an ordered index, which the server refuses on a <c>jsonb</c>
    /// column, so the method has to be named. A GIN index has one column, no direction, no
    /// <c>INCLUDE</c> columns and no unique form. The operator class is left out: the server builds
    /// the same index for <c>jsonb_ops</c> and <c>jsonb_path_ops</c> and does not keep the name.</para>
    ///
    /// <para>A server older than <c>jsonb</c> sends no <c>Index_type</c> field, and has no GIN index to
    /// report.</para>
    /// </summary>
    private static string CreateGinIndex(string table, string name, string columns)
        => "CREATE INDEX IF NOT EXISTS " + SqlLiteral.Identifier(name, "index")
           + " ON " + SqlLiteral.Identifier(table, "table")
           + " USING GIN (" + columns + ");";

    /// <summary>
    /// The index's key columns, each quoted and carrying its sort direction.
    ///
    /// <para><c>SHOW INDEXES</c> reports the directions in a <c>Directions</c> field that is a
    /// parallel list to <c>Columns</c> — the direction is deliberately not folded into <c>Columns</c>,
    /// because every element of that field is an identifier this method quotes. <c>ASC</c> is left
    /// implicit so an all-ascending index renders exactly as it did before directions were carried.</para>
    ///
    /// <para>A server older than the release that added <c>Directions</c> does not send the field.
    /// The index is then rendered all-ascending, which is what this tool emitted for every index
    /// before — a descending index dumped from such a server still restores ascending, and no
    /// rewriting here can recover a direction the server never sent.</para>
    /// </summary>
    private static string IndexKeyColumnList(CamusDataReader reader)
    {
        int columnsOrdinal = reader.GetOrdinal("Columns");

        if (reader.IsDBNull(columnsOrdinal))
            return "";

        // An expression index (CREATE INDEX i ON t ((lower(email)))) has a key part that is no
        // identifier, and its expression may hold commas, so Columns cannot rebuild it. The server
        // then sends Key, the key list exactly as CREATE INDEX takes it, rendered the way SHOW CREATE
        // TABLE renders the same index; it is written as the server sends it, as the CREATE TABLE text
        // is. A plain index keeps the re-quoted column list below, so its output does not change.
        string key = OptionalString(reader, "Key");
        if (key.Length > 0 && HasExpressionKeyPart(reader.GetString(columnsOrdinal)))
            return key;

        string[] columns = Split(reader.GetString(columnsOrdinal));
        string[] directions = Split(OptionalString(reader, "Directions"));

        StringBuilder sb = new();

        for (int i = 0; i < columns.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");

            sb.Append(SqlLiteral.Identifier(columns[i], "index column"));

            // Shorter or absent directions mean "ascending", which is also the pre-directions default.
            if (i < directions.Length && string.Equals(directions[i], "DESC", StringComparison.OrdinalIgnoreCase))
                sb.Append(" DESC");
        }

        return sb.ToString();
    }

    private static string[] Split(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Whether a <c>Columns</c> field of <c>SHOW INDEXES</c> holds an expression key part. The server
    /// writes an expression in parentheses, which no identifier can hold.
    /// </summary>
    private static bool HasExpressionKeyPart(string columns) => columns.Contains('(');

    /// <summary>
    /// Reads a field that a server older than this tool may not send at all. <c>GetOrdinal</c> throws
    /// for an unknown name, so the lookup is done over the reader's own field names instead: a dump
    /// against an older server must degrade, not fail.
    /// </summary>
    private static string OptionalString(CamusDataReader reader, string field)
    {
        for (int i = 0; i < reader.FieldCount; i++)
        {
            if (!string.Equals(reader.GetName(i), field, StringComparison.OrdinalIgnoreCase))
                continue;

            return reader.IsDBNull(i) ? "" : reader.GetString(i);
        }

        return "";
    }

    /// <summary>
    /// Like <see cref="OptionalString"/>, but keeps a NULL apart from an empty string. Null also when
    /// the server does not send the field.
    /// </summary>
    private static string? NullableString(CamusDataReader reader, string field)
    {
        for (int i = 0; i < reader.FieldCount; i++)
        {
            if (!string.Equals(reader.GetName(i), field, StringComparison.OrdinalIgnoreCase))
                continue;

            return reader.IsDBNull(i) ? null : reader.GetString(i);
        }

        return null;
    }

    private void WriteIndexes(List<string> statements)
    {
        if (statements.Count == 0)
            return;

        foreach (string statement in statements)
            output.WriteLine(statement);

        output.WriteLine();
    }

    /// <summary>
    /// Reads a comma-separated column list out of a <c>SHOW INDEXES</c> row and re-quotes each name.
    /// The <c>Include</c> column is empty for a plain (non-covering) index.
    /// </summary>
    private static string ColumnList(CamusDataReader reader, string field)
    {
        int ordinal = reader.GetOrdinal(field);

        if (reader.IsDBNull(ordinal))
            return "";

        return string.Join(
            ", ",
            reader.GetString(ordinal)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(column => SqlLiteral.Identifier(column, "index column")));
    }

    /// <summary>
    /// Writes the rows of a table as batched <c>INSERT</c> statements.
    ///
    /// <para>A table with a foreign key on itself is the one case where the order of its rows matters:
    /// a row has to come after the row it references, or in the same statement. Such a table is read
    /// whole and its rows are put in that order before the first one is written (see
    /// <see cref="ForeignKeyOrder.OrderRows"/>), so it is held in memory as a whole. Every other table
    /// is streamed.</para>
    /// </summary>
    private async Task DumpTableDataAsync(string table, List<ForeignKeyReference> selfReferences, bool overrideIdentity, CancellationToken cancellationToken)
    {
        string sql = "SELECT * FROM " + SqlLiteral.Identifier(table, "table");

        // The time-travel clause belongs immediately after the table, before any WHERE.
        if (pointInTime is not null)
            sql += " " + pointInTime.Clause;

        if (!string.IsNullOrWhiteSpace(opts.Where))
            sql += " WHERE " + opts.Where;

        using CamusCommand cmd = CreateCommand(sql);

        // Rows are streamed rather than buffered: a dump reads whole tables, and the buffered path would
        // hold every row of the largest one in memory at once.
        using CamusDataReader reader = await cmd.ExecuteStreamReaderAsync(cancellationToken).ConfigureAwait(false);

        int batchSize = Math.Max(1, opts.Batch);
        string? insertPrefix = null;
        List<string> batchRows = new(batchSize);

        void FlushBatch()
        {
            if (batchRows.Count == 0)
                return;

            StringBuilder sb = new();
            sb.Append(insertPrefix);
            sb.AppendJoin(",\n  ", batchRows.Select(r => "(" + r + ")"));
            sb.Append(';');
            output.WriteLine(sb.ToString());
            progress.RowsWritten(batchRows.Count);
            batchRows.Clear();
        }

        if (selfReferences.Count == 0)
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                insertPrefix ??= BuildInsertPrefix(reader, table, overrideIdentity);

                batchRows.Add(string.Join(", ", RenderRow(reader, table)));

                if (batchRows.Count >= batchSize)
                    FlushBatch();
            }
        }
        else
        {
            List<string[]> rows = [];
            List<(int[] Child, int[] Parent)>? keys = null;

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                insertPrefix ??= BuildInsertPrefix(reader, table, overrideIdentity);
                keys ??= ResolveSelfReferenceKeys(reader, table, selfReferences);

                rows.Add(RenderRow(reader, table));
            }

            List<int> order = ForeignKeyOrder.OrderRows(rows, keys ?? [], out int held);
            int free = order.Count - held;

            for (int k = 0; k < order.Count; k++)
            {
                // The held rows form one statement whatever --batch says, so they start a batch of their own.
                if (k == free)
                    FlushBatch();

                batchRows.Add(string.Join(", ", rows[order[k]]));

                if (k < free && batchRows.Count >= batchSize)
                    FlushBatch();
            }

            if (held > 0)
            {
                warnings.Note(
                    $"foreign-key-row-cycle|{table}",
                    $"{held} rows of table '{table}' reference each other in a cycle through a foreign key on "
                    + "the table itself. No order of separate statements satisfies them, so they are written as "
                    + "one INSERT statement, which ignores --batch: the server checks the constraint when the "
                    + "statement ends.");
            }
        }

        FlushBatch();

        output.WriteLine();
    }

    private string[] RenderRow(CamusDataReader reader, string table)
    {
        string[] row = new string[reader.FieldCount];

        for (int i = 0; i < reader.FieldCount; i++)
        {
            ColumnValue value = reader.GetColumnValue(i);

            if (restLosesJsonNull && value.Type == ColumnType.Null)
                NoteJsonbNullOverRest(reader, i, table);

            row[i] = SqlLiteral.Render(value, table, reader.GetName(i), warnings);
        }

        return row;
    }

    /// <summary>
    /// Reads the document JSON <c>null</c> over this connection, and returns true when it arrives as SQL
    /// <c>NULL</c>. That is the default REST row form, with a server or a driver older than
    /// <c>jsonbAsText</c>. The probe tests the real path, so it gives the right answer for any pair of
    /// versions. A server without <c>jsonb</c> refuses the statement; it then has no jsonb column to
    /// lose a value from.
    /// </summary>
    private async Task<bool> ProbeRestLosesJsonNullAsync(CancellationToken cancellationToken)
    {
        try
        {
            using CamusCommand probe = CreateCommand("SELECT JSONB 'null' AS j");
            using CamusDataReader reader = await probe.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.IsDBNull(0);
        }
        catch (CamusException)
        {
            return false;
        }
    }

    /// <summary>
    /// Records that a SQL <c>NULL</c> in a <c>jsonb</c> column, read over REST, can be a lost JSON
    /// <c>null</c>. It is called only when <see cref="ProbeRestLosesJsonNullAsync"/> found the loss: the
    /// default REST row writes the document <c>null</c> and SQL <c>NULL</c> as the same token, so the
    /// driver cannot tell them apart, and the dump writes <c>NULL</c> for both. A <c>null</c> inside
    /// a larger document is not affected. The note names the column once, whatever the number of rows.
    /// </summary>
    private void NoteJsonbNullOverRest(CamusDataReader reader, int ordinal, string table)
    {
        if (reader.GetDataTypeName(ordinal) != nameof(ColumnType.Jsonb))
            return;

        string column = reader.GetName(ordinal);

        warnings.Note(
            $"jsonb-null-over-rest|{table}|{column}",
            $"{table}.{column}: the jsonb column has SQL NULL values, and over REST this server and driver "
            + "read a document that is only JSON null as SQL NULL too. Such a document is dumped as NULL. "
            + "Dump over gRPC (--protocol grpc, the default), or use a server and camus-dump that support "
            + "jsonbAsText, to keep JSON null.");
    }

    /// <summary>
    /// The ordinals in the result of the referencing and the referenced columns of each foreign key a
    /// table has on itself. A key whose columns cannot all be found is left out and reported. The rows
    /// are then written without regard to it, and the load can fail on them.
    /// </summary>
    private List<(int[] Child, int[] Parent)> ResolveSelfReferenceKeys(CamusDataReader reader, string table, List<ForeignKeyReference> selfReferences)
    {
        Dictionary<string, int> ordinals = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < reader.FieldCount; i++)
            ordinals.TryAdd(reader.GetName(i), i);

        List<(int[] Child, int[] Parent)> keys = [];

        foreach (ForeignKeyReference reference in selfReferences)
        {
            int[]? child = Ordinals(reference.ChildColumns);
            int[]? parent = Ordinals(reference.ParentColumns);

            if (child is null || parent is null || child.Length == 0 || child.Length != parent.Length)
            {
                warnings.Note(
                    $"foreign-key-row-order|{table}",
                    $"the columns of a foreign key of table '{table}' on itself were not found in its rows, so "
                    + "the rows were not put in the order of that key. The load can fail on a row that comes "
                    + "before the row it references.");
                continue;
            }

            keys.Add((child, parent));
        }

        return keys;

        int[]? Ordinals(string[] columns)
        {
            int[] result = new int[columns.Length];

            for (int i = 0; i < columns.Length; i++)
            {
                if (!ordinals.TryGetValue(columns[i], out result[i]))
                    return null;
            }

            return result;
        }
    }

    /// <summary>
    /// The head of every INSERT for a table. A table with a <c>GENERATED ALWAYS AS IDENTITY</c> column
    /// refuses a supplied value for it, and the dump supplies every value, so its INSERTs say
    /// <c>OVERRIDING SYSTEM VALUE</c>, as pg_dump does. The restored rows keep their identity values.
    /// </summary>
    private static string BuildInsertPrefix(CamusDataReader reader, string table, bool overrideIdentity)
    {
        string[] fields = new string[reader.FieldCount];

        for (int i = 0; i < reader.FieldCount; i++)
            fields[i] = SqlLiteral.Identifier(reader.GetName(i), "column");

        string overriding = overrideIdentity ? "OVERRIDING SYSTEM VALUE " : "";

        return $"INSERT INTO {SqlLiteral.Identifier(table, "table")} ({string.Join(", ", fields)}) {overriding}VALUES\n  ";
    }

    [GeneratedRegex(@"\bGENERATED\s+ALWAYS\s+AS\s+IDENTITY\b", RegexOptions.IgnoreCase)]
    private static partial Regex GeneratedAlwaysIdentity();

    /// <summary>
    /// Matches the head of a <c>CREATE TABLE</c> statement and captures the table it declares. The name
    /// may be backtick-quoted, and it may carry a database qualifier, which is dropped.
    /// </summary>
    [GeneratedRegex(
        @"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:`[^`]*`|[A-Za-z_][A-Za-z0-9_]*)\s*\.\s*)?(?:`(?<name>[^`]*)`|(?<name>[A-Za-z_][A-Za-z0-9_]*))",
        RegexOptions.IgnoreCase)]
    private static partial Regex CreateTableHead();

    /// <summary>
    /// Checks the DDL from <c>SHOW CREATE TABLE</c> before it is copied into the dump.
    ///
    /// <para>This is the one place where server text reaches the dump without being quoted or escaped —
    /// it is SQL by definition, so it cannot be. A dump runs as SQL when it is restored, so the text is
    /// held to what it claims to be: one statement, a <c>CREATE TABLE</c>, for the table that was asked
    /// for. Anything else is refused rather than passed on to the restore.</para>
    /// </summary>
    /// <exception cref="DumpException">The definition is not a single CREATE TABLE for this table.</exception>
    private static void ValidateTableDefinition(string ddl, string table)
    {
        int separator = SqlText.FindStatementSeparator(ddl, out bool unterminated);

        if (unterminated)
            throw new DumpException(Refuse(table, "it leaves a quoted string or a comment open"));

        // A single trailing ';' closes the statement; anything after one ends a second statement.
        if (separator >= 0 && !ddl.AsSpan(separator + 1).IsWhiteSpace())
            throw new DumpException(Refuse(table, "it holds more than one statement"));

        Match head = CreateTableHead().Match(ddl);

        if (!head.Success)
            throw new DumpException(Refuse(table, "it does not begin with a CREATE TABLE statement"));

        string declared = head.Groups["name"].Value;

        if (!string.Equals(declared, table, StringComparison.OrdinalIgnoreCase))
            throw new DumpException(Refuse(table, $"it declares the table '{declared}' instead"));
    }

    private static string Refuse(string table, string reason)
        => $"the server's definition of table '{table}' was refused: {reason}. A dump runs as SQL when it " +
           "is restored, so only a single CREATE TABLE for this table is written out. " +
           "Skip the table with --exclude-table.";

    private CamusCommand CreateCommand(string sql)
    {
        CamusCommand command = connection.CreateSelectCommand(sql);

        if (transaction is not null)
            command.Transaction = transaction;

        return command;
    }
}
