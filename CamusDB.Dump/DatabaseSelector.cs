/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dump;

/// <summary>
/// The name a request gives to the server to select a database: the database name, or
/// <c>database@edition</c> to select one schema edition of it.
///
/// <para>The two parts go to different places. A connection takes the whole selector. <c>CREATE DATABASE</c>
/// and <c>USE</c> take the database name only: the edition belongs to the source, and a database that a dump
/// restores has the edition <c>base</c> only.</para>
/// </summary>
/// <param name="Name">The database name, without the edition.</param>
/// <param name="Edition">The edition, or null when the request names none.</param>
internal sealed record DatabaseSelector(string Name, string? Edition = null)
{
    /// <summary>
    /// Splits a selector at its first <c>@</c>. A malformed one, such as <c>shop@</c> or <c>shop@a@b</c>,
    /// keeps its text, so that the server gets it as the user wrote it and refuses it with its own message.
    /// </summary>
    public static DatabaseSelector Parse(string text)
    {
        int separator = text.IndexOf('@');

        return separator < 0
            ? new DatabaseSelector(text)
            : new DatabaseSelector(text[..separator], text[(separator + 1)..]);
    }

    /// <summary>The selector, in the form a connection takes it.</summary>
    public override string ToString() => Edition is null ? Name : Name + "@" + Edition;
}
