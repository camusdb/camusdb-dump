
/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using NUnit.Framework;

namespace CamusDB.Dump.Tests;

// The account export writes back each grant that SHOW GRANTS reports, except the ones that would give a user
// more on the target than on the source: a grant on a dropped routine, a named grant on a procedure that has no
// owner, and the account `public`. Each one that is left out is named in a warning. Any other text still fails.
public sealed class TestUserGrants
{
    private static readonly ProcedureOwners NoProcedures = new();

    [Test]
    public void TestADroppedRoutineGrantIsLeftOutAndNamed()
    {
        DumpWarnings warnings = new(strict: false);

        RenderedGrants rendered = UserDumper.RenderGrants(
        [
            new UserGrant("app", "FUNCTION shop.plus_one", "EXECUTE (routine dropped)"),
            new UserGrant("app", "shop.*", "SELECT"),
            new UserGrant("app", "FUNCTION shop.band", "EXECUTE"),
            new UserGrant("bob", "PROCEDURE shop.note", "EXECUTE (routine dropped)"),
        ], NoProcedures, warnings);

        Assert.That(rendered.Statements.Select(s => s.Statement), Is.EqualTo(new[]
        {
            "GRANT SELECT ON `shop`.* TO `app`;",
            "GRANT EXECUTE ON FUNCTION `shop`.`band` TO `app`;",
        }));
        Assert.That(rendered.LeftOut, Is.EquivalentTo(new[] { "app", "bob" }));

        string[] notes = warnings.Summaries().ToArray();
        Assert.That(notes, Has.Length.EqualTo(2));
        Assert.That(notes, Has.Some.Contains("EXECUTE on FUNCTION shop.plus_one to 'app'").And.Contains("EXECUTE (routine dropped)"));
        Assert.That(notes, Has.Some.Contains("EXECUTE on PROCEDURE shop.note to 'bob'"));
    }

    [Test]
    public void TestADroppedRoutineGrantStillCountsAsSeen()
    {
        List<UserGrant> grants =
        [
            new UserGrant("app", "FUNCTION shop.plus_one", "EXECUTE (routine dropped)"),
            new UserGrant("app", "shop.*", "SELECT"),
        ];

        // SHOW USERS counts the row of the dropped routine, so the check of the two reads must count it too.
        Assert.That(UserDumper.TryMatch([new UserDumper.AccountRow("app", false, true, 2)], grants, out _, out string? mismatch), Is.True, mismatch);
        Assert.That(UserDumper.TryMatch([new UserDumper.AccountRow("app", false, true, 1)], grants, out _, out _), Is.False);
    }

    [TestCase("FUNCTION shop.f", "EXECUTE (routine renamed)")]
    [TestCase("FUNCTION shop.f", "execute (routine dropped)")]
    [TestCase("FUNCTION shop.f", "EXECUTE (routine dropped), SELECT")]
    [TestCase("shop.items", "EXECUTE (routine dropped)")]
    [TestCase("FUNCTION shop.bad-name", "EXECUTE (routine dropped)")]
    [TestCase("FUNCTION shop.f\n-- x", "EXECUTE (routine dropped)")]
    public void TestAnyOtherUnknownTextStillFailsTheExport(string target, string privileges)
    {
        DumpWarnings warnings = new(strict: false);

        Assert.Throws<DumpException>(() => UserDumper.RenderGrants([new UserGrant("app", target, privileges)], NoProcedures, warnings));
    }

    [Test]
    public void TestNamedGrantsOnAnOwnerlessProcedureAreLeftOut()
    {
        DumpWarnings warnings = new(strict: false);
        ProcedureOwners owners = new ProcedureOwners().Listed("shop", [("note", null), ("audit", "author")]);

        RenderedGrants rendered = UserDumper.RenderGrants(
        [
            new UserGrant("app", "PROCEDURE shop.note", "EXECUTE"),
            new UserGrant("report", "PROCEDURE shop.NOTE", "EXECUTE"),
            new UserGrant("app", "PROCEDURE shop.audit", "EXECUTE"),
            new UserGrant("app", "FUNCTION shop.note", "EXECUTE"),
        ], owners, warnings);

        Assert.That(rendered.Statements.Select(s => s.Statement), Is.EqualTo(new[]
        {
            "GRANT EXECUTE ON PROCEDURE `shop`.`audit` TO `app`;",
            "GRANT EXECUTE ON FUNCTION `shop`.`note` TO `app`;",
        }));
        Assert.That(rendered.LeftOut, Is.EquivalentTo(new[] { "app", "report" }));

        string note = warnings.Summaries().Single();
        Assert.That(note, Does.StartWith("The inline procedure shop.note has no owner"));
        Assert.That(note, Does.Contain("GRANT EXECUTE ON PROCEDURE shop.note to 'app', 'report'"));
        Assert.That(note, Does.Contain("ALTER PROCEDURE ... OWNER TO"));
    }

    [Test]
    public void TestAGrantOnAProcedureWhoseOwnerIsNotKnownIsLeftOut()
    {
        DumpWarnings warnings = new(strict: false);
        ProcedureOwners owners = new ProcedureOwners()
            .Unreadable("shop", "SHOW PROCEDURES was refused in the database 'shop'; it needs SELECT or CREATE there")
            .Listed("crm", [("audit", "author")]);

        RenderedGrants rendered = UserDumper.RenderGrants(
        [
            new UserGrant("app", "PROCEDURE shop.note", "EXECUTE"),
            new UserGrant("app", "PROCEDURE crm.gone", "EXECUTE"),
            new UserGrant("app", "PROCEDURE billing.close", "EXECUTE"),
            new UserGrant("app", "PROCEDURE crm.audit", "EXECUTE"),
        ], owners, warnings);

        Assert.That(rendered.Statements.Select(s => s.Statement), Is.EqualTo(new[] { "GRANT EXECUTE ON PROCEDURE `crm`.`audit` TO `app`;" }));

        string[] notes = warnings.Summaries().ToArray();
        Assert.That(notes, Has.Length.EqualTo(3));
        Assert.That(notes, Has.All.Contains("cannot tell whether the procedure has an owner"));
        Assert.That(notes, Has.Some.Contains("shop.note").And.Contains("SHOW PROCEDURES was refused in the database 'shop'"));
        Assert.That(notes, Has.Some.Contains("crm.gone").And.Contains("does not list it"));
        Assert.That(notes, Has.Some.Contains("billing.close").And.Contains("were not read"));
    }

    [Test]
    public void TestTheExportReadsTheProceduresOfEachDatabaseThatAProcedureGrantNames()
    {
        UserGrant[] grants =
        [
            new UserGrant("app", "PROCEDURE shop.note", "EXECUTE"),
            new UserGrant("bob", "PROCEDURE SHOP.audit", "EXECUTE"),
            new UserGrant("app", "PROCEDURE crm.gone", "EXECUTE (routine dropped)"),
            new UserGrant("app", "FUNCTION billing.f", "EXECUTE"),
            new UserGrant("app", "stock.*", "SELECT"),
        ];

        Assert.That(UserDumper.ProcedureDatabases(grants), Is.EquivalentTo(new[] { "shop" }));
    }

    [Test]
    public void TestThePublicAccountIsLeftOutWithItsGrants()
    {
        DumpWarnings warnings = new(strict: false);

        List<UserDumper.AccountRow> accounts =
        [
            new UserDumper.AccountRow("Public", false, true, 2),
            new UserDumper.AccountRow("app", false, true, 1),
        ];
        List<UserGrant> grants =
        [
            new UserGrant("public", "shop.*", "SELECT"),
            new UserGrant("public", "FUNCTION shop.f", "EXECUTE"),
            new UserGrant("app", "shop.*", "SELECT"),
        ];

        // Its rows are still part of the count that SHOW USERS reports.
        Assert.That(UserDumper.TryMatch(accounts, grants, out _, out string? mismatch), Is.True, mismatch);

        List<UserDumper.AccountRow> kept = UserDumper.LeaveOutPublicAccounts(accounts, warnings);

        Assert.That(kept.Select(account => account.Name), Is.EqualTo(new[] { "app" }));

        string note = warnings.Summaries().Single();
        Assert.That(note, Does.StartWith("The account 'Public' and its 2 grants are not in the export."));
        Assert.That(note, Does.Contain("Create the account under another name on the target, and grant it again."));
    }

    [Test]
    public void TestUsersLeavesOutThePublicAccountBeforeItsGrantsAreRead()
    {
        DumpWarnings warnings = new(strict: false);

        List<string> users = UserDumper.ResolveNames(new Options { Users = ["PUBLIC", "app", "public"] }, warnings);

        Assert.That(users, Is.EqualTo(new[] { "app" }));
        Assert.That(warnings.Summaries().ToArray(), Has.Length.EqualTo(1));
        Assert.That(warnings.Summaries().Single(), Does.StartWith("The account 'PUBLIC' and its grants are not in the export."));

        // Only that account: nothing to export, and the warning says why, rather than an error about the option.
        Assert.That(UserDumper.ResolveNames(new Options { Users = ["public"] }, new DumpWarnings(strict: false)), Is.Empty);
        Assert.Throws<DumpException>(() => UserDumper.ResolveNames(new Options { Users = [" "] }, new DumpWarnings(strict: false)));
    }

    [Test]
    public void TestTheGrantsBlockNamesWhatTheExportLeftOut()
    {
        UserExport export = new(
            ["app", "bob", "eve"],
            [new GrantStatement("eve", "GRANT SELECT ON `shop`.* TO `eve`;")],
            leftOut: new HashSet<string> { "app" },
            warnings: ["The grant of EXECUTE on FUNCTION shop.f to 'app' is not in the export."]);

        StringWriter output = new();
        export.WriteGrants(output);

        string[] lines = output.ToString().Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        Assert.That(lines, Does.Contain("-- WARNING: The grant of EXECUTE on FUNCTION shop.f to 'app' is not in the export."));
        Assert.That(lines, Does.Contain("-- app: no grants written; see the warnings above."));
        Assert.That(lines, Does.Contain("-- bob: no grants."));
        Assert.That(lines, Does.Contain("GRANT SELECT ON `shop`.* TO `eve`;"));
    }
}
