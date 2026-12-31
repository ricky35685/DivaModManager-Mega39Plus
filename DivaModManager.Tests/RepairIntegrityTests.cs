using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairIntegrityTests
{
    private const int Pv = 96500;
    private static readonly SongEditService Editor = new();
    private static string Chart(string root) => Path.Combine(root, "rom", "script", $"pv_{Pv}_hard.dsc");
    private static string Audio(string root) => Path.Combine(root, "rom", "sound", "song", $"pv_{Pv}.ogg");
    private static LibraryPack Scan(PackWorkspace tmp, string root) =>
        SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true).Packs.Single(p => p.Root == root);
    private static RepairTarget Capture(PackWorkspace tmp, string root) => RepairTarget.Capture(tmp.Mods, root, default);

    private static async Task<RepairTarget> FillMissingChart(PackWorkspace tmp)
    {
        var root = tmp.CreatePack(Path.Combine("Mods", "A"), "1.0", Pv);
        Directory.Delete(Path.GetDirectoryName(Chart(root))!, true);
        Directory.CreateDirectory(Path.Combine(root, "rom", "keep-empty"));
        var source = tmp.CreatePack("source", "1.0", Pv);
        var before = Capture(tmp, root);
        using var review = SongEditService.CompareRepairPack(before, Scan(tmp, root), source, null, null, default);
        var chart = Assert.Single(review.Assets);
        Assert.Equal(Chart(source), Path.Combine(source, chart.RelativePath));
        var result = await Editor.ApplyRepairAsync(before, review.Original, new(review, new[] { chart }), default);
        Assert.True(result.Success, result.Message);
        Assert.Equal(File.ReadAllBytes(Chart(source)), File.ReadAllBytes(Chart(root)));
        return before;
    }

    // Stale actions may be omitted from the UI, blocked during review, or
    // rejected when checked again at commit. None may report success.
    private static async Task ExpectBlocked(Func<Task<SongEditResult?>> action)
    {
        SongEditResult? result = null;
        var error = await Record.ExceptionAsync(async () => { result = await action(); });
        Assert.True(error is null or InvalidDataException or IOException, error?.ToString());
        Assert.False(result?.Success == true, "An outdated repair was applied.");
    }

    private static async Task CheckUndoIsBlocked(RepairTarget target)
    {
        var original = File.ReadAllBytes(Chart(target.Root));
        await ExpectBlocked(async () =>
        {
            var history = RepairJournal.Latest(target);
            return history == null ? null : await Editor.UndoRepairAsync(target, history, default);
        });
        Assert.Equal(original, File.ReadAllBytes(Chart(target.Root)));
        Assert.Equal(target, RepairTarget.Capture(target.Mods, target.Root, default));
    }

    [Fact]
    public async Task UndoAfterSeparateUpgradeDoesNotRemoveIdenticalChartFromNewVersion()
    {
        using var tmp = new PackWorkspace();
        var before = await FillMissingChart(tmp);
        var prior = Path.Combine(tmp.Root, "prior");
        Directory.Move(before.Root, prior);
        var updated = tmp.CreatePack(Path.Combine("Mods", "A"), "2.0", Pv, Pv + 1);
        Assert.Equal(File.ReadAllBytes(Chart(prior)), File.ReadAllBytes(Chart(updated)));
        await CheckUndoIsBlocked(Capture(tmp, updated));
    }

    [Fact]
    public async Task SameFolderNameAndChartInSiblingModsLibraryCannotUseOriginalReceipt()
    {
        using var tmp = new PackWorkspace();
        var before = await FillMissingChart(tmp);
        var source = Capture(tmp, before.Root);
        // A copied game profile can have the exact same post-repair stamp.
        var other = Path.Combine(tmp.Root, "ModsAlt", "A");
        string CopyPath(string path) => Path.Combine(other, Path.GetRelativePath(source.Root, path));
        foreach (var dir in Directory.EnumerateDirectories(source.Root, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(CopyPath(dir));
        foreach (var file in Directory.EnumerateFiles(source.Root, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, CopyPath(file));
            File.SetLastWriteTimeUtc(CopyPath(file), File.GetLastWriteTimeUtc(file));
        }
        var copy = RepairTarget.Capture(Path.Combine(tmp.Root, "ModsAlt"), other, default);
        Assert.Equal(source.Stamp, copy.Stamp);
        await CheckUndoIsBlocked(copy);
        Assert.NotNull(RepairJournal.Latest(source));
        Assert.Equal(source, Capture(tmp, source.Root));
    }

    [Fact]
    public async Task SameNameAndVersionCannotMaskDatabaseReplacementBeforeOpeningRepair()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack(Path.Combine("Mods", "A"), "1.0", Pv);
        var stale = Scan(tmp, root);
        Directory.Move(root, Path.Combine(tmp.Root, "prior"));
        tmp.CreatePack(Path.Combine("Mods", "A"), "1.0", Pv + 1);
        var target = Capture(tmp, root);
        var source = tmp.CreatePack("source", "1.0", Pv);

        await ExpectBlocked(async () =>
        {
            using var review = SongEditService.CompareRepairPack(target, stale, source, null, null, default);
            return !review.CanReplace ? null :
                await Editor.ApplyRepairAsync(target, stale, new(review, Whole: true), default);
        });
        Assert.Equal(target, Capture(tmp, root));
        Assert.Equal(Pv + 1, Assert.Single(Scan(tmp, root).Songs).Entry.PvId);
        Assert.Null(RepairJournal.Latest(target));
    }

    [Fact]
    public async Task WholeInstallRejectsChangedStagingAudioDespiteIdenticalSizeAndTimestamp()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack(Path.Combine("Mods", "A"), "1.0", Pv);
        var target = Capture(tmp, root);
        var original = File.ReadAllBytes(Audio(root));
        var source = tmp.CreatePack("source", "2.0", Pv);
        using var review = SongEditService.CompareRepairPack(target, Scan(tmp, root), source, null, null, default);
        Assert.True(review.CanReplace, review.Blocked);
        var staged = Audio(review.Incoming.Root);
        var modified = File.GetLastWriteTimeUtc(staged);
        File.WriteAllBytes(staged, new byte[File.ReadAllBytes(staged).Length]);
        File.SetLastWriteTimeUtc(staged, modified);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(staged));

        await ExpectBlocked(async () => await Editor.ApplyRepairAsync(target, review.Original, new(review, Whole: true), default));
        Assert.Equal(original, File.ReadAllBytes(Audio(root)));
        Assert.Equal(target, Capture(tmp, root));
        Assert.Null(RepairJournal.Latest(target));
    }

    [Fact]
    public async Task UndoRemovesOnlyNewEmptyDirectoriesAndRestoresOriginalFingerprint()
    {
        using var tmp = new PackWorkspace();
        var before = await FillMissingChart(tmp);
        var target = Capture(tmp, before.Root);
        var history = RepairJournal.Latest(target);
        Assert.NotNull(history);
        var result = await Editor.UndoRepairAsync(target, history, default);
        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Chart(target.Root))));
        Assert.True(Directory.Exists(Path.Combine(target.Root, "rom", "keep-empty")));
        Assert.Equal(before, Capture(tmp, before.Root));
    }
}
