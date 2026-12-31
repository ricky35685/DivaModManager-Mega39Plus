using System.Text.Json;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairTrackingTests
{
    private const int Id = 68000, Pv = 96500;
    private const string Secret = "https://drive.google.com/file/d/Private/view?resourcekey=private-key";
    private static readonly SongEditService Editor = new();
    private static readonly PackRevision Earlier = new("before", "1.0", 1000);
    private static readonly PendingPack OldPending = new(Earlier, Secret, DateTimeOffset.UtcNow);
    private static readonly SongPackRelease Page = new()
    {
        Id = Id, Title = "Example", Version = "2.0", Updated = 1790900000, Author = "Test"
    };
    private static readonly RepairSource Remote = new(Page, new PackSource("File", Secret), "", false);

    private static SongPackStore Setup(PackWorkspace temp, PackPreference? preference = null)
    {
        temp.CreatePack("Mods/Local", "1.0", Pv);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(new PackCatalog { Releases = new() { [Id] = Page } });
        if (preference != null)
            store.Save(new PackPreferences { Items = new() { [Id] = preference } });
        return store;
    }

    private static RepairTarget Target(PackWorkspace temp) =>
        RepairTarget.Capture(temp.Mods, Path.Combine(temp.Mods, "Local"), default);

    private static RepairComparison Compare(PackWorkspace temp, RepairSource? remote, string version)
    {
        var source = temp.CreatePack(Guid.NewGuid().ToString("N"), version, Pv);
        var original = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Packs);
        return SongEditService.CompareRepairPack(Target(temp), original, source, remote, null, default);
    }

    private static async Task<RepairJournal> Install(PackWorkspace temp, SongPackSession session,
        RepairSource? remote, string version = "2.0")
    {
        using var review = Compare(temp, remote, version);
        var result = await Editor.ApplyRepairAsync(review.Target, review.Original, new(review, Whole: true), default);
        Assert.True(result.Success, result.Message);
        RepairTracking.Record(session, review, result);
        RepairTracking.Record(session, review, result); // Retrying a receipt is idempotent.
        return RepairJournal.Latest(Target(temp))!;
    }

    private static async Task Undo(PackWorkspace temp, SongPackSession session, RepairJournal journal)
    {
        Assert.True((await Editor.UndoRepairAsync(Target(temp), journal, default)).Success);
        RepairTracking.Undo(session, journal);
        RepairTracking.Undo(session, journal);
    }

    [Fact]
    public async Task UndoAfterRestartRemovesOnlyTheLinkCreatedForAnUntrackedCandidate()
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp);
        var journal = await Install(temp, new SongPackSession(temp.Mods, store), Remote);
        var session = new SongPackSession(temp.Mods, store);
        RepairTracking.Undo(session, journal); // The files have not been restored yet.
        Assert.Equal("Local", session.Preferences.Get(Id).LinkedFolder);
        Assert.Equal(Page.Stamp, Assert.Single(session.Preferences.Get(Id).History).Revision.Stamp);
        await Undo(temp, session, journal);
        Assert.Empty(store.ReadPreferences().Items);
        await session.ScanAsync(default);
        Assert.Equal(0, Assert.Single(session.Rows.Where(r => r.Installed)).Id);
        Assert.False(File.Exists(Path.Combine(temp.Mods, "Local", "mod.json")));
    }

    [Fact]
    public async Task UndoRestoresPrivatePreferencesAndTheFullHistoryAtCapacity()
    {
        using var temp = new PackWorkspace();
        var before = new PackPreference
        {
            LinkedFolder = "Local", Seen = false, Ignored = true, ObservedAt = Earlier, Skipped = "skip",
            CustomUrl = Secret, Pending = OldPending, FollowedAt = Earlier,
            History = Enumerable.Range(1, PackPreference.HistoryLimit).Select(i =>
                new InstalledPack("Local", "1.0", Earlier, "previous " + i, DateTimeOffset.UtcNow, null)).ToArray()
        };
        var store = Setup(temp, before);
        var journal = await Install(temp, new SongPackSession(temp.Mods, store), Remote);
        var recorded = store.ReadPreferences().Get(Id);
        Assert.Equal(PackPreference.HistoryLimit, recorded.History.Length);
        Assert.Null(recorded.Pending);
        Assert.Null(recorded.ObservedAt);
        Assert.Null(recorded.Skipped);
        Assert.DoesNotContain("private-key", File.ReadAllText(Path.Combine(journal.DirectoryPath, "repair.json")));
        Assert.DoesNotContain("private-key", File.ReadAllText(Path.Combine(temp.Mods, "Local", "mod.json")));
        await Undo(temp, new SongPackSession(temp.Mods, store), journal);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(store.ReadPreferences().Get(Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterUserEditsAndExplicitClearsSurviveUndo(bool clearAgain)
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp, new PackPreference
        {
            Pending = OldPending, LinkedFolder = "Local", ObservedAt = Earlier, Ignored = true, Skipped = "old"
        });
        var session = new SongPackSession(temp.Mods, store);
        var journal = await Install(temp, session, Remote);
        session.Change(Id, p => p.Follow(Page).Queue(Page, "later") with
        {
            Ignored = true, Skipped = "later", CustomUrl = Secret, LinkedFolder = "Corrected",
            ObservedAt = PackRevision.From(Page)
        });
        if (clearAgain)
            session.Change(Id, p => p with
            {
                Pending = null, Ignored = false, Skipped = null, LinkedFolder = null, ObservedAt = null
            });
        var expected = session.Preferences.Get(Id) with { History = Array.Empty<InstalledPack>() };
        await Undo(temp, new SongPackSession(temp.Mods, store), journal);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(store.ReadPreferences().Get(Id)));
    }

    [Fact]
    public async Task AManualConfirmationAfterRepairKeepsItsOwnLinkAndBothUnrelatedReceipts()
    {
        using var temp = new PackWorkspace();
        var old = new InstalledPack("Local", "1.0", Earlier, "Old", DateTimeOffset.UtcNow, null);
        var store = Setup(temp, new PackPreference().Record(old));
        var session = new SongPackSession(temp.Mods, store);
        var journal = await Install(temp, session, Remote);
        var latest = new InstalledPack("Other", "3.0", new PackRevision("new", "3.0", 3000),
            "手动确认", DateTimeOffset.UtcNow, null);
        session.Change(Id, p => p.Record(latest) with { Skipped = "later" });
        await Undo(temp, session, journal);
        var restored = store.ReadPreferences().Get(Id);
        Assert.Equal(new[] { latest, old }, restored.History);
        Assert.Equal("Other", restored.LinkedFolder);
        Assert.Equal("later", restored.Skipped);
    }

    [Fact]
    public async Task ConsecutiveReinstallsCanBeUndoneInOrderWithoutResurrectingOldPendingDownloads()
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp, new PackPreference { Pending = OldPending });
        var session = new SongPackSession(temp.Mods, store);
        var first = await Install(temp, session, Remote);
        var next = Remote with { Release = Page with { Version = "3.0" }, Linked = true };
        var second = await Install(temp, session, next, "3.0");
        session.Change(Id, p => p.Queue(next.Release, "later"));
        await Undo(temp, session, second);
        Assert.Equal("2.0", Assert.Single(session.Preferences.Get(Id).History).ConfigVersion);
        await Undo(temp, new SongPackSession(temp.Mods, store), first);
        var restored = store.ReadPreferences().Get(Id);
        Assert.Empty(restored.History);
        Assert.Null(restored.LinkedFolder);
        Assert.Equal("later", restored.Pending.Source);
    }

    [Fact]
    public async Task FailedAndPartialRepairsNeverStartTrackingOrChangeTheInstalledRevision()
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp);
        var session = new SongPackSession(temp.Mods, store);
        File.Delete(Path.Combine(temp.Mods, "Local", "rom", "script", $"pv_{Pv}_hard.dsc"));
        using var review = Compare(temp, Remote, "1.0");
        var partial = await Editor.ApplyRepairAsync(review.Target, review.Original,
            new(review, Assets: new[] { Assert.Single(review.Assets) }), default);
        RepairTracking.Record(session, review, SongEditResult.Failed("Failed", partial.BackupPath));
        RepairTracking.Record(session, review, partial);
        Assert.False(store.IsEnabled);
        Assert.Empty(session.Preferences.Items);
    }

    [Fact]
    public async Task ALocalInstallCannotConfirmADifferentRemoteReviewForTheSameFolder()
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp);
        var session = new SongPackSession(temp.Mods, store);
        using var suggested = Compare(temp, Remote, "2.0");
        using var local = Compare(temp, null, "2.0");
        var result = await Editor.ApplyRepairAsync(local.Target, local.Original, new(local, Whole: true), default);
        RepairTracking.Record(session, suggested, result);
        Assert.False(store.IsEnabled);
        Assert.Empty(session.Preferences.Items);
    }

    [Fact]
    public async Task InstallingAnOlderLocalBackupDoesNotClaimTheOnlineReleaseAndUndoRestoresItsReceipt()
    {
        using var temp = new PackWorkspace();
        var store = Setup(temp);
        var session = new SongPackSession(temp.Mods, store);
        await Install(temp, session, Remote);
        await session.ScanAsync(default);
        Assert.NotNull(Assert.Single(session.Rows).Receipt);
        var local = await Install(temp, session, null, "1.0");
        await session.ScanAsync(default);
        var current = Assert.Single(session.Rows);
        Assert.Null(current.Receipt);
        Assert.True(current.UpdateAvailable);
        Assert.Equal("1.0", current.VersionText);
        Assert.Single(current.Preference.History);
        await Undo(temp, session, local);
        await session.ScanAsync(default);
        var previous = Assert.Single(session.Rows);
        Assert.Equal("2.0", previous.Receipt.ConfigVersion);
        Assert.False(previous.UpdateAvailable);
    }

    [Fact]
    public void OlderOrDifferentlyLabelledMirrorDoesNotConfirmTheLatestRelease()
    {
        using var temp = new PackWorkspace();
        Setup(temp);
        foreach (var source in new[]
        {
            Remote.Source with { SourceUpdated = 1000 }, Remote.Source with { SourceVersion = "1.5" }
        })
        {
            using var review = Compare(temp, Remote with { Source = source }, "2.0");
            var revision = RepairTracking.ConfirmedRevision(review);
            Assert.Null(revision.Stamp);
            Assert.Equal(0, revision.Updated);
        }
    }
}
