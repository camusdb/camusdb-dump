
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Client;

namespace CamusDB.Dump;

/// <summary>A column of a table and its type as <c>SHOW COLUMNS</c> writes it, for example <c>STRING(64)</c>.</summary>
internal sealed record ColumnTypeInfo(string Field, string Type);

/// <summary>
/// Checks the declared type of each column of a table before its rows are read. The dump stops for a
/// type that this tool does not know.
///
/// <para><b>Why the check is necessary.</b> A server can have a column type that is newer than this
/// tool. Over gRPC, a CamusDB.Client release that does not know the type read each value as NULL with
/// no error, up to 0.19.8. camus-dump 0.9.5 wrote NULL for every <c>JSONB</c> and <c>NUMERIC</c> value
/// that way, and the dump loaded with no error. Over REST, the client reads such a value by its JSON
/// token, so the literal can have the wrong type. The declared type is the one source that names the
/// type on each protocol, so the check reads it.</para>
///
/// <para><b>Keep this list in step with <see cref="SqlLiteral.Render"/>.</b> A name is known only when
/// that method writes a literal for its values. A new type needs a literal form there first, and then
/// its name here.</para>
/// </summary>
internal static class ColumnTypeCatalog
{
    /// <summary>
    /// The type names that the server writes in the <c>Type</c> field of <c>SHOW COLUMNS</c>, for the
    /// types that <see cref="SqlLiteral"/> can write. Compared without regard to case.
    ///
    /// <para>Since 2026-06-26 the server writes the SQL name (<c>INT64</c>, <c>OID</c>). Before that it
    /// wrote the name of its <c>ColumnType</c> member (<c>Integer64</c>, <c>Id</c>), and the first view
    /// release wrote that name in lower case for a view. Both forms are here, so that a dump of an
    /// older server does not stop. Most member names are SQL names in another case, so only three
    /// are added. <c>INT</c> and <c>SMALLINT</c> are ranges of <c>INT64</c>.</para>
    /// </summary>
    private static readonly HashSet<string> KnownScalarTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        // SQL names.
        "OID", "STRING", "INT64", "INT", "SMALLINT", "FLOAT64", "FLOAT32", "BOOL", "BYTES", "DATE",
        "DATETIME", "UUID", "NUMERIC", "JSONB",

        // ColumnType member names that are not SQL names, from older servers. A bare "Array" has
        // no element type: the server wrote it before ARRAY(T).
        "Id", "Integer64", "Array",
    };

    /// <summary>
    /// The columns of a table, with the type of each one. <c>SHOW COLUMNS</c> needs the
    /// <c>SELECT</c> privilege on the table, the same as the dump of its rows.
    /// </summary>
    public static async Task<List<ColumnTypeInfo>> ReadAsync(
        Func<string, CamusCommand> createCommand, string table, CancellationToken cancellationToken)
    {
        using CamusCommand cmd = createCommand("SHOW COLUMNS FROM " + SqlLiteral.Identifier(table, "table"));
        using CamusDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        int field = reader.GetOrdinal("Field");
        int type = reader.GetOrdinal("Type");

        List<ColumnTypeInfo> columns = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            columns.Add(new ColumnTypeInfo(reader.GetString(field), reader.IsDBNull(type) ? "" : reader.GetString(type)));

        return columns;
    }

    /// <summary>
    /// The first column whose type this tool does not know, or null when it knows every type.
    /// </summary>
    public static ColumnTypeInfo? FindUnknown(IEnumerable<ColumnTypeInfo> columns)
        => columns.FirstOrDefault(column => !IsKnown(column.Type));

    /// <summary>
    /// True when <see cref="SqlLiteral"/> can write the values of a column of this type.
    ///
    /// <para>A type can carry a parameter list of numbers, such as <c>STRING(64)</c> or
    /// <c>BYTES(1024)</c>. The list does not change the literal form, so only the name is checked. An
    /// array type, <c>ARRAY(T)</c>, is known when its element type is known.</para>
    /// </summary>
    public static bool IsKnown(string type)
    {
        string name = type.Trim();

        if (name.StartsWith("ARRAY(", StringComparison.OrdinalIgnoreCase) && name.EndsWith(')'))
        {
            string element = name["ARRAY(".Length..^1];

            // No array of arrays exists, and SqlLiteral writes only one level.
            return !element.TrimStart().StartsWith("ARRAY", StringComparison.OrdinalIgnoreCase) && IsKnownScalar(element);
        }

        return IsKnownScalar(name);
    }

    private static bool IsKnownScalar(string type)
    {
        string name = type.Trim();
        int open = name.IndexOf('(');

        if (open >= 0)
        {
            if (!name.EndsWith(')') || !IsNumberList(name[(open + 1)..^1]))
                return false;

            name = name[..open].TrimEnd();
        }

        return KnownScalarTypes.Contains(name);
    }

    private static bool IsNumberList(string list)
    {
        string[] parts = list.Split(',', StringSplitOptions.TrimEntries);

        return parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
    }
}
