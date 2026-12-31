using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class BatchPreferenceTests
{
    [Fact]
    public void FollowCapturesEachSitesOwnRevisionAndPublishesOnce()
    {
        using var files = new PackWorkspace();
        var store = new SongPackStore(files.Mods, files.Root);
        var releases = new Dictionary<int, SongPackRelease>
        {
            [31] = new() { Id = 31, Title = "曲包甲", Version = "1.5", Updated = 101 },
            [-31] = new() { Id = -31, Title = "曲包乙", Version = "2.8", Updated = 205 }
        };
        store.Save(new PackCatalog { Releases = releases });
        var session = new SongPackSession(files.Mods, store);
        var changes = 0;
        session.Changed += () => changes++;
        var calls = 0;
        session.Change(new[] { 0, -31, 31, -31, int.MinValue, 31 }, (id, previous) =>
        {
            calls++;
            return previous.Follow(releases[id]);
        });

        Assert.Equal(1, changes);
        Assert.Equal(2, calls);
        var saved = store.ReadPreferences();
        Assert.Equal(2, saved.Items.Count);
        foreach (var (id, release) in releases)
        {
            var state = saved.Get(id);
            Assert.True(state.Seen);
            Assert.Equal(PackRevision.From(release), state.FollowedAt);
            Assert.Empty(state.History);
        }
    }

    [Fact]
    public void FailedBatchLeavesExistingPreferencesAndVisibleRowsAlone()
    {
        using var files = new PackWorkspace();
        var store = new SongPackStore(files.Mods, files.Root);
        var session = new SongPackSession(files.Mods, store);
        session.Change(22, previous => previous with { Seen = true });
        var before = File.ReadAllBytes(store.PreferencesPath);
        var rows = session.Rows;
        var preferences = session.Preferences;
        var changes = 0;
        session.Changed += () => changes++;
        Assert.Throws<InvalidOperationException>(() => session.Change(new[] { 22, 44 }, (id, previous) =>
            id == 44 ? throw new InvalidOperationException() : previous with { Ignored = true }));
        Assert.Same(rows, session.Rows);
        Assert.Same(preferences, session.Preferences);
        Assert.Equal(before, File.ReadAllBytes(store.PreferencesPath));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void IgnoreAndRestoreKeepTheRepairUndoHistoryAndUnselectedPreferences()
    {
        var previous = new PackPreference { LinkedFolder = "A" };
        var receipt = new InstalledPack("A", "1", new PackRevision("a", "1", 10), "测试", DateTimeOffset.Now, "Backup")
        {
            BeforeRepair = RepairRestore.Capture(previous, true)
        };
        var initial = new PackPreferences().Change(new[] { 11, 32 }, p => p.Record(receipt));
        var ignored = initial.Change(new[] { 11 }, (_, p) => p with { Ignored = true });
        var restored = ignored.Change(new[] { 11 }, (_, p) => p with { Ignored = false });

        Assert.True(Assert.Single(ignored.Get(11).History).BeforeRepair.Ignored);
        Assert.False(Assert.Single(restored.Get(11).History).BeforeRepair.Ignored);
        Assert.Same(initial.Get(32), restored.Get(32));
        Assert.False(initial.Get(11).Ignored);
        Assert.Equal("A", restored.Get(11).LinkedFolder);
    }
}
