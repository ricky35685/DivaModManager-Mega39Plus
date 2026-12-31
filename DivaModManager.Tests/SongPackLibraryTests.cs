using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongPackLibraryTests
{
    private static readonly SongPackRelease Pack = new()
    {
        Id = 123, Title = "Example pack", Author = "Author", Published = 200, Updated = 200, Version = "1.0"
    };
    private static readonly LocalSongPack Local = new("old folder", "Example", "Author", "v1.0", Pack.Id, 0);

    private static SongPackRow Make(SongPackRelease release, PackPreference? preference = null,
        params LocalSongPack[] locals) => new(release.Id, release, preference ?? new PackPreference(), locals, 150, false);

    private static PackPreference Recorded() => new PackPreference().Record(new InstalledPack(
        Local.Folder, Local.Version, PackRevision.From(Pack), "package.zip", DateTimeOffset.Now, null));

    [Theory]
    [InlineData("https://gamebanana.com/mods/123?ref=source#files", 123)]
    [InlineData("http://www.gamebanana.com/mods/123/", 123)]
    [InlineData("gamebanana.com/mods/123", 123)]
    [InlineData("123", 123)]
    [InlineData("https://gamebanana.com.invalid/mods/123", 0)]
    [InlineData("https://gamebanana.com/sounds/123", 0)]
    [InlineData("https://gamebanana.com/mods/cats/123", 0)]
    [InlineData("file:///mods/123", 0)]
    [InlineData("https://other@gamebanana.com/mods/123", 0)]
    [InlineData("0", 0)]
    public void UsesStableGameBananaModId(string input, int expected)
    {
        Assert.Equal(expected > 0, SongPackRelease.TryGetId(input, out var id));
        Assert.Equal(expected, id);
    }

    [Fact]
    public void DiscoveryIsSortedByPublicationNotBumpsAndReadingSurvivesNewVersions()
    {
        var newer = Make(Pack with { Id = 456, Published = 300, Updated = 300 });
        var older = Make(Pack with { Published = 10, Updated = 800 });
        var original = Make(Pack with { Updated = 600 });
        var rows = new[] { original, older, newer };
        Assert.Equal(new[] { 456, 123 }, SongPackLibrary.Filter(rows, PackView.New, "").Select(row => row.Id));
        Assert.Equal(new[] { older, original }, SongPackLibrary.Filter(rows, PackView.Recent, ""));
        Assert.Empty(SongPackLibrary.Filter(rows, PackView.Updates, ""));
        var read = Make(Pack with { Updated = 700 }, new PackPreference { Seen = true });
        Assert.False(read.IsNew);
        Assert.True(read.InView(PackView.Recent));
        Assert.True(read.Matches("author"));
    }

    [Fact]
    public void FollowIgnoreSkipAndInstallationAreIndependent()
    {
        var following = new PackPreference().Follow(Pack);
        Assert.False(Make(Pack, following).UpdateAvailable);
        var update = Pack with { Updated = 350, Version = "2" };
        Assert.True(Make(update, following).UpdateAvailable);
        var ignored = following with { Ignored = true };
        var hidden = Make(update, ignored, Local);
        Assert.Equal(new[] { PackView.Ignored }, Enum.GetValues<PackView>().Where(hidden.InView));
        Assert.Empty(SongPackLibrary.TrackedIds(new[] { hidden }));
        var installed = Recorded();
        var skipped = installed with { Skipped = update.Stamp };
        var row = Make(update, skipped, Local);
        Assert.Equal("1.0", row.VersionText);
        Assert.False(row.UpdateAvailable);
        Assert.True(Make(update with { Updated = 360 }, skipped, Local).UpdateAvailable);
        Assert.True(Make(update, ignored with { Ignored = false }).UpdateAvailable);
    }

    [Fact]
    public void PendingDownloadPersistsOriginalRevisionEvenIfASecondUpdateArrives()
    {
        var update = Pack with { Updated = 400, Version = "2" };
        var state = Recorded().Queue(update, "Google Drive");
        var row = Make(update, state, Local);
        Assert.Equal("1.0", row.VersionText);
        Assert.True(row.UpdateAvailable);
        Assert.True(row.InView(PackView.Pending));
        var latest = update with { Version = "3", Updated = 500 };
        var installed = state.Record(new InstalledPack(Local.Folder, "2", state.Pending.Revision,
            "latest.7z", DateTimeOffset.UtcNow, "backup"));
        var now = Make(latest, installed, Local with { Version = "2" });
        Assert.Equal("2", now.VersionText);
        Assert.Null(now.Preference.Pending);
        Assert.True(now.UpdateAvailable);
        Assert.Equal(2, installed.History.Length);
        Assert.True(Make(latest, installed, Local with { Version = null }).NeedsReview);
        Assert.False(Make(latest, installed).Installed);
    }

    [Fact]
    public void LinkChangesNotifyEvenWhenTimestampIsReusedAndReorderingIsHarmless()
    {
        var first = new PackSource("first", "https://drive.google.com/file/d/file1/view");
        var second = new PackSource("second", "https://example.org/b");
        var pack = Pack with { Sources = new[] { first, second } };
        var state = new PackPreference().Follow(pack);
        Assert.False(Make(pack with { Sources = new[] { second, first with { Label = "new title" } } }, state).UpdateAvailable);
        Assert.True(Make(pack with { Sources = new[] { second } }, state).UpdateAvailable);
    }

    [Fact]
    public void SameVersionNoticesDistinguishOldDatesFromNewAnnouncementsAndUpgrades()
    {
        var local = Local with { LegacyDate = 100 };
        var hint = Make(Pack, null, local);
        Assert.True(hint.DateOnlyReminder);
        Assert.Equal("日期待核对", hint.Status);
        Assert.Contains("元数据", hint.UpdateReason);
        Assert.True(hint.Matches("日期待核对"));
        var inspection = new PackInspection("Example", "Author", "1.0", "old folder", 1, 0, 0, null, false);
        Assert.Contains("重装", inspection.ReviewReason(hint));
        var changed = Make(Pack with { Updated = 300 }, Recorded(), local);
        Assert.Equal("公告有变动", changed.Status);
        Assert.Contains("版本号相同", changed.UpdateReason);
        Assert.False(changed.DateOnlyReminder);
        var upgrade = Make(Pack with { Version = "2" }, null, local);
        Assert.True(upgrade.NewerVersion);
        Assert.Equal("有新版", upgrade.Status);
        Assert.False(upgrade.DateOnlyReminder);
        Assert.Equal("", Make(Pack, Recorded(), local).UpdateReason);
    }

    [Fact]
    public void LegacyTimestampsAreOnlyHintsAndVersionComparisonIsNumeric()
    {
        var update = Pack with { Updated = 450, Version = "v1.10" };
        var unknown = Local with { LegacyDate = 450, Version = null };
        Assert.True(Make(update, null, unknown).NeedsReview);
        Assert.True(Make(update, null, unknown with { Version = "v1.9" }).UpdateAvailable);
        Assert.True(Make(update, null, unknown with { LegacyDate = 300 }).UpdateAvailable);
        Assert.False(Make(update, null, unknown with { Version = "1.10" }).UpdateAvailable);
        Assert.True(Make(update, null, unknown with { Version = "special edition" }).NeedsReview);
    }

    [Fact]
    public void DiskStateIsPerLibraryAndDoesNotOverwriteDecisionsOnCorruption()
    {
        using var temp = new PackWorkspace();
        var store = new SongPackStore(temp.Mods, temp.Root);
        var prefs = store.ReadPreferences().Change(new[] { 123 }, _ => Recorded().Queue(Pack, "Drive"));
        store.Save(prefs);
        store.Save(prefs.Change(new[] { 456 }, p => p with { Ignored = true }));
        var loaded = new SongPackStore(temp.Mods + Path.DirectorySeparatorChar, temp.Root).ReadPreferences();
        Assert.True(loaded.Get(456).Ignored);
        Assert.Equal("1.0", Assert.Single(loaded.Get(123).History).Revision.Label);
        Assert.Equal("Drive", loaded.Get(123).Pending.Source);
        Assert.Empty(new SongPackStore(Path.Combine(temp.Root, "Other"), temp.Root).ReadPreferences().Items);
        var catalog = new PackCatalog().Merge(new PackSyncResult(new[] { Pack }, Array.Empty<int>(), "", true), DateTimeOffset.UtcNow);
        store.Save(catalog);
        Assert.Equal(Pack.Title, store.ReadCatalog().Releases[Pack.Id].Title);
        File.WriteAllText(store.CatalogPath, "truncated");
        Assert.Empty(store.ReadCatalog().Releases);
        Assert.True(store.ReadPreferences().Get(456).Ignored);
        File.WriteAllText(store.PreferencesPath, "broken");
        Assert.Throws<InvalidDataException>(() => store.ReadPreferences());
        Assert.Equal("broken", File.ReadAllText(store.PreferencesPath));
        Assert.True(File.Exists(store.PreferencesPath + ".bak"));
    }

    [Fact]
    public async Task ManualLinksAreExplicitAndNeverOverwriteExistingMetadata()
    {
        using var temp = new PackWorkspace();
        var path = temp.CreatePack("Manual", "1.0", 9901);
        SongEditService.MovePackageDirectory(path, Path.Combine(temp.Mods, "Manual"));
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(new PackCatalog { Releases = new() { [Pack.Id] = Pack } });
        var session = new SongPackSession(temp.Mods, store);
        await session.ScanAsync(default);
        Assert.Equal(2, session.Rows.Count);
        var manual = session.Rows.Single(r => r.Id == 0);
        session.Link(Pack.Id, manual.Local);
        var linked = Assert.Single(session.Rows);
        Assert.Equal("Manual", linked.Local.Folder);
        Assert.Null(linked.Receipt);
        Assert.Equal(Pack.Stamp, linked.Preference.ObservedAt.Stamp);
        var newer = Pack with { Updated = 500, Version = null };
        Assert.True(Make(newer, linked.Preference, linked.Local).UpdateAvailable);
        Assert.False(File.Exists(Path.Combine(temp.Mods, "Manual", "mod.json")));
        session.Change(Pack.Id, p => p.Record(new InstalledPack("Manual", "1.0", PackRevision.From(Pack),
            "manual", DateTimeOffset.UtcNow, null)));
        SongEditService.MovePackageDirectory(Path.Combine(temp.Mods, "Manual"), Path.Combine(temp.Mods, "Renamed"));
        session.RenameFolder("Manual", "Renamed");
        await session.ScanAsync(default);
        Assert.Equal("Renamed", Assert.Single(session.Rows).Receipt.Folder);
        Assert.Equal("Renamed", store.ReadPreferences().Get(Pack.Id).LinkedFolder);
        session.Link(Pack.Id, null);
        Assert.Equal(2, session.Rows.Count);
    }
}

internal sealed class PackWorkspace : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "dmm-pack-" + Guid.NewGuid().ToString("N"));
    internal string Mods => Path.Combine(Root, "Mods");

    internal PackWorkspace() => Directory.CreateDirectory(Mods);

    internal string CreatePack(string folder, string version, params int[] ids)
    {
        var path = Path.Combine(Root, folder);
        Directory.CreateDirectory(Path.Combine(path, "rom", "script"));
        Directory.CreateDirectory(Path.Combine(path, "rom", "sound", "song"));
        File.WriteAllText(Path.Combine(path, "config.toml"),
            $"name = \"Example\"\nversion = \"{version}\"\nenabled = true\ninclude = [\".\"]\n");
        var db = Path.Combine(path, "rom", "mod_pv_db.txt");
        foreach (var id in ids)
        {
            File.AppendAllText(db, $"pv_{id}.song_name=Test {id}\n" +
                $"pv_{id}.song_file_name=rom/sound/song/pv_{id}.ogg\n" +
                $"pv_{id}.difficulty.hard.0.script_file_name=rom/script/pv_{id}_hard.dsc\n");
            File.WriteAllBytes(Path.Combine(path, "rom", "script", $"pv_{id}_hard.dsc"), new byte[] { 0x21, 0x09, 0x05, 0x14, 0, 0, 0, 0 });
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "calibration.ogg"),
                Path.Combine(path, "rom", "sound", "song", $"pv_{id}.ogg"), true);
        }
        return path;
    }

    public void Dispose() => Directory.Delete(Root, true);
}
