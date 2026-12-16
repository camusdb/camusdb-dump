
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>What the account export knows about the owner of an inline procedure that a grant names.</summary>
internal enum ProcedureOwnership
{
    /// <summary>The procedure has an owner, and its SQL runs with that owner's rights on the target too.</summary>
    Owned,

    /// <summary>The procedure has no owner: on the target, the user who loads the dump owns it.</summary>
    Ownerless,

    /// <summary>The export could not read the procedures of the database, or the list does not have this one.</summary>
    Unknown,
}

/// <summary>
/// Whether the inline procedures that the <c>EXECUTE</c> grants of an account export name have an owner, read
/// with <c>SHOW PROCEDURES</c> in each database that such a grant names.
///
/// <para><b>Why the export needs it.</b> On a source with authentication on, the server refuses the SQL of an
/// inline procedure with no owner, also when a user may call the procedure. On the target, the user who loads the
/// dump, usually an administrator, owns such a procedure. A restored <c>GRANT EXECUTE ON PROCEDURE ... TO</c> a
/// user would then let that user run the procedure's SQL with the administrator's rights. The export leaves out
/// such a grant, as the dump of the database leaves out the grant to <c>PUBLIC</c> (see
/// <see cref="PublicExecuteCatalog"/>).</para>
///
/// <para><b>Read by the export itself.</b> The grants cover every database of the server, and a run dumps only
/// some of them, maybe without their procedures (<c>--no-create-table</c>). The export also runs before the first
/// database is dumped, so that a grant it cannot render stops the run before any file is written.</para>
///
/// <para><b>When it cannot tell, the grant is left out too.</b> A user who may not read <c>SHOW PROCEDURES</c> in
/// the database (it needs <c>SELECT</c> or <c>CREATE</c> there), a database that does not open, and a procedure
/// that the list does not have: the export cannot tell whether the procedure has an owner. A grant left out is
/// named in a warning, and an operator can give it again. A grant that hands an administrator's rights to a user
/// shows nowhere.</para>
/// </summary>
internal sealed class ProcedureOwners
{
    /// <summary>For each database, whether each inline procedure has an owner, by name.</summary>
    private readonly Dictionary<string, Dictionary<string, bool>> owned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For each database whose procedures could not be read, the reason.</summary>
    private readonly Dictionary<string, string> unreadable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records the procedures of <paramref name="database"/>, as <c>SHOW PROCEDURES</c> lists them.</summary>
    public ProcedureOwners Listed(string database, IEnumerable<(string Name, string? Owner)> procedures)
    {
        Dictionary<string, bool> byName = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string name, string? owner) in procedures)
            byName[name] = !string.IsNullOrEmpty(owner);

        owned[database] = byName;
        unreadable.Remove(database);

        return this;
    }

    /// <summary>Records that the procedures of <paramref name="database"/> could not be read, and why.</summary>
    public ProcedureOwners Unreadable(string database, string reason)
    {
        unreadable[database] = reason;
        owned.Remove(database);

        return this;
    }

    /// <summary>Whether <paramref name="procedure"/> of <paramref name="database"/> has an owner, and why not known.</summary>
    /// <returns>The ownership, and for <see cref="ProcedureOwnership.Unknown"/> the reason, as a clause.</returns>
    public (ProcedureOwnership Ownership, string? Reason) Of(string database, string procedure)
    {
        if (unreadable.TryGetValue(database, out string? reason))
            return (ProcedureOwnership.Unknown, reason);

        if (!owned.TryGetValue(database, out Dictionary<string, bool>? byName))
            return (ProcedureOwnership.Unknown, $"the procedures of the database '{database}' were not read");

        if (!byName.TryGetValue(procedure, out bool hasOwner))
            return (ProcedureOwnership.Unknown, $"SHOW PROCEDURES in the database '{database}' does not list it");

        return (hasOwner ? ProcedureOwnership.Owned : ProcedureOwnership.Ownerless, null);
    }

    /// <summary>
    /// Reads the inline procedures of each of <paramref name="databases"/>, on a connection of its own, as the dump
    /// of a database does. A refused list and a database that does not open are recorded as unreadable. Any other
    /// error from the server ends the run.
    /// </summary>
    /// <param name="opts">The options of the run, for the connections.</param>
    /// <param name="databases">The databases that the grants name. Each one was checked as an identifier.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    public static async Task<ProcedureOwners> ReadAsync(Options opts, IEnumerable<string> databases, CancellationToken cancellationToken)
    {
        ProcedureOwners owners = new();

        foreach (string database in databases.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // SHOW PROCEDURES gives the same answer in each schema edition, but without one the server refuses it
                // after the deadline of a migration, and before that counts it as use of the previous edition.
                EditionConnection opened = await EditionCatalog.OpenAsync(opts, new DatabaseSelector(database), cancellationToken).ConfigureAwait(false);
                await using CamusConnection connection = opened.Connection;

                List<(string Name, string? Owner)>? listed =
                    await ProcedureCatalog.ListAsync(sql => connection.CreateSelectCommand(sql), cancellationToken).ConfigureAwait(false);

                if (listed is null)
                    owners.Unreadable(database, $"SHOW PROCEDURES was refused in the database '{database}'; it needs SELECT or CREATE there");
                else
                    owners.Listed(database, listed);
            }
            // The server answers "does not exist" for a database that is gone, and for one that this user may not see.
            catch (CamusException exception) when (exception.Code == "CADB0010")
            {
                owners.Unreadable(database, $"the database '{database}' did not open ({exception.Code})");
            }
        }

        return owners;
    }
}
