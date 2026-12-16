
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CommandLine;

namespace CamusDB.Dump;

public sealed class Options
{
    [Option('c', "connection-source", Required = false, HelpText = "Full connection string. Individual options below fill in any key it does not already set.")]
    public string? ConnectionSource { get; set; }

    [Option('e', "endpoint", Required = false, HelpText = "Server endpoint, or a comma-separated pool (default: http://localhost:5096, the gRPC port).")]
    public string? Endpoint { get; set; }

    [Option('d', "database", Required = false, HelpText = "Database to dump (default: test). Use database@edition to dump one schema edition of it; without one, a dump during a schema migration holds the new edition.")]
    public string? Database { get; set; }

    [Option('A', "all-databases", Required = false, HelpText = "Dump every database on the server instead of just one.")]
    public bool AllDatabases { get; set; }

    [Option('X', "exclude-database", Required = false, Separator = ',', HelpText = "With --all-databases, skip these databases (comma-separated, or repeat the option).")]
    public IEnumerable<string> ExcludeDatabases { get; set; } = [];

    [Option("protocol", Required = false, HelpText = "Wire protocol: grpc (default) or rest. Each addresses its own port on the server — pass an endpoint that matches.")]
    public string? Protocol { get; set; }

    [Option('u', "user", Required = false, HelpText = "User to authenticate as.")]
    public string? User { get; set; }

    [Option('p', "password", Required = false, HelpText = "That user's password. Prefer CAMUSDB_PASSWORD or --ask-password: a password on the command line is visible to other processes.")]
    public string? Password { get; set; }

    [Option('W', "ask-password", Required = false, HelpText = "Prompt for the password on the terminal.")]
    public bool AskPassword { get; set; }

    [Option("access-token", Required = false, HelpText = "Bearer token obtained elsewhere, used instead of logging in. Prefer CAMUSDB_ACCESS_TOKEN: a token on the command line is visible to other processes.")]
    public string? AccessToken { get; set; }

    [Option("token-lifetime", Required = false, HelpText = "Seconds to reuse a minted token when the server reports no expiry (default: 600).")]
    public int? TokenLifetime { get; set; }

    [Option("timeout", Required = false, HelpText = "Per-statement timeout in seconds (default: 10).")]
    public int? Timeout { get; set; }

    [Option('t', "table", Required = false, Separator = ',', HelpText = "Dump only these tables (comma-separated, or repeat the option).")]
    public IEnumerable<string> Tables { get; set; } = [];

    [Option('x', "exclude-table", Required = false, Separator = ',', HelpText = "Skip these tables (comma-separated, or repeat the option).")]
    public IEnumerable<string> ExcludeTables { get; set; } = [];

    [Option("users", Required = false, Separator = ',', HelpText = "Also export these database accounts (comma-separated, or repeat the option): a CREATE USER statement without a password, plus every GRANT the server reports for each. CamusDB has no statement that lists accounts, so they have to be named here.")]
    public IEnumerable<string> Users { get; set; } = [];

    [Option("all-users", Required = false, HelpText = "Also export every database account and every grant, read with SHOW USERS and SHOW GRANTS FOR *. Needs a superuser and a server that has those statements; against an older server, name the accounts with --users.")]
    public bool AllUsers { get; set; }

    [Option('w', "where", Required = false, HelpText = "Dump only rows matching this WHERE condition. The text is unparsed SQL and is spliced into the query as given, so never build it from untrusted input.")]
    public string? Where { get; set; }

    [Option("as-of", Required = false, HelpText = "Read every table as of this point in time: a negative offset (-10s, -5m, -1h, -1d), an absolute UTC timestamp ('2026-07-19 20:00:00+00:00'), or Unix epoch milliseconds. Defaults to the instant the dump starts.")]
    public string? AsOf { get; set; }

    [Option("no-as-of", Required = false, HelpText = "Read the latest committed data instead of a fixed point in time. Tables are then no longer read from a common instant.")]
    public bool NoAsOf { get; set; }

    // 100 rows per statement, measured rather than guessed: one row per statement runs 12 to 41 times
    // slower than a batched load (41 on narrow rows, 12 on 8 KB rows), because the cost is a round trip
    // per statement rather than the data,
    // and the throughput curve is flat above about 100 rows. 100 also keeps the statement small enough
    // that a wide table stays well inside the server's 4 MiB gRPC message limit — 100 rows of an 8 KB
    // row is about 805 KB, where 500 rows of the same shape is 4.02 MB and right at the edge.
    [Option('b', "batch", Required = false, Default = 100, HelpText = "Number of rows per INSERT statement.")]
    public int Batch { get; set; }

    [Option('o', "output", Required = false, HelpText = "Write the dump to this file instead of standard output.")]
    public string? Output { get; set; }

    [Option("output-directory", Required = false, HelpText = "Write one <database>.sql file per database into this directory. The directory is created if missing.")]
    public string? OutputDirectory { get; set; }

    [Option('z', "compress", Required = false, HelpText = "Compress the dump: gzip or none. Defaults to gzip when --output ends in .gz, and to none otherwise. Under --output-directory, gzip names the files <database>.sql.gz.")]
    public string? Compress { get; set; }

    [Option("no-create-table", Required = false, HelpText = "Do not emit CREATE TABLE statements.")]
    public bool NoCreateTable { get; set; }

    [Option("no-data", Required = false, HelpText = "Do not emit INSERT statements.")]
    public bool NoData { get; set; }

    [Option("no-indexes", Required = false, HelpText = "Do not emit the CREATE INDEX statements that follow each table.")]
    public bool NoIndexes { get; set; }

    [Option("defer-indexes", Required = false, HelpText = "Emit the CREATE INDEX statements after a table's data rather than before it.")]
    public bool DeferIndexes { get; set; }

    [Option("add-drop-table", Required = false, HelpText = "Emit DROP TABLE IF EXISTS for every dumped table before the first CREATE TABLE, child tables before the tables they reference.")]
    public bool AddDropTable { get; set; }

    [Option("if-not-exists", Required = false, HelpText = "Emit CREATE TABLE IF NOT EXISTS so the dump can be replayed onto an existing schema.")]
    public bool IfNotExists { get; set; }

    [Option("create-database", Required = false, HelpText = "Emit CREATE DATABASE IF NOT EXISTS for the dumped database.")]
    public bool CreateDatabase { get; set; }

    [Option("single-transaction", Required = false, HelpText = "Dump every table from one lock-free serializable snapshot, so the dump is consistent across tables.")]
    public bool SingleTransaction { get; set; }

    [Option("strict", Required = false, HelpText = "Fail instead of emitting NULL when a value has no CamusDB SQL literal.")]
    public bool Strict { get; set; }

    [Option("no-header", Required = false, HelpText = "Omit the leading comment header.")]
    public bool NoHeader { get; set; }

    [Option("no-progress", Required = false, HelpText = "Do not show the progress bars on standard error when the dump is written to --output or --output-directory.")]
    public bool NoProgress { get; set; }
}
