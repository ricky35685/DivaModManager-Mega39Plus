using System.IO.Compression;
using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PackRepairTests
{
    private const int Pv = 96500;
    private static readonly SongEditService Editor = new();
    private static string Audio(string root) => Path.Combine(root, "rom", "sound", "song", $"pv_{Pv}.ogg");
    private static string Chart(string root) => Path.Combine(root, "rom", "script", $"pv_{Pv}_hard.dsc");
    private static string Config(string root) => Path.Combine(root, "config.toml");
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Metadata(string root) => Path.Combine(root, "mod.json");
    private static LibraryPack Load(PackWorkspace tmp, string root) =>
        SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true).Packs.Single(p => p.Root == Path.GetFullPath(root));
    private static RepairTarget Target(PackWorkspace tmp, string root) => RepairTarget.Capture(tmp.Mods, root, default);
    private static RepairComparison Compare(PackWorkspace tmp, string root, string source, RepairSource? remote = null) =>
        SongEditService.CompareRepairPack(Target(tmp, root), Load(tmp, root), source, remote, null, default);
    private static RepairSource Remote(string version = "2.0", bool linked = true) => new(
        new SongPackRelease { Id = 68000, Title = "Example", Version = version, Updated = 1790900000, Author = "Test" },
        new PackSource("Pack", "https://drive.google.com/file/d/Example/view"), "", linked);
    private static string Zip(PackWorkspace tmp, string source)
    {
        var path = Path.Combine(tmp.Root, "original.zip");
        ZipFile.CreateFromDirectory(source, path, CompressionLevel.Fastest, true);
        return path;
    }

    [Fact]
    public async Task RepairOnlySelectedItemsDoesNotReplaceEditsOrCreateDuplicateAndCanUndo()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Personal folder", "1.0", Pv, Pv + 1);
        File.AppendAllText(Config(root), "# local settings\n");
        File.AppendAllText(Db(root), $"pv_{Pv}.song_name_en=Custom\n");
        var meta = "{\"cat\":\"Custom Song\",\"homepage\":\"https://gamebanana.com/mods/68000\"}";
        File.WriteAllText(Metadata(root), meta);
        var broken = new byte[80000];
        File.WriteAllBytes(Audio(root), broken);
        File.Delete(Chart(root));
        var config = File.ReadAllText(Config(root));
        var database = File.ReadAllText(Db(root));
        var source = tmp.CreatePack("incoming", "1.0", Pv, Pv + 1);
        var zip = Zip(tmp, source);

        using (var review = Compare(tmp, root, zip, Remote("1.0")))
        {
            Assert.True(review.CanReplace, review.Blocked);
            Assert.Equal(2, review.Assets.Count);
            var asset = review.Assets.Single(f => f.RelativePath.EndsWith(".ogg"));
            var result = await Editor.ApplyRepairAsync(review.Target, review.Original,
                new(review, new[] { asset }), default);
            Assert.True(result.Success);
            Assert.Single(Directory.GetDirectories(tmp.Mods));
            Assert.Equal(File.ReadAllBytes(Audio(source)), File.ReadAllBytes(Audio(root)));
            Assert.Equal(broken, File.ReadAllBytes(Audio(result.BackupPath)));
            Assert.False(File.Exists(Chart(root)));
            Assert.Equal(config, File.ReadAllText(Config(root)));
            Assert.Equal(meta, File.ReadAllText(Metadata(root)));
            Assert.Equal(database, File.ReadAllText(Db(root)));
            Assert.False(Load(tmp, root).Songs.First(s => s.Entry.PvId == Pv).AudioFailure);
        }
        Assert.Empty(Directory.GetDirectories(tmp.Root, ".dmm-pack-repair-*"));
        var target = Target(tmp, root);
        var journal = RepairJournal.Latest(target);
        Assert.NotNull(journal);
        var undo = await Editor.UndoRepairAsync(target, journal, default);
        Assert.True(undo.Success);
        Assert.Equal(broken, File.ReadAllBytes(Audio(root)));
        Assert.Equal(File.ReadAllBytes(Audio(source)), File.ReadAllBytes(Audio(Path.Combine(journal.DirectoryPath, "after"))));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
    }

    [Fact]
    public async Task MissingFilesAreRestoredAndUndoKeepsPostRepairCopy()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/A", "1", Pv);
        Directory.Delete(Path.GetDirectoryName(Audio(root))!, true);
        File.Delete(Chart(root));
        var source = tmp.CreatePack("source", "v1", Pv);
        using var review = Compare(tmp, root, source);
        Assert.Equal(2, review.Assets.Count);
        var result = await Editor.ApplyRepairAsync(review.Target, review.Original, new(review, review.Assets.ToArray()), default);
        Assert.True(result.Success);
        Assert.True(File.Exists(Audio(root)));
        Assert.True(File.Exists(Chart(root)));
        var target = Target(tmp, root);
        var history = RepairJournal.Latest(target)!;
        Assert.True((await Editor.UndoRepairAsync(target, history, default)).Success);
        Assert.False(File.Exists(Chart(root)));
        Assert.False(File.Exists(Audio(root)));
        Assert.True(File.Exists(Chart(Path.Combine(history.DirectoryPath, "after"))));
    }

    [Fact]
    public async Task DifferentVersionMustReinstallAndKeepsFolderActivationOrderHistoryAndCompleteBackup()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Local", "1.0", Pv, Pv + 1);
        File.WriteAllText(Config(root), File.ReadAllText(Config(root)).Replace("true", "false"));
        File.WriteAllText(Path.Combine(tmp.Root, "config.toml"), "priority=['Peer','Local']\n");
        var source = tmp.CreatePack("source", "2.0", Pv, Pv + 2);
        File.WriteAllText(Path.Combine(root, "mine.txt"), "personal");
        File.Delete(Audio(root));
        using var review = Compare(tmp, root, source, Remote());
        Assert.Empty(review.Assets);
        Assert.True(review.CanReplace, review.Blocked);
        Assert.Equal(new[] { Pv + 1 }, review.Removed);
        Assert.Equal(new[] { Pv + 2 }, review.Added);
        Assert.Equal(1, review.Common);
        var tracks = review.Tracks();
        Assert.Equal(new[] { Pv + 1, Pv + 2, Pv }, tracks.Select(t => t.Id));
        Assert.Null(tracks[0].After);
        Assert.Equal(Path.GetFullPath(root), tracks[0].Entry.ModRoot);
        Assert.Null(tracks[1].Before);
        Assert.Equal(review.Incoming.Root, tracks[1].Entry.ModRoot);
        Assert.Equal(review.Incoming.Root, tracks[2].Entry.ModRoot);
        var result = await Editor.ApplyRepairAsync(review.Target, review.Original, new(review, Whole: true), default);
        var store = new SongPackStore(tmp.Mods, tmp.Root);
        var session = new SongPackSession(tmp.Mods, store);
        RepairTracking.Record(session, review, result);
        Assert.True(result.Success);
        Assert.Equal("2.0", LocalSongPack.Read(root).Version);
        Assert.Equal(68000, LocalSongPack.Read(root).PageId);
        Assert.False(new ModConfiguration(Config(root)).Enabled);
        Assert.Equal("priority=['Peer','Local']\n", File.ReadAllText(Config(tmp.Root)));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(result.BackupPath, "mine.txt")));
        Assert.False(File.Exists(Path.Combine(root, "mine.txt")));
        Assert.Equal("2.0", Assert.Single(store.ReadPreferences().Get(68000).History).Revision.Label);
        var target = Target(tmp, root);
        var journal = RepairJournal.Latest(target)!;
        var undo = await Editor.UndoRepairAsync(target, journal, default);
        Assert.True(undo.Success);
        RepairTracking.Undo(session, journal);
        Assert.Empty(store.ReadPreferences().Get(68000).History);
        Assert.Equal("1.0", LocalSongPack.Read(root).Version);
        Assert.False(File.Exists(Audio(root)));
        Assert.True(File.Exists(Path.Combine(root,"mine.txt")));
        Assert.Single(Directory.GetDirectories(tmp.Mods));
    }

    [Fact]
    public async Task MatchingManifestOnlyPackCanBeRecoveredAndRestored()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Empty", "1");
        File.WriteAllText(Metadata(root), "{\"cat\":\"Custom Song\",\"homepage\":\"https://gamebanana.com/mods/68000\"}");
        Directory.Delete(Path.Combine(root, "rom"), true);
        var source = tmp.CreatePack("source", "1", Pv);
        using var review = Compare(tmp, root, source, Remote());
        Assert.True(review.CanReplace, review.Blocked);
        Assert.Empty(review.Assets);
        Assert.Null(RepairTracking.ConfirmedRevision(review).Stamp);
        await Editor.ApplyRepairAsync(review.Target, review.Original, new(review, Whole: true), default);
        Assert.True(File.Exists(Audio(root)));
        var target = Target(tmp, root);
        await Editor.UndoRepairAsync(target, RepairJournal.Latest(target)!, default);
        Assert.True(LocalSongPack.Read(root).ManifestOnly);
    }

    [Theory]
    [InlineData("audio")]
    [InlineData("chart")]
    [InlineData("other")]
    [InlineData("conflict")]
    [InlineData("changed")]
    [InlineData("forged selection")]
    [InlineData("cancel")]
    [InlineData("wrong post")]
    [InlineData("post changed")]
    [InlineData("no match")]
    [InlineData("mixed")]
    public async Task UnsafeOrStaleProposalsCannotChangeThePack(string problem)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/A", "1", Pv);
        File.Delete(Chart(root));
        var source = tmp.CreatePack("source", "1", problem == "no match" ? Pv + 3 : Pv, Pv + 1);
        if (problem == "audio") File.WriteAllBytes(Audio(source), new byte[20]);
        if (problem == "chart") File.Delete(Chart(source));
        if (problem == "other") File.WriteAllText(Config(source), "name='Other'\nversion='1'\ninclude=['.']");
        if (problem == "conflict") tmp.CreatePack("Mods/Peer", "1", Pv + 1);
        if (problem == "wrong post") File.WriteAllText(Metadata(source), "{\"homepage\":\"https://gamebanana.com/mods/99\"}");
        var cfg = File.ReadAllBytes(Config(root));
        var error = await Record.ExceptionAsync(async () =>
        {
            using var review = Compare(tmp, root, source, Remote());
            if (problem == "changed") File.AppendAllText(Db(root), "# changed\n");
            if (problem == "post changed") File.WriteAllBytes(Audio(review.Incoming.Root), new byte[10]);
            var choice = new RepairSelection(review, Whole: true);
            if (problem == "forged selection")
                choice = new(review, new[] { review.Assets.First() with { RelativePath = @"..\other.dll" } });
            if (problem == "mixed") choice = new(review, review.Assets.ToArray(), Whole: true);
            await Editor.ApplyRepairAsync(review.Target, review.Original, choice, new CancellationToken(problem == "cancel"));
        });
        Assert.True(error is IOException or InvalidDataException or OperationCanceledException, error?.ToString() ?? "Did not block");
        Assert.Equal(cfg, File.ReadAllBytes(Config(root)));
        Assert.False(File.Exists(Chart(root)));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
        Assert.Empty(Directory.GetDirectories(tmp.Root, ".dmm-pack-repair-*"));
    }

    [Fact]
    public async Task BrokenSourceDoesNotPreventRepairOfAnUnrelatedVerifiedFile()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/A", "1", Pv);
        File.Delete(Chart(root));
        var source = tmp.CreatePack("source", "1", Pv);
        File.WriteAllBytes(Audio(source), new byte[32]);
        using var review = Compare(tmp, root, source);
        Assert.False(review.CanReplace);
        var chart = Assert.Single(review.Assets.Where(a => a.RelativePath.EndsWith(".dsc")));
        await Editor.ApplyRepairAsync(review.Target, review.Original, new(review, new[]{chart}), default);
        Assert.True(File.Exists(Chart(root)));
        Assert.True(File.Exists(Audio(root)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoNeverOverwritesALaterChangeOrModifiedBackup(bool whole)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/A", "1", Pv);
        File.WriteAllText(Chart(root), "broken");
        var source = tmp.CreatePack("source", "1", Pv);
        using var review = Compare(tmp, root, source);
        var selection = whole ? new RepairSelection(review, Whole: true) :
            new RepairSelection(review, review.Assets.ToArray());
        await Editor.ApplyRepairAsync(review.Target, review.Original, selection, default);
        File.WriteAllText(Chart(root), "manually edited");
        var target = Target(tmp, root);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Editor.UndoRepairAsync(target, RepairJournal.Latest(target)!, default));
        Assert.Equal("manually edited", File.ReadAllText(Chart(root)));
        Assert.NotNull(RepairJournal.Latest(target));
    }

    [Fact]
    public void TwoFileFailureRollsBackFirstMoveAndRetainsSecondOriginal()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/A", "1", Pv);
        var a = Db(root);
        var b = Config(root);
        var data = File.ReadAllBytes(a);
        var settings = File.ReadAllBytes(b);
        var target = Target(tmp, root);
        using var held = File.Open(b, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<IOException>(() => RepairJournal.ReplaceFiles(target, "测试", new[]
        {
            new ModConfiguration.Change(a, data, Encoding.UTF8.GetBytes("modified")),
            new ModConfiguration.Change(b, settings, Encoding.UTF8.GetBytes("changed"))
        }, Array.Empty<RepairAsset>(), null!, default));
        Assert.Equal(data,File.ReadAllBytes(a));
        Assert.Equal(settings, File.ReadAllBytes(b));
        Assert.Null(RepairJournal.Latest(target));
    }
}
