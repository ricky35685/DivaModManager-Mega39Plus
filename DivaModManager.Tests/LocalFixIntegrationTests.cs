using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class LocalFixIntegrationTests
{
    private static readonly SongEditService Editor = new();
    private static string Config(string root) => Path.Combine(root, "config.toml");
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static LibraryPack Scan(PackWorkspace tmp) =>
        Assert.Single(SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true).Packs);
    private static RepairTarget Target(PackWorkspace tmp, string root) =>
        RepairTarget.Capture(tmp.Mods, root, default);

    private static string Optional(PackWorkspace tmp, string label, params int[] ids)
    {
        var path = tmp.CreatePack(Path.Combine("Mods", "Pack", label), "1", ids);
        File.Delete(Config(path));
        return path;
    }

    [Fact]
    public async Task MountOnlyBaseThenFixOneSongAndUndoInReverseOrder()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1");
        File.AppendAllText(Config(root), "# optional DLC stays off\n");
        var songs = Optional(tmp, "Base Songs", 9410, 9411);
        var dlc = Optional(tmp, "DLC Songs", 9412);
        File.AppendAllText(Db(songs), "pv_9410.sabi.start_time=6\n" +
            "pv_9411.sabi.start_time=0.25\npv_9411.sabi.play_time=8  # shorten this one\r\n");
        var config = File.ReadAllBytes(Config(root));
        var database = File.ReadAllBytes(Db(songs));
        var extra = File.ReadAllBytes(Db(dlc));

        var pack = Scan(tmp);
        Assert.Empty(pack.Songs);
        var choices = RepairMounts.Options(pack, default);
        Assert.Equal(2, choices.Count);
        var selected = choices.Single(m => m.Label == "Base Songs");
        var mount = await Editor.ApplyRepairAsync(Target(tmp, root), pack, new(Mounts: new[] { selected }), default);
        Assert.True(mount.Success);
        Assert.Equal(config, File.ReadAllBytes(Config(mount.BackupPath)));
        Assert.Equal(new[] { ".", "Base Songs" }, new ModConfiguration(Config(root)).ResourceIncludes);
        Assert.Equal(database, File.ReadAllBytes(Db(songs)));
        var mounted = File.ReadAllBytes(Config(root));
        var target = Target(tmp, root);
        var first = RepairJournal.Latest(target)!;
        Assert.Equal("config.toml", Assert.Single(first.Record.Files).RelativePath);

        pack = Scan(tmp);
        Assert.Equal(new[] { 9410, 9411 }, pack.Songs.Select(s => s.Entry.PvId).OrderBy(id => id));
        Assert.Equal("DLC Songs", Assert.Single(RepairMounts.Options(pack, default)).Label);
        var cues = RepairCues.Options(pack, default);
        Assert.Equal(2, cues.Count);
        var cue = cues.Single(c => c.PvId == 9411);
        var fix = await Editor.ApplyRepairAsync(target, pack, new(Cues: new[] { cue }), default);
        Assert.True(fix.Success);
        target = Target(tmp, root);
        var second = RepairJournal.Latest(target)!;
        Assert.Equal(Path.GetRelativePath(root, Db(songs)), Assert.Single(second.Record.Files).RelativePath);
        Assert.Equal(database, File.ReadAllBytes(Db(Path.Combine(fix.BackupPath, "Base Songs"))));
        Assert.Contains("pv_9411.sabi.play_time=0.75  # shorten this one\r\n", File.ReadAllText(Db(songs)));
        Assert.Equal(9410, Assert.Single(RepairCues.Options(Scan(tmp), default)).PvId);
        var repaired = File.ReadAllBytes(Db(songs));

        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.UndoRepairAsync(target, first, default));
        Assert.Equal(mounted, File.ReadAllBytes(Config(root)));
        Assert.Equal(repaired, File.ReadAllBytes(Db(songs)));
        Assert.True((await Editor.UndoRepairAsync(target, second, default)).Success);
        Assert.Equal(mounted, File.ReadAllBytes(Config(root)));
        Assert.Equal(database, File.ReadAllBytes(Db(songs)));
        Assert.Equal(2, RepairCues.Options(Scan(tmp), default).Count);

        target = Target(tmp, root);
        var remaining = RepairJournal.Latest(target)!;
        Assert.Equal(first.DirectoryPath, remaining.DirectoryPath);
        Assert.True((await Editor.UndoRepairAsync(target, remaining, default)).Success);
        Assert.Equal(config, File.ReadAllBytes(Config(root)));
        Assert.Equal(database, File.ReadAllBytes(Db(songs)));
        Assert.Equal(extra, File.ReadAllBytes(Db(dlc)));
        Assert.Empty(Scan(tmp).Songs);
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
    }

    [Fact]
    public async Task MutuallyExclusiveVariantsCannotBeMountedTogetherOrInTwoSteps()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1");
        var a = Optional(tmp, "A", 9420);
        Optional(tmp, "B", 9420);
        var config = File.ReadAllBytes(Config(root));
        var target = Target(tmp, root);
        var pack = Scan(tmp);
        var variants = RepairMounts.Options(pack, default);
        Assert.Equal(2, variants.Count);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Editor.ApplyRepairAsync(target, pack, new(Mounts: variants.ToArray()), default));
        Assert.Contains("9420", error.Message);
        Assert.Equal(config, File.ReadAllBytes(Config(root)));
        Assert.Null(RepairJournal.Latest(target));

        var choice = variants.Single(m => m.Root == a);
        Assert.True((await Editor.ApplyRepairAsync(target, pack, new(Mounts: new[] { choice }), default)).Success);
        target = Target(tmp, root);
        var first = RepairJournal.Latest(target)!;
        pack = Scan(tmp);
        Assert.Equal(a, Assert.Single(pack.Songs).Entry.ContentRoot);
        Assert.Empty(RepairMounts.Options(pack, default, out var warnings));
        Assert.Contains(warnings, message => message.Contains("9420"));
        var other = variants.Single(m => m.Root != a);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Editor.ApplyRepairAsync(target, pack, new(Mounts: new[] { other }), default));
        Assert.Equal(first.DirectoryPath, RepairJournal.Latest(target)!.DirectoryPath);
        Assert.True((await Editor.UndoRepairAsync(target, first, default)).Success);
        Assert.Equal(config, File.ReadAllBytes(Config(root)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeparateMountsAllowSharedReferencesButRejectCompetingAudioFiles(bool duplicate)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1");
        var a = Optional(tmp, "A", 9450);
        var b = Optional(tmp, "B", 9451);
        var audio = Path.Combine(b, "rom", "sound", "song");
        var path = Path.Combine(audio, "pv_9451.ogg");
        if (duplicate)
            File.Move(path, Path.Combine(audio, "PV_9450.ogg"));
        else
            File.Delete(path);
        File.WriteAllText(Db(b), File.ReadAllText(Db(b)).Replace("pv_9451.ogg", "pv_9450.ogg"));
        // Identically named extras outside rom are not competing song assets.
        File.WriteAllText(Path.Combine(a, "demo.ogg"), "A");
        File.WriteAllText(Path.Combine(b, "demo.ogg"), "B");
        var pack = Scan(tmp);
        var both = RepairMounts.Options(pack, default);
        Assert.Equal(2, both.Count);
        var target = Target(tmp, root);
        var first = both.Single(m => m.Label == "A");
        Assert.True((await Editor.ApplyRepairAsync(target, pack, new(Mounts: new[] { first }), default)).Success);

        pack = Scan(tmp);
        target = Target(tmp, root);
        var remaining = RepairMounts.Options(pack, default, out var warnings);
        if (duplicate)
        {
            Assert.Empty(remaining);
            Assert.Contains(warnings, w => w.Contains("PV_9450.ogg"));
            var stale = both.Single(m => m.Label == "B");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Editor.ApplyRepairAsync(target, pack, new(Mounts: new[] { stale }), default));
            Assert.Equal(9450, Assert.Single(Scan(tmp).Songs).Entry.PvId);
        }
        else
        {
            Assert.Equal("B", Assert.Single(remaining).Label);
            Assert.True((await Editor.ApplyRepairAsync(target, pack, new(Mounts: remaining.ToArray()), default)).Success);
            var songs = Scan(tmp).Songs;
            Assert.Equal(2, songs.Count);
            Assert.All(songs, song => Assert.True(song.Entry.AudioExists));
            Assert.Single(songs.Select(song => song.Entry.AudioPath).Distinct());
        }
    }

    [Theory]
    [InlineData("Cached", true)]
    [InlineData("Mounted", false)]
    public async Task OnlyAnIncludedResourceFolderCanBlockANewChart(string folder, bool allowed)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1");
        File.WriteAllText(Config(root), "enabled=true\ninclude=['.', 'Mounted']\n");
        Directory.CreateDirectory(Path.Combine(root, "Mounted"));
        var chart = "pv_9452_hard.dsc";
        var child = Optional(tmp, "Extra", 9452);
        var scripts = Directory.CreateDirectory(Path.Combine(root, folder, "rom", "script"));
        File.Copy(Path.Combine(child, "rom", "script", chart), Path.Combine(scripts.FullName, chart));
        var pack = Scan(tmp);
        var options = RepairMounts.Options(pack, default, out var warnings);
        if (!allowed)
        {
            Assert.Empty(options);
            Assert.Contains(warnings, message => message.Contains(chart));
            return;
        }
        Assert.Equal("Extra", Assert.Single(options).Label);
        var result = await Editor.ApplyRepairAsync(Target(tmp, root), pack, new(Mounts: options.ToArray()), default);
        Assert.True(result.Success);
        Assert.Equal(9452, Assert.Single(Scan(tmp).Songs).Entry.PvId);
    }

    [Theory]
    [InlineData("config")]
    [InlineData("child database")]
    [InlineData("song database")]
    [InlineData("mixed selection")]
    public async Task RejectStaleOrMixedChoicesWithoutOverwritingManualEdits(string problem)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", 9430);
        File.AppendAllText(Db(root), "pv_9430.sabi.start_time=7\n");
        var child = Optional(tmp, "Extra", 9431);
        var pack = Scan(tmp);
        var target = Target(tmp, root);
        var mount = Assert.Single(RepairMounts.Options(pack, default));
        var cue = Assert.Single(RepairCues.Options(pack, default));
        var choice = problem switch
        {
            "song database" => new RepairSelection(Cues: new[] { cue }),
            "mixed selection" => new RepairSelection(Cues: new[] { cue }, Mounts: new[] { mount }),
            _ => new RepairSelection(Mounts: new[] { mount })
        };
        if (problem == "config") File.AppendAllText(Config(root), "# manual edit\n");
        if (problem == "child database") File.AppendAllText(Db(child), "# manual edit\n");
        if (problem == "song database") File.AppendAllText(Db(root), "# manual edit\n");
        var settings = File.ReadAllBytes(Config(root));
        var songs = File.ReadAllBytes(Db(root));
        var optional = File.ReadAllBytes(Db(child));

        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.ApplyRepairAsync(target, pack, choice, default));
        if (problem != "mixed selection")
        {
            // A fresh library scan must not validate an old selection from the previous window.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Editor.ApplyRepairAsync(Target(tmp, root), Scan(tmp), choice, default));
        }
        Assert.Equal(settings, File.ReadAllBytes(Config(root)));
        Assert.Equal(songs, File.ReadAllBytes(Db(root)));
        Assert.Equal(optional, File.ReadAllBytes(Db(child)));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MountUndoPreservesLaterConfigEditsAndRefusesDamagedBackups(bool editBackup)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1");
        Optional(tmp, "Extra", 9435);
        var pack = Scan(tmp);
        var choice = new RepairSelection(Mounts: new[] { Assert.Single(RepairMounts.Options(pack, default)) });
        var result = await Editor.ApplyRepairAsync(Target(tmp, root), pack, choice, default);
        Assert.True(result.Success);
        File.AppendAllText(Config(editBackup ? result.BackupPath : root), "# manual edit\n");
        var current = File.ReadAllBytes(Config(root));
        var backup = File.ReadAllBytes(Config(result.BackupPath));
        var target = Target(tmp, root);
        var journal = RepairJournal.Latest(target)!;
        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.UndoRepairAsync(target, journal, default));
        Assert.Equal(current, File.ReadAllBytes(Config(root)));
        Assert.Equal(backup, File.ReadAllBytes(Config(result.BackupPath)));
        Assert.Equal(journal.DirectoryPath, RepairJournal.Latest(target)!.DirectoryPath);
        Assert.Equal(9435, Assert.Single(Scan(tmp).Songs).Entry.PvId);
    }

    [Fact]
    public async Task TwoDatabaseUndoRollsBackIfSecondFileIsLockedThenSucceedsOnRetry()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", 9440);
        var child = Optional(tmp, "Extra", 9441);
        File.WriteAllText(Config(root), "enabled=true\ninclude=['.', 'Extra']\n");
        File.AppendAllText(Db(root), "pv_9440.sabi.start_time=10\n");
        File.AppendAllText(Db(child), "pv_9441.sabi.play_time=20\n");
        var before = File.ReadAllBytes(Db(root));
        var nestedBefore = File.ReadAllBytes(Db(child));
        var pack = Scan(tmp);
        var cues = RepairCues.Options(pack, default);
        Assert.Equal(2, cues.Count);
        var fix = await Editor.ApplyRepairAsync(Target(tmp, root), pack, new(Cues: cues.ToArray()), default);
        Assert.True(fix.Success);
        Assert.Empty(RepairCues.Options(Scan(tmp), default));
        var after = File.ReadAllBytes(Db(root));
        var nestedAfter = File.ReadAllBytes(Db(child));
        var target = Target(tmp, root);
        var journal = RepairJournal.Latest(target)!;
        Assert.Equal(2, journal.Record.Files.Length);
        var second = Path.Combine(root, journal.Record.Files[1].RelativePath);
        using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => Editor.UndoRepairAsync(target, journal, default));
        Assert.Equal(after, File.ReadAllBytes(Db(root)));
        Assert.Equal(nestedAfter, File.ReadAllBytes(Db(child)));
        Assert.Equal(before, File.ReadAllBytes(Db(fix.BackupPath)));
        Assert.Equal(nestedBefore, File.ReadAllBytes(Db(Path.Combine(fix.BackupPath, "Extra"))));
        Assert.Equal(journal.DirectoryPath, RepairJournal.Latest(target)!.DirectoryPath);

        Assert.True((await Editor.UndoRepairAsync(target, journal, default)).Success);
        Assert.Equal(before, File.ReadAllBytes(Db(root)));
        Assert.Equal(nestedBefore, File.ReadAllBytes(Db(child)));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
    }
}
