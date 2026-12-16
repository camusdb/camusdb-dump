/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>One schema edition, as <c>SHOW EDITIONS</c> reports it.</summary>
/// <param name="Number">The number of the edition in its database. The first one, <c>base</c>, is 0.</param>
/// <param name="Name">The name of the edition.</param>
/// <param name="State">The state, for example <c>Active</c> or <c>Current</c>.</param>
/// <param name="Parent">The edition that was current when this one started, or null for <c>base</c>.</param>
/// <param name="CreatedAt">When <c>BEGIN EDITION</c> ran.</param>
/// <param name="StateChangedAt">When the edition got its state. For an <c>Active</c> one, the commit of its block.</param>
internal sealed record EditionInfo(
    long Number, string Name, string State, string? Parent, DateTimeOffset? CreatedAt, DateTimeOffset? StateChangedAt);

/// <summary>A connection to the edition that a dump reads.</summary>
/// <param name="Connection">The open connection. The caller disposes it.</param>
/// <param name="Selector">What the connection selects, with the edition when the request names one.</param>
/// <param name="Edition">The edition that the connection reads, or null when the server did not report it.</param>
/// <param name="Chosen">True when the user named no edition, and the new edition of a live migration was selected.</param>
/// <param name="Unreadable">True when the server refused <c>SHOW EDITIONS</c> to this user.</param>
internal sealed record EditionConnection(
    CamusConnection Connection, DatabaseSelector Selector, EditionInfo? Edition, bool Chosen, bool Unreadable);

/// <summary>
/// Selects the schema edition that a dump reads.
///
/// <para><b>Why a dump cannot name the database alone during a migration.</b> A schema edition is a named
/// version of the catalog. While a migration is live, the database has two of them, and a request that names no
/// edition sees the names of both. <c>SHOW TABLES</c> then lists a renamed table two times, so the dump held its
/// rows two times, and a changed column had two different values. After the deadline of the migration, the server
/// refuses such a request (<c>CADB0858</c>), which stopped a dump of every database. And each such request counts
/// as use of the previous edition, so a dump made <c>COMPLETE EDITION</c> fail (<c>CADB0859</c>).</para>
///
/// <para><b>The new edition is the default.</b> It is the schema that stays after the completion, and the server
/// answers it also after the deadline. The dump says which edition it holds, because the names, the columns and
/// the tables that only the previous edition has are not in it. A user who wants that one names it:
/// <c>--database shop@base</c>.</para>
///
/// <para><b>No cost without a migration.</b> The editions come from <c>SHOW EDITIONS</c>, which reads by the
/// database name alone, also after the deadline, and does not count as use of an edition. A second connection is
/// opened only when an edition is <c>Active</c>.</para>
/// </summary>
internal static class EditionCatalog
{
    private const string Active = "Active";

    private const string Completing = "Completing";

    private const string Current = "Current";

    /// <summary>
    /// Opens a connection to <paramref name="selector"/>. When it names no edition and the database has a live
    /// migration, the connection selects the new edition.
    /// </summary>
    public static async Task<EditionConnection> OpenAsync(Options opts, DatabaseSelector selector, CancellationToken cancellationToken)
    {
        CamusConnection connection = await ConnectionFactory.CreateAsync(opts, selector.ToString(), cancellationToken).ConfigureAwait(false);
        List<EditionInfo>? editions;
        DatabaseSelector selected;
        EditionInfo? edition;

        try
        {
            editions = await ReadAsync(sql => connection.CreateSelectCommand(sql), cancellationToken).ConfigureAwait(false);
            (selected, edition) = Select(selector, editions ?? []);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        bool chosen = selected != selector;

        if (chosen)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            connection = await ConnectionFactory.CreateAsync(opts, selected.ToString(), cancellationToken).ConfigureAwait(false);
        }

        return new EditionConnection(connection, selected, edition, chosen, Unreadable: editions is null);
    }

    /// <summary>
    /// Lists the editions of the database, or returns null when the server refuses <c>SHOW EDITIONS</c> to this
    /// user. A server older than schema editions returns an empty list. Any other error ends the dump.
    /// </summary>
    public static async Task<List<EditionInfo>?> ReadAsync(Func<string, CamusCommand> createCommand, CancellationToken cancellationToken)
    {
        List<EditionInfo> editions = [];

        try
        {
            using CamusCommand cmd = createCommand("SHOW EDITIONS");
            using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                editions.Add(new EditionInfo(
                    reader.GetColumnValue(reader.GetOrdinal("number")).LongValue,
                    reader.GetString(reader.GetOrdinal("name")),
                    reader.GetString(reader.GetOrdinal("state")),
                    Text(reader, "parent"),
                    Time(reader, "created_at"),
                    Time(reader, "state_changed_at")));
            }
        }
        catch (CamusException exception) when (exception.Code == "CADB0517")
        {
            return null;
        }
        // A server older than schema editions reads SHOW EDITIONS as a misspelled SHOW VARIABLES (CADB0400) or as
        // a syntax error (CADB0406), and such a server has no editions.
        catch (CamusException exception) when (exception.Code is "CADB0400" or "CADB0406")
        {
            return [];
        }

        return editions;
    }

    /// <summary>
    /// What to connect to for <paramref name="selector"/>, and the edition that this reads. An edition that the user
    /// named stays. Without one, the new edition of a live migration is selected, and a database with no live
    /// migration keeps its name alone, so nothing changes for it.
    ///
    /// <para>A migration that is in its completion (<c>Completing</c>) is not live here: a request with no edition
    /// already reads the new edition only. One in its rollback (<c>RollingBack</c>) reads the previous edition
    /// only, which is <c>Current</c>.</para>
    /// </summary>
    /// <exception cref="DumpException">The server reported an edition whose name is not an identifier.</exception>
    public static (DatabaseSelector Selector, EditionInfo? Edition) Select(DatabaseSelector selector, IReadOnlyList<EditionInfo> editions)
    {
        if (selector.Edition is not null)
            return (selector, editions.FirstOrDefault(e => string.Equals(e.Name, selector.Edition, StringComparison.OrdinalIgnoreCase)));

        if (editions.FirstOrDefault(e => IsIn(e, Active)) is not { } live)
            return (selector, editions.FirstOrDefault(e => IsIn(e, Completing)) ?? editions.FirstOrDefault(e => IsIn(e, Current)));

        // The name goes into the selector of the connection and into the comments of the dump.
        SqlLiteral.RequirePlainIdentifier(live.Name, "schema edition");

        return (selector with { Edition = live.Name }, live);
    }

    /// <summary>
    /// Tells the user which edition the dump holds when they did not name one, and when the server did not let the
    /// dump find out.
    /// </summary>
    public static void NoteSelection(EditionConnection opened, DumpWarnings warnings)
    {
        (_, DatabaseSelector selector, EditionInfo? edition, bool chosen, bool unreadable) = opened;

        if (unreadable && selector.Edition is null)
            warnings.Note(
                "editions-unreadable",
                $"SHOW EDITIONS was refused (it requires SELECT on the database), so the dump cannot tell whether a schema migration of '{selector.Name}' is live. " +
                $"During one, the dump holds a renamed table two times. Name the edition to dump with --database {selector.Name}@edition.");

        if (!chosen || edition is null)
            return;

        string previous = edition.Parent is { } parent && SqlLiteral.IsPlainIdentifier(parent)
            ? $"that only the previous edition '{parent}' has are not in the dump; to dump that edition, use --database {selector.Name}@{parent}"
            : "that only the previous edition has are not in the dump";

        warnings.Note(
            "edition-chosen",
            $"A schema migration of the database '{selector.Name}' is live. The dump holds its new edition '{edition.Name}'. " +
            $"The names, columns and tables {previous}. " +
            $"The restored database has no edition '{edition.Name}', so clients must connect to it with the database name alone.");
    }

    /// <summary>
    /// Refuses, or warns about, a read of the rows at an instant before the dumped edition started.
    ///
    /// <para>Only rows travel back in time; the table definitions are those of the edition. A column that the
    /// edition added, or whose type it changed, has no value in the older rows, so each one reads as NULL. For a
    /// type change, this loses a value that the previous edition still holds. The load of such a dump fails on a
    /// <c>NOT NULL</c> column, and stores the NULL in any other.</para>
    ///
    /// <para>While the migration is live, the dump is refused, because the previous edition can be dumped at that
    /// instant. After the completion no other edition can, and a migration that only renamed things loses nothing,
    /// so the dump warns.</para>
    /// </summary>
    /// <param name="selector">What the dump reads.</param>
    /// <param name="edition">The edition it reads, or null when the server did not report it.</param>
    /// <param name="pointInTime">The instant the rows are read at, or null for the latest data.</param>
    /// <param name="warnings">Receives the note.</param>
    /// <exception cref="DumpException">The migration is live, and the instant is before its start.</exception>
    public static void CheckPointInTime(DatabaseSelector selector, EditionInfo? edition, PointInTime? pointInTime, DumpWarnings warnings)
    {
        // Every database starts with edition 0, so no instant is before it.
        if (edition is null || edition.Number == 0 || pointInTime is null)
            return;

        if (IsIn(edition, Active))
        {
            // The block fills the new columns before its commit, so only the commit marks rows that have them all.
            if (edition.StateChangedAt is not { } started || pointInTime.Instant >= started)
                return;

            string newer = pointInTime.Requested is null ? "run the dump again" : "use a newer --as-of";
            string previous = edition.Parent is { } parent && SqlLiteral.IsPlainIdentifier(parent)
                ? $" To dump the rows of that instant, use --database {selector.Name}@{parent}."
                : "";

            throw new DumpException(
                $"the dump of '{selector}' reads the rows at {pointInTime.Timestamp}, before the schema edition '{edition.Name}' started at {Render(started)}. " +
                $"The columns that the edition added or changed have no values at that instant, and the dump would hold NULL for each one. " +
                $"To dump this edition, {newer}.{previous}");
        }

        if (edition.CreatedAt is { } created && pointInTime.Instant < created)
            warnings.Note(
                "point-in-time-before-edition",
                $"The dump reads the rows at {pointInTime.Timestamp}, before the schema edition '{edition.Name}' started at {Render(created)}. " +
                "A column that the edition added, or whose type it changed, has no value at that instant, and the dump holds NULL for it. " +
                "The load fails if such a column is NOT NULL.");
    }

    private static bool IsIn(EditionInfo edition, string state) => string.Equals(edition.State, state, StringComparison.OrdinalIgnoreCase);

    private static string Render(DateTimeOffset instant) =>
        instant.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Time(CamusDataReader reader, string field) =>
        DateTimeOffset.TryParse(
            Text(reader, field), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset time)
            ? time
            : null;

    private static string? Text(CamusDataReader reader, string field)
    {
        int ordinal = reader.GetOrdinal(field);

        return reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }
}
