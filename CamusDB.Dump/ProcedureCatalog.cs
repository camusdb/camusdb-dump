/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Globalization;
using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>
/// One inline procedure of the dumped database (<c>CREATE PROCEDURE ... LANGUAGE csharp</c>): its name,
/// its owner, and the statement that creates it again, as the server renders it.
/// </summary>
internal sealed record ProcedureInfo(string Name, string? Owner, string CreateStatement);

/// <summary>
/// Reads the inline procedures of a database and writes the SQL that creates them again.
///
/// <para>The statement comes from <c>SHOW CREATE PROCEDURE</c>, with the body between dollar quotes
/// exactly as the author wrote it. A procedure of an extension is part of the extension, which the dump
/// installs, so the dump writes no statement for it.</para>
///
/// <para><b>Last.</b> The statements come after the tables and the triggers. The server compiles a body
/// when it creates the procedure, and the body can call the inline functions, which the dump creates
/// first. No other object needs a procedure.</para>
///
/// <para><b>Owners.</b> The SQL of a procedure runs with its owner's rights, and the user who loads the dump
/// owns a procedure that <c>CREATE PROCEDURE</c> made. The dump does not know who will load it, so it writes
/// <c>ALTER PROCEDURE ... OWNER TO</c> after every procedure that has an owner, also when that owner makes the
/// dump. Without the statement, a procedure that an administrator loads would run its SQL with the
/// administrator's rights. The statement needs the owner to exist on the target, and the loading user to be a
/// superuser or that owner. No statement creates a procedure without an owner on a server with authentication
/// on, so the dump names the procedures that had none.</para>
///
/// <para>The list comes from <c>SHOW PROCEDURES</c>, which needs <c>SELECT</c> or <c>CREATE</c> on the
/// database. The target server must accept <c>CREATE PROCEDURE</c>
/// (<c>inline_procedures_enabled</c>).</para>
/// </summary>
internal static class ProcedureCatalog
{
    /// <summary>
    /// Lists the inline procedures of the database in name order, or returns null when the server
    /// refuses <c>SHOW PROCEDURES</c> to this user. A server older than inline procedures has none. Any
    /// other error from the server ends the dump.
    /// </summary>
    public static async Task<List<ProcedureInfo>?> ReadAsync(Func<string, CamusCommand> createCommand, CancellationToken cancellationToken)
    {
        List<(string Name, string? Owner)>? listed = await ListAsync(createCommand, cancellationToken).ConfigureAwait(false);

        if (listed is null)
            return null;

        List<ProcedureInfo> procedures = new(listed.Count);

        foreach ((string name, string? owner) in listed.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            using CamusCommand cmd = createCommand("SHOW CREATE PROCEDURE " + SqlLiteral.Identifier(name, "procedure"));
            using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || Text(reader, "create procedure") is not { Length: > 0 } statement)
                throw new DumpException($"SHOW CREATE PROCEDURE {name} returned no statement.");

            procedures.Add(new ProcedureInfo(name, owner, statement));
        }

        return procedures;
    }

    /// <summary>
    /// The inline procedures of the database and their owners, from <c>SHOW PROCEDURES</c> alone, or null when
    /// the server refuses the statement to this user. A server older than inline procedures has none. Any other
    /// error from the server ends the dump. The account export reads the owners this way too (see
    /// <see cref="ProcedureOwners"/>).
    /// </summary>
    public static async Task<List<(string Name, string? Owner)>?> ListAsync(Func<string, CamusCommand> createCommand, CancellationToken cancellationToken)
    {
        List<(string Name, string? Owner)> listed = [];

        try
        {
            using CamusCommand cmd = createCommand("SHOW PROCEDURES");
            using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // The other rows are the procedures of the extensions, and, with no form, the code of a
                // dropped procedure that the node still unloads.
                if (!string.Equals(Text(reader, "form"), "csharp", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Text(reader, "name") is { Length: > 0 } name)
                    listed.Add((name, Text(reader, "owner")));
            }
        }
        catch (CamusException exception) when (exception.Code == "CADB0517")
        {
            return null;
        }
        // A server older than inline procedures reads SHOW PROCEDURES as a misspelled SHOW VARIABLES
        // (CADB0400) or as a syntax error (CADB0406), and such a server has no inline procedures.
        catch (CamusException exception) when (exception.Code is "CADB0400" or "CADB0406")
        {
            return [];
        }

        return listed;
    }

    /// <summary>
    /// The statements that create <paramref name="procedure"/> again: the server's own
    /// <c>CREATE PROCEDURE</c>, and <c>ALTER PROCEDURE ... OWNER TO</c> when the procedure has an owner. With a
    /// statement for <c>PUBLIC</c>, they are one transaction (see <see cref="PublicExecuteCatalog.InOneTransaction"/>).
    /// </summary>
    /// <param name="procedure">The procedure.</param>
    /// <param name="publicExecute">
    /// The <c>GRANT EXECUTE</c> of <see cref="PublicExecuteCatalog"/>, or null. It comes after the owner: until
    /// then the body runs with the rights of the user who loads the dump, and a load that stops at
    /// <c>OWNER TO</c> must not leave those rights open to every user.
    /// </param>
    public static IEnumerable<string> CreateStatements(ProcedureInfo procedure, string? publicExecute) =>
        PublicExecuteCatalog.InOneTransaction(Statements(procedure, publicExecute), publicExecute);

    private static IEnumerable<string> Statements(ProcedureInfo procedure, string? publicExecute)
    {
        yield return procedure.CreateStatement.TrimEnd().TrimEnd(';') + ";";

        if (!HasNoOwner(procedure))
            yield return "ALTER PROCEDURE " + SqlLiteral.Identifier(procedure.Name, "procedure") + " OWNER TO " + SqlLiteral.Identifier(procedure.Owner!, "user") + ";";

        if (publicExecute is not null)
            yield return publicExecute;
    }

    /// <summary>
    /// The <c>DROP PROCEDURE IF EXISTS</c> that <c>--add-drop-table</c> writes, before the functions are
    /// dropped: a procedure's body can call a function, and the server refuses to drop a function that is
    /// in use.
    /// </summary>
    public static string DropStatement(ProcedureInfo procedure) =>
        "DROP PROCEDURE IF EXISTS " + SqlLiteral.Identifier(procedure.Name, "procedure") + ";";

    /// <summary>
    /// True for a procedure that has no owner, because it was created while authentication was off. On a
    /// server with authentication on, the SQL of such a procedure is refused (<c>CADB0852</c>). The user
    /// who loads the dump owns the procedure on the target, so there its SQL runs with that user's rights.
    /// </summary>
    public static bool HasNoOwner(ProcedureInfo procedure) => string.IsNullOrEmpty(procedure.Owner);

    private static string? Text(CamusDataReader reader, string field)
    {
        for (int i = 0; i < reader.FieldCount; i++)
        {
            if (!string.Equals(reader.GetName(i), field, StringComparison.OrdinalIgnoreCase))
                continue;

            if (reader.IsDBNull(i))
                return null;

            ColumnValue value = reader.GetColumnValue(i);

            return value.Type == ColumnType.Null ? null : value.StrValue ?? Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
        }

        return null;
    }
}
