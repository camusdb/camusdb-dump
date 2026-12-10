
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using NUnit.Framework;

namespace CamusDB.Dump.Tests;

// An object whose state for PUBLIC needs a statement is created in one transaction with that statement, so that
// a target with transactional_ddl_enabled on never shows a closed function open to every user, and a load that
// stops leaves no object behind. An object with the default state is written as before, with no transaction.
public sealed class TestPublicExecuteStatements
{
    private const string CreateBand = "CREATE FUNCTION band(x INT64) RETURNS INT64 LANGUAGE csharp AS $$ return x / 10; $$";

    private const string CreateNote = "CREATE PROCEDURE note(t STRING) LANGUAGE csharp AS $$ await Sql.ExecuteAsync(\"SELECT 1\"); $$";

    private static readonly FunctionInfo Band = new("band", "author", CreateBand);

    private static readonly ExtensionInfo Geo = new("geo", "1.2.0", []);

    [Test]
    public void TestAClosedFunctionIsCreatedAndClosedInOneTransaction()
    {
        // band is not listed, so PUBLIC may not execute it.
        PublicExecuteCatalog catalog = PublicExecuteCatalog.FromRows([("PROCEDURE shop.note", "EXECUTE")]);

        Assert.That(FunctionCatalog.CreateStatements(Band, "root", catalog.StatementFor(Band)), Is.EqualTo(new[]
        {
            "BEGIN;",
            CreateBand + ";",
            "REVOKE EXECUTE ON FUNCTION `band` FROM PUBLIC;",
            "ALTER FUNCTION `band` OWNER TO `author`;",
            "COMMIT;",
        }));

        // Loaded by its owner: no OWNER TO, and the REVOKE still commits with the CREATE.
        Assert.That(FunctionCatalog.CreateStatements(Band, "author", catalog.StatementFor(Band)), Is.EqualTo(new[]
        {
            "BEGIN;",
            CreateBand + ";",
            "REVOKE EXECUTE ON FUNCTION `band` FROM PUBLIC;",
            "COMMIT;",
        }));
    }

    [Test]
    public void TestAnOpenFunctionIsWrittenAsBefore()
    {
        PublicExecuteCatalog catalog = PublicExecuteCatalog.FromRows([("FUNCTION shop.band", "EXECUTE")]);

        Assert.That(FunctionCatalog.CreateStatements(Band, "root", catalog.StatementFor(Band)), Is.EqualTo(new[]
        {
            CreateBand + ";",
            "ALTER FUNCTION `band` OWNER TO `author`;",
        }));
    }

    [Test]
    public void TestAnExtensionWithAStatementForPublicIsInstalledInOneTransaction()
    {
        PublicExecuteCatalog closed = PublicExecuteCatalog.FromRows([("FUNCTION shop.band", "EXECUTE")]);
        PublicExecuteCatalog open = PublicExecuteCatalog.FromRows([("EXTENSION shop.geo", "EXECUTE")]);
        PublicExecuteCatalog byDefault = PublicExecuteCatalog.FromRows([("EXTENSION shop.geo", "EXECUTE (functions only)")]);

        Assert.That(ExtensionCatalog.CreateStatements(Geo, closed.StatementFor(Geo)), Is.EqualTo(new[]
        {
            "BEGIN;",
            "CREATE EXTENSION `geo` VERSION '1.2.0';",
            "REVOKE EXECUTE ON EXTENSION `geo` FROM PUBLIC;",
            "COMMIT;",
        }));

        Assert.That(ExtensionCatalog.CreateStatements(Geo, open.StatementFor(Geo)), Is.EqualTo(new[]
        {
            "BEGIN;",
            "CREATE EXTENSION `geo` VERSION '1.2.0';",
            "GRANT EXECUTE ON EXTENSION `geo` TO PUBLIC;",
            "COMMIT;",
        }));

        Assert.That(ExtensionCatalog.CreateStatements(Geo, byDefault.StatementFor(Geo)), Is.EqualTo(new[] { "CREATE EXTENSION `geo` VERSION '1.2.0';" }));
    }

    [Test]
    public void TestAnOpenProcedureGetsItsOwnerAndThenItsGrantInOneTransaction()
    {
        PublicExecuteCatalog catalog = PublicExecuteCatalog.FromRows([("PROCEDURE shop.note", "EXECUTE")]);
        ProcedureInfo owned = new("note", "author", CreateNote);

        Assert.That(ProcedureCatalog.CreateStatements(owned, catalog.StatementFor(owned)), Is.EqualTo(new[]
        {
            "BEGIN;",
            CreateNote + ";",
            "ALTER PROCEDURE `note` OWNER TO `author`;",
            "GRANT EXECUTE ON PROCEDURE `note` TO PUBLIC;",
            "COMMIT;",
        }));
    }

    [Test]
    public void TestAProcedureWithNoStatementForPublicIsWrittenAsBefore()
    {
        PublicExecuteCatalog open = PublicExecuteCatalog.FromRows([("PROCEDURE shop.note", "EXECUTE")]);
        PublicExecuteCatalog closed = PublicExecuteCatalog.FromRows([]);
        ProcedureInfo ownerless = new("note", null, CreateNote);
        ProcedureInfo owned = new("note", "author", CreateNote);

        // An ownerless procedure stays closed on the target, so it has no statement for PUBLIC.
        Assert.That(ProcedureCatalog.CreateStatements(ownerless, open.StatementFor(ownerless)), Is.EqualTo(new[] { CreateNote + ";" }));

        Assert.That(ProcedureCatalog.CreateStatements(owned, closed.StatementFor(owned)), Is.EqualTo(new[]
        {
            CreateNote + ";",
            "ALTER PROCEDURE `note` OWNER TO `author`;",
        }));
    }

    [Test]
    public void TestAServerWithoutExecuteGetsNoTransaction()
    {
        ProcedureInfo owned = new("note", "author", CreateNote);

        // An older server: no SHOW GRANTS FOR PUBLIC, or an account named public whose grants are on tables.
        foreach (PublicExecuteCatalog catalog in new[] { PublicExecuteCatalog.Default, PublicExecuteCatalog.FromRows([("shop.items", "SELECT")]) })
        {
            Assert.That(FunctionCatalog.CreateStatements(Band, "author", catalog.StatementFor(Band)), Is.EqualTo(new[] { CreateBand + ";" }));
            Assert.That(ExtensionCatalog.CreateStatements(Geo, catalog.StatementFor(Geo)), Is.EqualTo(new[] { "CREATE EXTENSION `geo` VERSION '1.2.0';" }));
            Assert.That(ProcedureCatalog.CreateStatements(owned, catalog.StatementFor(owned)), Has.None.EqualTo("BEGIN;"));
        }
    }

    [Test]
    public void TestEachTransactionEndsBeforeTheNextObject()
    {
        // Several closed objects in a row, as the dump writes them: each block commits before the next begins, so a
        // later object can depend on an earlier one, and no block holds a USE, which camus-cli refuses in a transaction.
        PublicExecuteCatalog catalog = PublicExecuteCatalog.FromRows([]);
        FunctionInfo[] functions = [Band, new FunctionInfo("rank", null, "CREATE FUNCTION rank() RETURNS INT64 LANGUAGE csharp AS $$ return 1; $$")];

        List<string> script = functions.SelectMany(f => FunctionCatalog.CreateStatements(f, "root", catalog.StatementFor(f))).ToList();

        int depth = 0;

        foreach (string statement in script)
        {
            if (statement == "BEGIN;")
                Assert.That(++depth, Is.EqualTo(1), "a transaction begins inside another");
            else if (statement == "COMMIT;")
                Assert.That(--depth, Is.EqualTo(0), "a COMMIT without a BEGIN");
            else
                Assert.That(statement, Does.Not.StartWith("USE "));
        }

        Assert.That(depth, Is.EqualTo(0));
        Assert.That(script.Count(statement => statement == "BEGIN;"), Is.EqualTo(2));
    }
}
