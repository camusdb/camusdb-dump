/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using NUnit.Framework;

namespace CamusDB.Dump.Tests;

// During a live schema migration, a request that names no edition sees the tables of both editions, so a dump by
// the database name alone held a renamed table two times. The dump selects the new edition instead and says so. An
// edition that the user names is kept, and a database with no live migration is dumped as before.
public sealed class TestSchemaEditions
{
    private static readonly DateTimeOffset Began = new(2026, 1, 16, 3, 47, 11, 871, TimeSpan.Zero);

    private static readonly DateTimeOffset Committed = new(2026, 1, 16, 3, 52, 0, 0, TimeSpan.Zero);

    private static EditionInfo Base(string state = "Current") => new(0, "base", state, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static EditionInfo V2(string state) => new(1, "v2", state, "base", Began, Committed);

    private static PointInTime At(string instant) => PointInTime.Resolve(new Options { AsOf = instant })!;

    [TestCase("shop", "shop", null)]
    [TestCase("shop@v2", "shop", "v2")]
    [TestCase("shop@", "shop", "")]
    [TestCase("shop@a@b", "shop", "a@b")]
    public void TestASelectorSplitsAndKeepsItsText(string text, string name, string? edition)
    {
        DatabaseSelector selector = DatabaseSelector.Parse(text);

        Assert.That(selector.Name, Is.EqualTo(name));
        Assert.That(selector.Edition, Is.EqualTo(edition));
        Assert.That(selector.ToString(), Is.EqualTo(text));
    }

    [Test]
    public void TestTheNewEditionOfALiveMigrationIsSelected()
    {
        (DatabaseSelector selected, EditionInfo? edition) = EditionCatalog.Select(new DatabaseSelector("shop"), [V2("Active"), Base()]);

        Assert.That(selected.ToString(), Is.EqualTo("shop@v2"));
        Assert.That(edition!.Name, Is.EqualTo("v2"));
    }

    [TestCase("base", "base")]
    [TestCase("V2", "v2")]
    public void TestAnEditionThatTheUserNamesIsKept(string named, string reported)
    {
        DatabaseSelector selector = new("shop", named);
        (DatabaseSelector selected, EditionInfo? edition) = EditionCatalog.Select(selector, [V2("Active"), Base()]);

        Assert.That(selected, Is.EqualTo(selector));
        Assert.That(edition!.Name, Is.EqualTo(reported));
    }

    // Only Active has two editions for a request that names none. The name alone must stay, so that a dump with no
    // live migration opens no second connection and writes the same header as before.
    [TestCase("Completing", "Retired", "v2")]
    [TestCase("Current", "Retired", "v2")]
    [TestCase("RollingBack", "Current", "base")]
    [TestCase("RolledBack", "Current", "base")]
    public void TestTheNameAloneStaysWithoutALiveMigration(string newState, string previousState, string read)
    {
        (DatabaseSelector selected, EditionInfo? edition) = EditionCatalog.Select(new DatabaseSelector("shop"), [V2(newState), Base(previousState)]);

        Assert.That(selected.ToString(), Is.EqualTo("shop"));
        Assert.That(edition!.Name, Is.EqualTo(read));
    }

    [Test]
    public void TestAServerWithoutEditionsChangesNothing()
    {
        (DatabaseSelector selected, EditionInfo? edition) = EditionCatalog.Select(new DatabaseSelector("shop"), []);

        Assert.That(selected.ToString(), Is.EqualTo("shop"));
        Assert.That(edition, Is.Null);
    }

    // The name goes into a comment of the dump, where a line break would start a statement.
    [Test]
    public void TestAnEditionNameThatIsNotAnIdentifierIsRefused()
    {
        EditionInfo hostile = V2("Active") with { Name = "v2\nDROP DATABASE shop;" };

        Assert.Throws<DumpException>(() => EditionCatalog.Select(new DatabaseSelector("shop"), [hostile, Base()]));
    }

    [Test]
    public void TestTheChosenEditionIsNamedInAWarning()
    {
        DumpWarnings warnings = new(strict: true);

        EditionCatalog.NoteSelection(new EditionConnection(null!, new DatabaseSelector("shop", "v2"), V2("Active"), Chosen: true, Unreadable: false), warnings);

        Assert.That(warnings.Summaries().Single(), Does.Contain("new edition 'v2'").And.Contain("--database shop@base"));
    }

    [Test]
    public void TestAnEditionThatTheUserNamedGetsNoWarning()
    {
        DumpWarnings warnings = new(strict: false);

        EditionCatalog.NoteSelection(new EditionConnection(null!, new DatabaseSelector("shop", "v2"), V2("Active"), Chosen: false, Unreadable: false), warnings);
        EditionCatalog.NoteSelection(new EditionConnection(null!, new DatabaseSelector("shop", "v2"), null, Chosen: false, Unreadable: true), warnings);

        Assert.That(warnings.Any, Is.False);
    }

    [Test]
    public void TestRefusedEditionsAreNoted()
    {
        DumpWarnings warnings = new(strict: false);

        EditionCatalog.NoteSelection(new EditionConnection(null!, new DatabaseSelector("shop"), null, Chosen: false, Unreadable: true), warnings);

        Assert.That(warnings.Summaries().Single(), Does.Contain("SHOW EDITIONS was refused").And.Contain("--database shop@edition"));
    }

    // Between BEGIN EDITION and the commit of the block, only some rows have their new columns.
    [TestCase("2026-01-16 03:40:00+00:00")]
    [TestCase("2026-01-16 03:50:00+00:00")]
    public void TestAnInstantBeforeALiveEditionIsRefused(string instant)
    {
        DumpException? refused = Assert.Throws<DumpException>(() => EditionCatalog.CheckPointInTime(
            new DatabaseSelector("shop", "v2"), V2("Active"), At(instant), new DumpWarnings(strict: false)));

        Assert.That(refused!.Message, Does.Contain("started at 2026-01-16 03:52:00.000+00:00").And.Contain("--database shop@base"));
    }

    [Test]
    public void TestAnInstantBeforeACompletedEditionIsNoted()
    {
        DumpWarnings warnings = new(strict: false);

        EditionCatalog.CheckPointInTime(new DatabaseSelector("shop"), V2("Current"), At("2026-01-16 03:40:00+00:00"), warnings);

        Assert.That(warnings.Summaries().Single(), Does.Contain("before the schema edition 'v2' started"));
    }

    [Test]
    public void TestAnInstantThatTheEditionCoversIsSilent()
    {
        DumpWarnings warnings = new(strict: false);

        EditionCatalog.CheckPointInTime(new DatabaseSelector("shop", "v2"), V2("Active"), At("2026-01-16 03:52:00+00:00"), warnings);
        EditionCatalog.CheckPointInTime(new DatabaseSelector("shop", "base"), Base(), At("2026-01-16 03:40:00+00:00"), warnings);
        EditionCatalog.CheckPointInTime(new DatabaseSelector("shop", "v2"), V2("Active"), pointInTime: null, warnings);
        EditionCatalog.CheckPointInTime(new DatabaseSelector("shop"), edition: null, At("2026-01-16 03:40:00+00:00"), warnings);

        Assert.That(warnings.Any, Is.False);
    }

    [Test]
    public void TestAnExcludedNameThatMatchesNoDatabaseIsNoted()
    {
        DumpWarnings warnings = new(strict: false);

        DatabaseCatalog.NoteUnknownExclusions(["STORE", "old_shop"], ["store", "plain"], warnings);

        Assert.That(warnings.Summaries().Single(), Does.Contain("'old_shop'").And.Contain("SHOW DATABASE ALIASES"));
    }
}
