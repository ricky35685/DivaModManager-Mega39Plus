using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairRecoveryTests
{
    private const int Id = 96632;
    private static readonly SongEditService Editor = new();

    private static string Chart(string dir) => Path.Combine(dir, "rom", "script", $"pv_{Id}_hard.dsc");
    private static string Audio(string dir) => Path.Combine(dir, "rom", "sound", "song", $"pv_{Id}.ogg");

    // Recreate the on-disk states after a process termination between
    // successive atomic renames, without running the game or a second app.
    private static InterruptedRepair Stop(PackWorkspace disk, RepairJournal journal, bool undo)
    {
        var marker = undo ? "undo-pending.json" : "pending.json";
        File.Move(Path.Combine(journal.DirectoryPath, "repair.json"), Path.Combine(journal.DirectoryPath, marker));
        return Assert.Single(RepairJournal.Interrupted(disk.Mods, default));
    }

    private static RepairTarget Capture(PackWorkspace disk, string root) => RepairTarget.Capture(disk.Mods, root, default);

    [Fact]
    public async Task TransientLockDuringExtractionCanBeReleasedBeforeRetry()
    {
        using var disk = new PackWorkspace();
        var temp = disk.CreatePack("unpacked", "1", Id);
        var final = Path.Combine(disk.Root, "ready");
        using var handle = File.Open(Audio(temp), FileMode.Open, FileAccess.Read, FileShare.None);
        var rename = Task.Run(() => SongEditService.MovePackageDirectory(temp, final));
        await Task.Delay(80);
        handle.Dispose();
        await rename;
        Assert.True(File.Exists(Audio(final)));
        Assert.False(Directory.Exists(temp));
    }

    [Fact]
    public void RenameCannotOverwriteOrIgnoreCancellation()
    {
        using var disk = new PackWorkspace();
        var temp = disk.CreatePack("unpacked", "1", Id);
        var other = disk.CreatePack("other", "2", Id + 2);
        Assert.ThrowsAny<IOException>(() => SongEditService.MovePackageDirectory(temp, other));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            SongEditService.MovePackageDirectory(temp, Path.Combine(disk.Root, "ready"), new CancellationToken(true)));
        Assert.True(File.Exists(Audio(temp)));
        Assert.False(File.Exists(Audio(other)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WholeSwapCanRecoverWhenPackIsMissingOrRenamed(bool undo, bool secondMove)
    {
        using var disk = new PackWorkspace();
        var root = disk.CreatePack("Mods/Pack", "1", Id);
        var old = Capture(disk, root);
        var replacement = disk.CreatePack("replacement", "2", Id, Id + 1);
        var receipt = RepairJournal.ReplacePack(old, replacement, default);
        var updated = Capture(disk, root);
        var action = Stop(disk, receipt, undo);
        if (undo)
        {
            Directory.Move(root, Path.Combine(receipt.DirectoryPath, "after"));
            if (secondMove)
                Directory.Move(receipt.Backup, root);
        }
        else if (!secondMove)
            Directory.Move(root, replacement);

        Assert.Equal(secondMove, Directory.Exists(root));
        Assert.Empty(RepairJournal.Interrupted(Path.Combine(disk.Root, "OtherMods"), default));
        var result = await Editor.RecoverRepairAsync(action, default);
        Assert.True(result.Success);
        Assert.Equal(undo ? updated : old, Capture(disk, root));
        Assert.Empty(RepairJournal.Interrupted(disk.Mods, default));
        Assert.Equal(undo, RepairJournal.Latest(Capture(disk, root)) != null);
        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.RecoverRepairAsync(action, default));
        if (undo)
        {
            var target = Capture(disk, root);
            var restore = await Editor.UndoRepairAsync(target, RepairJournal.Latest(target)!, default);
            Assert.True(restore.Success);
            Assert.Equal(old, Capture(disk, root));
        }
    }

    [Fact]
    public async Task RecoveryRefusesAReusedFolderAndRetainsOriginal()
    {
        using var disk = new PackWorkspace();
        var root = disk.CreatePack("Mods/Pack", "1", Id);
        var old = Capture(disk, root);
        var next = disk.CreatePack("new", "2", Id);
        var journal = RepairJournal.ReplacePack(old, next, default);
        var action = Stop(disk, journal, false);
        Directory.Move(root, next);
        disk.CreatePack("Mods/Pack", "another", Id + 6);
        var other = Capture(disk, root);
        Assert.Throws<InvalidDataException>(() => RepairJournal.Latest(other));
        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.RecoverRepairAsync(action, default));
        Assert.Equal(other, Capture(disk, root));
        Assert.Equal(old.Stamp, RepairTarget.Fingerprint(journal.Backup, default));
        Assert.Single(RepairJournal.Interrupted(disk.Mods, default));
    }

    private static async Task<(RepairTarget Old, RepairTarget New, RepairJournal Journal)> Fill(PackWorkspace disk)
    {
        var root = disk.CreatePack("Mods/Pack", "1", Id);
        Directory.Delete(Path.GetDirectoryName(Chart(root))!, true);
        File.WriteAllBytes(Audio(root), new byte[2048]);
        var old = Capture(disk, root);
        var source = disk.CreatePack("source", "1", Id);
        var pack = SongCatalogService.ScanLibrary(disk.Mods).Packs.Single();
        using var compare = SongEditService.CompareRepairPack(old, pack, source, null, null, default);
        Assert.Equal(2, compare.Assets.Count);
        var result = await Editor.ApplyRepairAsync(old, pack, new(compare, compare.Assets.ToArray()), default);
        Assert.True(result.Success);
        var changed = Capture(disk, root);
        return (old, changed, RepairJournal.Latest(changed)!);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RollbackHandlesMissingAndReplacedFilesAtDifferentStages(bool undo, bool moved)
    {
        using var disk = new PackWorkspace();
        var (old, changed, journal) = await Fill(disk);
        var action = Stop(disk, journal, undo);
        if (undo)
        {
            var other = Audio(Path.Combine(journal.DirectoryPath, "after"));
            Directory.CreateDirectory(Path.GetDirectoryName(other)!);
            File.Move(Audio(old.Root), other);
            if (moved)
                File.Move(Audio(journal.Backup), Audio(old.Root));
        }
        else if (!moved)
            File.Move(Audio(old.Root), Path.Combine(disk.Root, "source-not-yet-moved.ogg"));
        Assert.True((await Editor.RecoverRepairAsync(action, default)).Success);
        Assert.Equal(undo ? changed : old, Capture(disk, old.Root));
        Assert.Empty(RepairJournal.Interrupted(disk.Mods, default));
        if (undo)
        {
            var result = await Editor.UndoRepairAsync(changed, RepairJournal.Latest(changed)!, default);
            Assert.True(result.Success);
            Assert.Equal(old, Capture(disk, old.Root));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleFileOrUnrelatedUpdateRefusesBeforeAnyRename(bool touchedSong)
    {
        using var disk = new PackWorkspace();
        var (old, _, journal) = await Fill(disk);
        var action = Stop(disk, journal, false);
        File.AppendAllText(touchedSong ? Audio(old.Root) : Path.Combine(old.Root, "config.toml"), "# changed");
        var changed = Capture(disk, old.Root);
        await Assert.ThrowsAsync<InvalidDataException>(() => Editor.RecoverRepairAsync(action, default));
        Assert.Equal(changed, Capture(disk, old.Root));
        Assert.True(File.Exists(Chart(old.Root)));
        Assert.True(File.Exists(Audio(journal.Backup)));
        Assert.Single(RepairJournal.Interrupted(disk.Mods, default));
    }
}
