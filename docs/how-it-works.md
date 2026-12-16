# How camus-dump works

This page describes in detail how `camus-dump` behaves, and why. For installation and the list of options, see the [README](../README.md).

## Authentication

A password or a token given on the command line is visible to every local user through the process list, for as long as the dump runs. `CAMUSDB_PASSWORD`, `CAMUSDB_ACCESS_TOKEN` and `--ask-password` avoid that.

The password is exchanged once for a short-lived bearer token, which the driver renews on its own; the password itself never travels with a statement. The dump only reads, so `SELECT` and `SHOW` privileges on the dumped tables are enough. Credentials are refused over plaintext outside loopback — use an `https://` endpoint. The driver refuses them itself, with `CADB0519`, before anything is sent; the server refuses them as well. Where the link is protected some other way, such as a VPN or an SSH tunnel, pass `-c "AllowInsecureCredentials=true"` to accept that. The rows themselves carry no such rule, so camus-dump warns when it sends a dump unencrypted to another host.

Authentication works the same over gRPC (`--protocol grpc`): the exchange rides the server's `CamusAuth` service on the channel that carries the statements, so no HTTP port has to be exposed just to obtain a token.

## Dumping every database

`--all-databases` asks the server for its databases with `SHOW DATABASES` and dumps each one in turn, skipping anything `--exclude-database` names:

```shell
# Every database, as one stream of sections
camus-dump -A -o server.sql

# Every database except two, one file per database under backup/
camus-dump -A -X scratch,tempdb --output-directory backup/
```

Every database is read as of the same instant, since the point in time is fixed once before the first statement goes out. `--single-transaction` is the exception: a transaction belongs to a connection and each database gets its own, so it makes each database internally consistent but does not tie them to a common snapshot.

Each section opens with `CREATE DATABASE IF NOT EXISTS` and a `USE`, whether or not `--create-database` was passed, so one file restores every database in turn. `USE` is not server-side SQL — CamusDB's parser rejects it — but a client reads it and points the statements that follow at that database, which is how [`camus-cli`](https://github.com/camusdb/camussqlsh) takes the whole file. Against a client that does not, dump with `--output-directory`: it writes `<database>.sql` per database, so each file goes back on its own with `-d` pointing at the matching database.

`--exclude-database` takes the names that `SHOW DATABASES` lists. A name that matches none of them excludes nothing, so the dump warns. The usual cause is a database that was renamed with `WITH (ALIAS = true)`: its old name still works in a connection, also with `--database`, but the list has only the current name. `SHOW DATABASE ALIASES` lists the old names.

The other options apply per database. `-t`/`-x` match table names in every one of them, and `-w` filters rows in every table it names — a condition that references a column only some tables have will fail on the others.

## Schema editions

A [schema edition](https://github.com/camusdb/camusdb/blob/main/docs/schema-editions.md) is a named version of the catalog of a database. During a migration, a database has two of them: the previous edition with the old names, types and columns, and the new edition. A dump holds one edition.

```shell
# During a migration from base to v2: the new edition, with a warning
camus-dump -d shop

# The same edition, by name
camus-dump -d shop@v2

# The previous edition
camus-dump -d shop@base
```

When `--database` names no edition, the dump reads `SHOW EDITIONS`. If an edition is `Active`, the dump selects it, and the header shows it (`Database: shop@v2`). `--all-databases` does this for each database. The reasons:

- A request with no edition sees the names of both editions. `SHOW TABLES` lists a renamed table two times, and the dump would hold its rows two times, with different values in a column whose type changed.
- After the deadline of the migration, the server refuses a request with no edition (`CADB0858`). It answers the new edition until the migration ends.
- The server counts a request with no edition as use of the previous edition, and then refuses `COMPLETE EDITION` (`CADB0859`). A dump of the new edition does not stop the completion.

The warning is on standard error and in the footer of the dump, because the dump is not complete for the previous edition: it does not have the tables and the columns that the migration drops. To keep those too, also dump the previous edition by its name before its deadline.

Notes:

- **The restored database has no named edition.** `CREATE DATABASE` and `USE` take the database name without the edition, and a new database has the edition `base` only. A client that connects with `shop@v2` gets `CADB0853` there. It must connect with `shop`.
- **`--as-of` before the migration.** Only rows travel back in time. A column that the migration added, or whose type it changed, has no value in the older rows, so the dump would hold `NULL` for it. While the migration is live, the dump refuses such an instant and names the previous edition, which can be dumped at that instant. After the completion, the dump warns.
- **File names.** With `--output-directory`, the file is `shop.sql` when you name no edition, and `shop@base.sql` when you name one.
- **Privileges.** `SHOW EDITIONS` needs `SELECT`. When the server refuses it, the dump warns and reads the database by its name alone.
- **Grants.** `SHOW GRANTS` reports the name that a table or a database had when the grant was made. A grant that is older than a rename, in a migration or not, is written with the old name. Correct that name in the grants block before you load it.
- A server older than schema editions is dumped as before.

## Users and grants

A dump carries databases, tables, indexes and rows. It does not carry the accounts that reach them,
and a storage revision upgrade empties the user catalog, so after a reimport the server holds the
bootstrap superuser and nothing else. Two options export the accounts, so that the list of grants is
not something you have to keep by hand:

```shell
# Every database, every account and every grant, with the accounts in their own files under backup/
camus-dump -e https://db1.internal:5096 -u admin -A --all-users --output-directory backup/

# One database, plus two named accounts and everything granted to them
camus-dump -e https://db1.internal:5096 -u admin -d shop --users app,reporting -o shop.sql
```

`--all-users` reads the catalog with `SHOW USERS` and `SHOW GRANTS FOR *`. The server answers each of
those from its own snapshot, so camus-dump checks one against the other: every account's grant count
from `SHOW USERS` has to match the grants listed for it. When an account or a grant changes between the
two reads, both are read again, up to three times, and then the dump fails. The check compares counts,
so a revoke and a grant on one account between the two reads can still pass it; take an exact dump while
nobody changes accounts. The export also names the accounts that were superusers and the accounts that
had no password on the source, because `SHOW USERS` reports both.

`--users` reads one account at a time with `SHOW GRANTS FOR name`. Use it against a server older than
`SHOW USERS` — which is often the server a migration dump is taken from — or to export only some
accounts. The two options cannot be combined.

The export is two blocks of SQL, and their order matters. `CREATE USER IF NOT EXISTS` comes first,
because a grant needs its account. The `GRANT` statements come last, because a grant resolves its
object to an immutable id and fails while the database or table is still missing. In a single file
the blocks sit at the top and at the bottom; under `--output-directory` they are written as
`users.sql` and `grants.sql`, to run around the per-database files:

```shell
camus-cli -c "Endpoint=http://db1.internal:5095;Database=test" -f backup/users.sql
camus-cli -c "Endpoint=http://db1.internal:5095;Database=test" -f backup/shop.sql
camus-cli -c "Endpoint=http://db1.internal:5095;Database=test" -f backup/grants.sql
```

Three limits come with it, and the export states each one in a comment at the top of the block:

- **No password is exported.** The server stores a salted verifier, never the password, and
  `CREATE USER` accepts cleartext only, so no statement can restore a login unchanged. Each account
  is created without a password. The server refuses every login to an account with no password, so a
  restored account stays closed until you set one with
  `ALTER USER name IDENTIFIED BY '…';`. It also means the dump file is no more sensitive than it
  already was.
- **Superuser status is not exported.** It is granted only by the bootstrap user at server start, and
  `SHOW GRANTS` does not report it, so an account that was a superuser comes back as an ordinary
  account.
- **An older server cannot list the accounts.** `--all-users` needs `SHOW USERS` and
  `SHOW GRANTS FOR *`, and camus-dump says so when the server rejects them. Against such a server,
  name the accounts with `--users`. A name that no account carries fails the dump rather than being
  passed over, because an account silently missing from the dump is the problem these options exist
  to prevent.

`--all-users` needs a superuser. `--users` needs one too, except for reading your own account.

The grants include `EXECUTE` on an extension, a function or a procedure. What every user may execute (`PUBLIC`) is not a grant of an account. It is part of each database, and the dump of the database sets it; see [EXECUTE for every user](#execute-for-every-user).

The export leaves out some grants that it reads. It names each one in a warning, on standard error and as a `-- WARNING:` line at the top of the grants block. An account whose grants were all left out says `no grants written` instead of `no grants`.

- **A grant on a dropped object.** The server keeps the grant of a dropped extension, function or procedure, and `SHOW GRANTS` lists it with the privileges `EXECUTE (routine dropped)`, also when a new object has the same name now. A restored `GRANT` would give the new object to the user, so the export leaves the grant out. If the user needs the new object, grant it again after the restore.
- **A grant on a procedure with no owner.** With authentication on, the source refuses the SQL of an inline procedure with no owner, also to a user who may call it. On the target, the user who loads the dump owns the procedure, so a restored `GRANT EXECUTE ON PROCEDURE` would let the user run its SQL with the rights of that user, usually an administrator. The export leaves out every such grant, and names the procedure and the users. Give the procedure an owner on the target with `ALTER PROCEDURE ... OWNER TO`, then grant `EXECUTE` again.
- **A grant on a procedure whose owner the export cannot read.** The export reads the owners with `SHOW PROCEDURES` in each database that such a grant names, also a database that the run does not dump. `SHOW PROCEDURES` needs `SELECT` or `CREATE` on the database. When it is refused, when the database does not open, or when the list does not have the procedure, the export cannot tell whether the procedure has an owner. It leaves the grant out, and the warning says why. A grant that is missing can be given again. A grant that hands an administrator's rights to a user does not show anywhere.
- **The account `public`.** An older server accepted an account with that name, in any case. A current server takes `PUBLIC` as every user in `GRANT` and `REVOKE EXECUTE`, and refuses `CREATE USER public`. The export leaves out the account and all its grants. Create the account under another name on the target, and grant it again. With `--users`, the export does not read the grants of that name, because `SHOW GRANTS FOR PUBLIC` lists what every user may execute.

Any other privilege or object that the export does not know stops the run, as before.

## Point in time

By default the dump does **not** read the latest data. It fixes an instant when it starts — a second behind the wall clock, to stay clear of the server's own clock — and reads every table as of that instant with CamusDB's [`AS OF SYSTEM TIME`](https://github.com/camusdb/camusdb/blob/main/docs/time-travel-reads.md) clause. Without that, a row written between the first table's scan and the last one's lands in the dump without whatever it referenced in a table already written, and the dump restores into a state the database was never in.

The instant is recorded at the top of the dump, so a dump can be reproduced exactly:

```
-- Point in time: 2026-07-29 19:15:35.277+00:00
-- Rows read with AS OF SYSTEM TIME '2026-07-29 19:15:35.277+00:00'; table definitions and indexes are current.
```

`--as-of` picks a different instant, in any of the forms the server accepts:

```shell
# Five minutes ago
camus-dump -d mydb --as-of -5m

# An absolute UTC instant — for example, the one a previous dump recorded
camus-dump -d mydb --as-of "2026-07-29 19:15:35.277+00:00"

# Unix epoch milliseconds
camus-dump -d mydb --as-of 1721420000000
```

Offsets take `ms`, `s`, `m`, `h`, `d` and must be negative. A relative offset is resolved to an absolute instant once, before the first statement goes out, rather than passed through — otherwise the server would evaluate it afresh for each table and the tables would not share a snapshot.

Notes:

- **Rows only.** `SHOW CREATE TABLE` and `SHOW INDEXES` have no time-travel form, so the schema in the dump is the current one. A table created after the chosen instant appears with its definition and no rows.
- **Retention bounds how far back you can look.** When the server no longer keeps the history of the instant, the dump fails with `CADB0847` (`SnapshotTooOld`) and prints a hint. This occurs when `--as-of` is older than the retention age, or when the dump runs for longer than the retention age. Use a newer instant, or increase `kahuna.persistent_revision_retention_age_seconds` on the server. A server older than this error code reads such an instant as empty tables.
- **`--single-transaction` replaces it.** The server rejects `AS OF SYSTEM TIME` inside an explicit transaction, which is already pinned to one snapshot; passing `--single-transaction` turns the default off, and passing both it and `--as-of` is an error.
- **`--no-as-of`** reads the latest committed data, with no consistency guarantee across tables.

## Compression and output files

A compressed dump is a plain gzip file. Restore it by decompressing it into the client:

```shell
camus-dump -e http://localhost:5096 -d mydb -o mydb.sql.gz
gunzip -c mydb.sql.gz | camus-cli mydb -f -
```

camus-dump refuses to write compressed bytes to a terminal; redirect standard output, or pass `-o`. The same stream goes straight to object storage, which the cloud CLIs read from standard input:

```shell
set -o pipefail
camus-dump -e https://db1.internal:5096 -d mydb -z gzip | gcloud storage cp - gs://backups/mydb.sql.gz
camus-dump -e https://db1.internal:5096 -d mydb -z gzip | aws s3 cp - s3://backups/mydb.sql.gz
```

Both CLIs keep whatever they received when the dump fails partway, so the object can be a truncated dump that still decompresses cleanly. `pipefail` reports the failure in the exit status. Afterwards, the `-- Dump completed` comment tells a finished database from a cut one: it closes each database's section, so a dump of N databases holds N of them. `--no-header` leaves it out. Above about 50 GB, `aws s3 cp -` also needs `--expected-size`.

A dump holds every row of the database, so `-o` and `--output-directory` create files that only their owner can read or write, and `--output-directory` creates the directory the same way. An existing directory keeps the permissions it has; camus-dump warns when other users can write to it. A path that is already a symbolic link is refused rather than followed, because the dump would truncate whatever is at the far end.

## Data types and indexes

Every type CamusDB stores is dumped as a literal that parses back to the same value: `OID`, `STRING`, `INT64`, `FLOAT64`, `FLOAT32`, `NUMERIC` (as the exact typed literal `NUMERIC '…'`), `BOOL`, `BYTES` (as `X'…'`), `DATE`, `DATETIME`, `UUID`, `JSONB` (as the typed literal `JSONB '…'`), `ARRAY` (as `ARRAY[…]`) and `NULL`.

A `JSONB` document is written in the text form the server gives it: canonical key order, every digit of each number, and a space after each `:` and `,`. That text parses back to the same stored document. A document that holds a JSON escape, such as `\"` or `\n`, has a backslash in its text, so it uses the `E'…'` form described below.

Strings use CamusDB's two literal forms. The plain `'…'` form does no escape processing: a backslash is an ordinary character, and the only special sequence is a doubled quote. The `E'…'` escape form reads a backslash as an escape. A value goes into the escape form when it holds a control character, which the plain form cannot carry, **or a backslash**, and inside that form a backslash is always doubled and a quote is always written `''`, never `\'`.

That last rule is what makes the file reloadable, and it is worth stating why. A client reads the dump before the server does, and it cuts the file into statements at the `;` characters that stand outside a string. Such a splitter has to decide what closes a string: `camus-cli` reads `\'` as an escaped quote, the server reads it as a backslash followed by the closing quote. So a value that ends with a backslash has no plain spelling the two agree on — `'…\'` closes the string for the server and leaves it open for the splitter, which then swallows the statement terminator and merges the next statement into this one. The escape form with every backslash doubled ends at the same character under either reading, and the server decodes it to the original value.

The same rewrite is applied to the `CREATE TABLE` text the server reports, so a `DEFAULT` or a `COMMENT` ending in a backslash is written in the escape form as well.

Any string round-trips, including one holding a backslash, a trailing backslash, both quote characters, a newline, or a NUL.

Indexes — unique, multi-column, covering indexes with `INCLUDE` columns, and GIN indexes on `JSONB` columns — are dumped both inline in `CREATE TABLE` and as separate `CREATE INDEX IF NOT EXISTS` statements, so a dump taken with `--no-create-table` still carries them, and `--defer-indexes` can build them after the rows have loaded. The `IF NOT EXISTS` makes the separate statements a no-op when the table definition already created the index. A GIN index is written as `CREATE INDEX IF NOT EXISTS … USING GIN (col)`, because a plain `CREATE INDEX` asks for an ordered index, and the server refuses an ordered index on a `JSONB` column. An expression index (`CREATE INDEX i ON t ((lower(email)))`) is written with the `Key` field of `SHOW INDEXES`, the key list as the server renders it for `SHOW CREATE TABLE`, because an expression is no identifier and can hold commas. A server older than expression indexes does not send `Key`, and has no expression index to report.

**Non-finite floats** — `NaN`, `Infinity` and `-Infinity` — have no float literal. They are written as the cast of their text form, `CAST('NaN' AS float64)` or `CAST('Infinity' AS float32)`, which keeps the value and its type in a `VALUES` list and in an `ARRAY[…]` element alike. A server with the PostgreSQL float rule reads that cast back as the same value. An older server refuses `CAST('Infinity' AS float64)`, so loading such a dump there fails with an error instead of losing the value. A dump that holds such a value says so once, on standard error and as a `-- WARNING` line in the dump. `-0` is written as `-0.0` and keeps its sign. Before, these values were dumped as `NULL`.

**A column type that is newer than `camus-dump`** stops the dump. Before it writes the first line of a database, the dump reads `SHOW COLUMNS` for each table and compares each `Type` with the types that it can write. For a type that it does not know, the dump stops with an error that names the table, the column and the type, and it writes nothing for that database. Update `camus-dump`, leave out the table with `--exclude-table`, or dump the table definitions without rows with `--no-data`. The check runs over gRPC and REST, and it is skipped with `--no-data`, because a table definition is copied as the server writes it. Up to 0.18.0 there was no check. Over gRPC, the client then read each value of such a type as `NULL` with no warning: camus-dump 0.9.5 wrote `NULL` for every `JSONB` and `NUMERIC` value of a newer server, and the dump loaded with no error.

If a value of an unknown type still gets to the writer, it is dumped as `NULL`. It is counted and printed to standard error at the end of the run, and repeated as `-- WARNING` lines in the dump itself; `--strict` turns it into a failure instead. `DATETIME` values keep their full precision of 100 nanoseconds: a value below a whole millisecond is written with seven fractional digits.

The header has a `-- Server version:` line with the version that the server reports in its node stats. With authentication on, node stats need a superuser or the `MONITOR` privilege. When the server does not answer, the line says `unknown`, and the dump continues.

Over REST (`--protocol rest`), the server sends a non-finite float as the JSON string `"Infinity"`, `"-Infinity"` or `"NaN"`. CamusDB.Client 0.17.1, which this version of camus-dump uses, reads that cell as a string, so the dump writes the quoted text, `'NaN'`. A float column reads that text back as the value, but an array that mixes it with numbers (`ARRAY[1.5, 'NaN']`) is refused when the dump loads. A CamusDB.Client release after 0.17.1 reads the cell as the float value, and a REST dump built on it is the same as a gRPC dump. Until camus-dump uses that release, dump a table that holds such values over gRPC, the default.

One `JSONB` value can be lost in a dump over REST (`--protocol rest`): a document that is only JSON `null`. In the default REST row form, JSON `null` and SQL `NULL` are the same token, so the driver reads that document as SQL `NULL`, and the dump writes `NULL`. A server and a driver that support the REST option `jsonbAsText` send each document as text, and keep the two values apart. camus-dump uses such a driver (CamusDB.Client 0.17.1 or later), so with a server that supports the option, a REST dump keeps JSON `null`. gRPC, the default protocol, always keeps them apart. A `null` inside a larger document is never affected.

A REST dump checks this once, at the start: it reads `SELECT JSONB 'null'` and looks at the result. If the result is SQL `NULL`, the dump prints a warning for each `JSONB` column where it writes SQL `NULL`.

## Sequences

The dump restores every sequence, and the position it has reached:

- **A free-standing sequence** (`CREATE SEQUENCE`) is created before the first table, with every option spelled out, because a column default can draw from it. Its comment follows.
- **A sequence owned by an identity or `serial` column** is created by that column's `CREATE TABLE`. After the table, the dump renames it when the source used another name, restores options that differ from an identity's, and restores its comment.
- **The position** is restored with `SELECT setval('name', n)` after the rows, where `n` is the `reserved_upto` that `SHOW SEQUENCES` reports. A row restored with an explicit value does not advance a sequence, so without this a restored sequence would hand out values that restored rows already hold. A sequence nothing has been drawn from has no position to restore.

Notes:

- **Positions are current.** `SHOW SEQUENCES` has no time-travel form, so the position is read when the dump starts, not as of `--as-of`. It is never below the position at that instant, so a restored sequence never reissues a value a dumped row holds.
- **A `setval` takes about five seconds on the server.** A dump with many drawn sequences takes that much longer to restore.
- **With `--table` or `--exclude-table`**, the dump carries the sequences the dumped tables own and the free-standing sequences their column defaults draw from.
- `--no-create-table` leaves out the `CREATE SEQUENCE` statements, `--no-data` the positions, `--if-not-exists` adds `IF NOT EXISTS`, and `--add-drop-table` drops the free-standing sequences after the tables.
- **`GENERATED ALWAYS AS IDENTITY`** refuses a supplied value, and the dump supplies every value, so the `INSERT` statements of such a table say `OVERRIDING SYSTEM VALUE`, as pg_dump's do. The restored rows keep their identity values.
- A column default that draws from a sequence, and an identity column, reach the dump only through `SHOW CREATE TABLE`. A server older than the release that renders them there loses both, and the restored column has no default.

## C# extensions

The dump installs the C# extensions of the database with `CREATE EXTENSION name VERSION 'v'`, before the sequences and the first table, because a column default, a CHECK constraint or a trigger can use one. An extension is written after the extensions it requires. The dump never carries the extension's code: deploy the same extension files on the target server and list them in its configuration before you load the dump. A server that does not load the named version refuses the statement.

Notes:

- The list comes from `SHOW EXTENSIONS`, which needs a superuser. For any other user the dump carries no extensions and warns once.
- `--no-create-table` leaves out the `CREATE EXTENSION` statements, and `--add-drop-table` drops the extensions with `DROP EXTENSION IF EXISTS` after the tables and sequences, each one before the extensions it requires. A view or a trigger on the target that uses an extension makes that drop fail. A target server older than the `IF EXISTS` form refuses the drop as a syntax error.
- A server older than C# extensions answers `SHOW EXTENSIONS` with an error. The dump then carries no extensions and does not warn, because that server cannot have any.
- The triggers are in the dump; see [Triggers](#triggers).

## Inline functions

The dump creates the inline functions of the database again with the statement of `SHOW CREATE FUNCTION`, after the extensions and before the sequences and the first table. A column default or a CHECK constraint can call a function, and the server resolves the name when the table is created.

- A function is written as `LANGUAGE csharp AS $$ ... $$`, with its whole C# body. The body holds semicolons, so load the dump with a client that reads the text between two equal dollar quotes as one statement.
- The user who loads the dump owns the functions it creates. When a function had another owner, the dump writes `ALTER FUNCTION ... OWNER TO` after it. That statement needs the owner to exist on the target, and the loading user to be a superuser.
- The list comes from `SHOW FUNCTIONS`, which needs `SELECT` or `CREATE` on the database. For any other user the dump carries no functions and warns once.
- `--no-create-table` leaves out the functions. `--add-drop-table` drops them with `DROP FUNCTION IF EXISTS` after the tables. The server refuses to drop a function that a view, or a trigger of a table outside the dump, still calls.

## EXECUTE for every user

On a new database object, every user may execute a function, and nobody but the owner and superusers may execute a procedure. `GRANT` and `REVOKE EXECUTE ... PUBLIC` change that. The dump writes the statement for each extension, function and procedure whose state is not the default:

```sql
REVOKE EXECUTE ON FUNCTION `salary_band` FROM PUBLIC;
GRANT EXECUTE ON PROCEDURE `transfer` TO PUBLIC;
```

- The state comes from `SHOW GRANTS FOR PUBLIC`. A server without the `EXECUTE` privilege has the default for each object, and the dump writes no statement. A dump with only defaults loads on such a server too.
- The statement of a function comes before its `OWNER TO`, so the user who loads the dump can run it as the owner. A user who is not a superuser then needs `EXECUTE` to load a table whose CHECK constraint or column default calls a closed function of another owner. Load such a dump as a superuser.
- The statement of a procedure comes after its `OWNER TO`, because the SQL of a procedure runs with the owner's rights.
- A procedure with no owner stays closed on the target, also when it was open to every user. The dump warns once and names these procedures. The account export leaves out the grants of named users on such a procedure for the same reason; see [Users and grants](#users-and-grants).

Each object that has such a statement is created in one transaction with it, and with its `OWNER TO`:

```sql
BEGIN;
CREATE FUNCTION salary_band(...) RETURNS INT64 LANGUAGE csharp AS $$ ... $$;
REVOKE EXECUTE ON FUNCTION `salary_band` FROM PUBLIC;
ALTER FUNCTION `salary_band` OWNER TO `payroll`;
COMMIT;
```

- **The target needs `transactional_ddl_enabled` on** (the default) for a closed object to be created closed. The server then makes the statements of the transaction one change. No other session can call the function before the `REVOKE`, and a load that stops in the middle leaves no object.
- **With `transactional_ddl_enabled` off**, the statements between `BEGIN` and `COMMIT` still run, but each one commits at once. For a short time between `CREATE` and `REVOKE`, every user can call a closed function or the functions of a closed extension. A load that stops between the two leaves the object open. Turn the setting on for the load (`SET CLUSTER SETTING transactional_ddl_enabled = true`), or check `SHOW GRANTS FOR PUBLIC` on the target after the load.
- The client must run `BEGIN` and `COMMIT` as a transaction, and send the statements between them in it, as camus-cli does. camus-cli must also send `GRANT` and `REVOKE EXECUTE` on an extension, a function or a procedure to the current database, in the open transaction. An older camus-cli sends them to the server with no database, and the load stops at the first one.
- Each transaction holds one object, and commits before the next one, so an object can depend on one that the dump created before it. No transaction holds a `USE`, which camus-cli refuses in a transaction. An object whose state is the default gets no transaction, so the dump of a database with only defaults is the same as before.

## Server settings for inline code

The default server configuration does not accept inline C# code. Before you load a dump that has inline functions, inline triggers or inline procedures, set these keys in the configuration of the target server:

```yaml
inline_functions_enabled: true   # CREATE FUNCTION ... LANGUAGE csharp
inline_triggers_enabled: true    # CREATE TRIGGER ... LANGUAGE csharp
inline_procedures_enabled: true  # CREATE PROCEDURE ... LANGUAGE csharp
```

Without them, the load stops at the first such statement. The dump warns once and names the settings that it needs.

## Triggers

The dump creates the row triggers of the dumped tables again with the statement of `SHOW CREATE TRIGGER`, after the last table and its rows. A trigger that existed while the rows load would fire for each one, and its SQL can write a table that comes later in the dump. The triggers of one table keep their creation order, which is the order they fire in.

- A trigger of an extension is written as `EXTERNAL NAME '...'`. The target needs the same extension, which the dump installs before the first table.
- An inline trigger is written as `LANGUAGE csharp AS $$ ... $$`, with its whole C# body. The target server needs `inline_triggers_enabled` (see [Server settings for inline code](#server-settings-for-inline-code)). The body holds semicolons, so load the dump with a client that reads the text between two equal dollar quotes as one statement.
- The SQL of an inline trigger runs with its owner's rights, and the user who loads the dump owns the triggers it creates. No statement gives a trigger to another user. When a trigger had another owner, the dump warns once and names the triggers.
- A trigger created while authentication was off has no owner. With authentication on, the server refuses the SQL of such a trigger (`CADB0846`). On the target, the user who loads the dump owns the trigger, and its SQL runs with that user's rights. The dump warns once and names these triggers. Examine each body before you load the dump.
- The list comes from `SHOW TRIGGERS`, which needs `SELECT` or `ALTER` on the database. For any other user the dump carries no triggers and warns once. A server older than `SHOW TRIGGERS` answers with an error, and the dump then carries no triggers and does not warn.
- `--no-create-table` leaves out the triggers. `--add-drop-table` writes no `DROP TRIGGER`, because a trigger goes with its table. The triggers of a table that `--table` or `--exclude-table` leaves out are not in the dump.

## Inline procedures

The dump creates the inline procedures of the database again with the statement of `SHOW CREATE PROCEDURE`, after the last table and the triggers. The server compiles a body when it creates the procedure. A body can call the inline functions, which the dump creates first.

- A procedure is written as `LANGUAGE csharp AS $$ ... $$`, with its whole C# body. The body holds semicolons, so load the dump with a client that reads the text between two equal dollar quotes as one statement. The target server needs `inline_procedures_enabled` (see [Server settings for inline code](#server-settings-for-inline-code)).
- A procedure of an extension is part of the extension, which the dump installs. The dump writes no statement for it.
- The SQL of a procedure runs with its owner's rights, and the user who loads the dump owns a procedure that `CREATE PROCEDURE` made. The dump writes `ALTER PROCEDURE ... OWNER TO` after every procedure that has an owner, so the rights do not change with the user who loads the dump. That statement needs the owner to exist on the target, and the loading user to be a superuser or that owner. If the statement fails, the loading user still owns the procedure: create the owner and run the statement again, or drop the procedure.
- A procedure created while authentication was off has no owner. With authentication on, the server refuses the SQL of such a procedure (`CADB0852`). On the target, the user who loads the dump owns the procedure, and its SQL runs with that user's rights. The dump warns once and names these procedures. Examine each body before you load the dump.
- The list comes from `SHOW PROCEDURES`, which needs `SELECT` or `CREATE` on the database. For any other user the dump carries no procedures and warns once. A server older than inline procedures answers with an error, and the dump then carries no procedures and does not warn.
- `--no-create-table` leaves out the procedures. `--add-drop-table` drops them with `DROP PROCEDURE IF EXISTS` after the tables and before the functions.

## Foreign keys

The server checks a foreign key when the statement that writes a row ends. A table that references another table can only be created after that table exists, and its rows can only be inserted after the rows they reference. So camus-dump writes the dump in that order:

- **Tables.** Each table comes after every table it references. Tables that have no foreign key between them keep the order of `SHOW TABLES`. The server refuses a cycle of references between tables, so this order always exists.
- **Rows of a table that references itself.** Each row comes after the row it references, or in the same `INSERT`. A `NULL` in any referencing column means no reference. To put the rows in this order, camus-dump reads the whole table into memory before it writes the first row. Every other table is streamed.
- **Rows that reference each other in a cycle**, such as two employees who are each the other's manager. No order of separate statements is valid for them. They go into one `INSERT` at the end of the table, which ignores `--batch`, and camus-dump prints a warning.
- **Drops.** With `--add-drop-table`, all the `DROP TABLE IF EXISTS` statements come first, child tables before parent tables. The server refuses to drop a table that another table references.

camus-dump reads the foreign keys from the `SHOW CREATE TABLE` text, the only place where the server reports them. Against a server that does not render them there, the dump keeps the order of `SHOW TABLES`.

Some limits remain:

- When `--table` or `--exclude-table` leaves out a table that a dumped table references, camus-dump prints a warning. The load then needs that table to exist already, with the referenced rows.
- A `--where` condition can leave out a parent row while it keeps a child row. The load then fails on the child row.
- With `--add-drop-table`, a drop fails when the target database has a table that is not in the dump and references a dumped table.
