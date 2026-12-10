
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>
/// What every user may execute in the dumped database, and the SQL that sets it again.
///
/// <para><b>Why it is in the dump of the database.</b> The server keeps the grants of a user in its user
/// catalog, which <c>--all-users</c> and <c>--users</c> export. What <c>PUBLIC</c> may execute is part of the
/// schema, like the owner of a function. Without it, a function that the source closed with
/// <c>REVOKE EXECUTE ... FROM PUBLIC</c> would be open to every user on the target.</para>
///
/// <para><b>Only the differences from the default are written.</b> On a new object, <c>PUBLIC</c> may execute
/// each function, and no procedure. An extension has both kinds, so it has three states: the default, all of it,
/// and none of it. A dump of a database with the defaults is the same as before, and it loads on a server
/// without the statement.</para>
///
/// <para>The list comes from <c>SHOW GRANTS FOR PUBLIC</c>, which a user with any grant in the database can
/// read. An older server takes <c>public</c> as the name of an account.</para>
/// </summary>
internal sealed class PublicExecuteCatalog
{
    private const string FunctionsOnly = "EXECUTE (functions only)";

    /// <summary>The state of a server that has no <c>EXECUTE</c> privilege: nothing differs from the default.</summary>
    public static readonly PublicExecuteCatalog Default = new(null);

    /// <summary>The privileges of <c>PUBLIC</c> by object (<c>FUNCTION name</c>), or null for the default.</summary>
    private readonly Dictionary<string, string>? granted;

    private PublicExecuteCatalog(Dictionary<string, string>? granted) => this.granted = granted;

    public static async Task<PublicExecuteCatalog> ReadAsync(Func<string, CamusCommand> createCommand, CancellationToken cancellationToken)
    {
        List<(string Object, string Privileges)> rows = [];

        try
        {
            using CamusCommand cmd = createCommand("SHOW GRANTS FOR PUBLIC");
            using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(reader.GetOrdinal("object")), reader.GetString(reader.GetOrdinal("privileges"))));
        }
        // An older server has no such account (CADB0513), or shows the grants of another account to a
        // superuser only (CADB0517). One older still does not know the statement.
        catch (CamusException exception) when (exception.Code is "CADB0513" or "CADB0517" or "CADB0400" or "CADB0406")
        {
            return Default;
        }

        return FromRows(rows);
    }

    /// <summary>The state that the rows of <c>SHOW GRANTS FOR PUBLIC</c> describe.</summary>
    /// <param name="rows">The <c>object</c> and the <c>privileges</c> of each row.</param>
    public static PublicExecuteCatalog FromRows(IEnumerable<(string Object, string Privileges)> rows)
    {
        Dictionary<string, string> granted = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string target, string privileges) in rows)
        {
            int space = target.IndexOf(' ');

            // The grant of an account with the name "public" on an older server: a table or a database.
            if (space < 0)
                return Default;

            // "FUNCTION database.name". The statements of the dump name no database.
            granted[target[..space] + " " + target[(target.LastIndexOf('.') + 1)..]] = privileges;
        }

        return new PublicExecuteCatalog(granted);
    }

    /// <summary>
    /// The statements that create one object, between <c>BEGIN</c> and <c>COMMIT</c> when the object has a
    /// statement for <c>PUBLIC</c>, and unchanged when it has none.
    ///
    /// <para><b>Why a transaction.</b> As separate statements, <c>CREATE FUNCTION</c> commits first, and every user
    /// may call the new function until <c>REVOKE EXECUTE ... FROM PUBLIC</c> commits. A load that stops between the
    /// two leaves the function open. With <c>transactional_ddl_enabled</c> on (the default) the target makes the
    /// statements of the transaction one change: no other session sees the object before it has its owner and its
    /// state for <c>PUBLIC</c>, and a load that stops leaves no object. With the setting off, each statement commits
    /// at once, as without the transaction.</para>
    ///
    /// <para>The owner goes in the same transaction, because the statement of a procedure comes after it. Nothing
    /// else does: the blocks hold no <c>USE</c>, which camus-cli refuses in a transaction, and each block commits
    /// before the next object, which can depend on it. An object with the default state gets no transaction, so the
    /// dump of a database with only defaults is the same as before.</para>
    /// </summary>
    public static IEnumerable<string> InOneTransaction(IEnumerable<string> statements, string? publicExecute) =>
        publicExecute is null ? statements : ["BEGIN;", .. statements, "COMMIT;"];

    /// <summary>The statement that sets the state of <paramref name="extension"/> after it is installed, or null for the default.</summary>
    public string? StatementFor(ExtensionInfo extension)
    {
        if (granted is null)
            return null;

        string target = "EXTENSION " + SqlLiteral.Identifier(extension.Name, "extension");

        if (!granted.TryGetValue("EXTENSION " + extension.Name, out string? privileges))
            return "REVOKE EXECUTE ON " + target + " FROM PUBLIC;";

        return string.Equals(privileges, FunctionsOnly, StringComparison.OrdinalIgnoreCase)
            ? null
            : "GRANT EXECUTE ON " + target + " TO PUBLIC;";
    }

    /// <summary>The statement that closes <paramref name="function"/> when the source closed it, or null.</summary>
    public string? StatementFor(FunctionInfo function) =>
        granted is null || granted.ContainsKey("FUNCTION " + function.Name)
            ? null
            : "REVOKE EXECUTE ON FUNCTION " + SqlLiteral.Identifier(function.Name, "function") + " FROM PUBLIC;";

    /// <summary>
    /// The statement that opens <paramref name="procedure"/> when the source opened it, or null. A procedure
    /// with no owner stays closed: its SQL runs with the rights of the user who loads the dump, and the
    /// statement would give those rights to every user.
    /// </summary>
    public string? StatementFor(ProcedureInfo procedure) =>
        IsOpen(procedure) && !ProcedureCatalog.HasNoOwner(procedure)
            ? "GRANT EXECUTE ON PROCEDURE " + SqlLiteral.Identifier(procedure.Name, "procedure") + " TO PUBLIC;"
            : null;

    /// <summary>True when every user may call <paramref name="procedure"/> on the source.</summary>
    public bool IsOpen(ProcedureInfo procedure) => granted is not null && granted.ContainsKey("PROCEDURE " + procedure.Name);
}
