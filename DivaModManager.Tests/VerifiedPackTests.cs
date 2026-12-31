using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class VerifiedPackTests
{
    private static string CreatePack(PackWorkspace tmp, string folder, int id)
    {
        var root = Path.GetFullPath(tmp.CreatePack("Mods/" + folder, "1", id));
        File.AppendAllText(Path.Combine(root, "rom", "mod_pv_db.txt"), $"pv_{id}.sabi.start_time=1.25\n");
        return root;
    }

    private static bool HasCueWarning(LibrarySong song) =>
        song.Findings.Any(f => f.Title == "选歌试听起点超出音频");

    [Fact]
    public void RepairRecheckDecodesOnlyExactPackAndKeepsOtherPacksInReport()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Test", 9050);
        var sibling = CreatePack(tmp, "Test2", 9051);
        var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: root.ToUpperInvariant() + "/");
        Assert.False(scan.VerifiedAudio);
        Assert.Equal(root, scan.VerifiedPack);
        Assert.Equal(2, scan.Songs.Count);
        var target = Assert.Single(scan.Packs, p => p.Root == root);
        var other = Assert.Single(scan.Packs, p => p.Root == sibling);
        Assert.True(HasCueWarning(Assert.Single(target.Songs)));
        Assert.False(HasCueWarning(Assert.Single(other.Songs)));
        Assert.Contains("选歌风险", target.Status);
        Assert.Contains("仅「Test」深度检查", scan.Report());
        Assert.Contains("其余曲包为常规检查", scan.Report());
        Assert.Contains("单包深度检查", scan.Report(target));
        Assert.Contains("常规检查，未解码选歌片段", scan.Report(other));
        Assert.DoesNotContain("深度检查", scan.Report(other));

        var fixes = RepairCues.Options(target, default);
        Assert.Single(RepairCues.Prepare(target, fixes, default)).Apply();
        var after = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: root);
        Assert.Equal(root, after.VerifiedPack);
        Assert.DoesNotContain(after.Songs, HasCueWarning);
        var full = SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true, verifiedPack: root);
        Assert.True(full.VerifiedAudio);
        Assert.Null(full.VerifiedPack);
        Assert.Equal(9051, Assert.Single(full.Songs, HasCueWarning).Entry.PvId);
        Assert.DoesNotContain("常规检查", full.Report());
    }

    [Fact]
    public void NestedPriorityPacksWithIdenticalNamesStayDistinct()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Group/Test", 9050);
        CreatePack(tmp, "Test", 9051);
        File.WriteAllText(Path.Combine(tmp.Root, "config.toml"), "priority = ['Test', 'Group/Test']\n");
        var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: root);
        Assert.Equal(root, scan.VerifiedPack);
        Assert.Equal(9050, Assert.Single(scan.Songs, HasCueWarning).Entry.PvId);
        Assert.Contains($"仅「{Path.Combine("Group", "Test")}」深度检查", scan.Report());
    }

    [Fact]
    public void MissingInvalidAndUnrelatedRootsLeaveRegularScanIntact()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Test", 9050);
        foreach (var invalid in new[] { null, "", "Test", tmp.Mods, root + "X", root + "\0", Path.Combine(root, "rom") })
        {
            var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: invalid);
            Assert.False(scan.VerifiedAudio);
            Assert.Null(scan.VerifiedPack);
            Assert.False(HasCueWarning(Assert.Single(scan.Songs)));
            Assert.Contains("常规检查，未解码选歌片段", scan.Report());
        }
    }

    [Fact]
    public void MissingAudioDoesNotClaimDecodingCoverage()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Test", 9050);
        File.Delete(Path.Combine(root, "rom", "sound", "song", "pv_9050.ogg"));
        var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: root);
        Assert.Null(scan.VerifiedPack);
        Assert.False(scan.VerifiedAudio);
        Assert.Empty(Assert.Single(scan.Songs).Audio);
        Assert.Contains("常规检查，未解码选歌片段", scan.Report());
    }

    [Fact]
    public void TargetedDecodeReportsFailureWithoutCheckingDamagedSibling()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Test", 9050);
        var sibling = CreatePack(tmp, "Test2", 9051);
        foreach (var dir in new[] { root, sibling })
        {
            var file = Assert.Single(Directory.GetFiles(Path.Combine(dir, "rom", "sound", "song")));
            var bytes = File.ReadAllBytes(file);
            bytes[^1] ^= 1;
            File.WriteAllBytes(file, bytes);
        }
        var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifiedPack: root);
        Assert.Equal(root, scan.VerifiedPack);
        var failed = Assert.Single(scan.Songs, s => s.AudioFailure);
        Assert.Equal(root, failed.Pack.Root);
        Assert.Contains("解码失败", failed.Pack.Status);
        var full = SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true);
        Assert.All(full.Songs, song => Assert.True(song.AudioFailure));
    }

    [Fact]
    public void CancellationDuringTargetedDecodeDoesNotReturnPartialResults()
    {
        using var tmp = new PackWorkspace();
        var root = CreatePack(tmp, "Test", 9050);
        CreatePack(tmp, "Test2", 9051);
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnDecode(cts);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            SongCatalogService.ScanLibrary(tmp.Mods, cts.Token, progress: progress, verifiedPack: root));
        Assert.Contains("0 / 1", progress.Start);
    }

    private sealed class CancelOnDecode : IProgress<string>
    {
        private readonly CancellationTokenSource source;
        internal string Start { get; private set; } = "";
        internal CancelOnDecode(CancellationTokenSource source) => this.source = source;
        public void Report(string value)
        {
            if (!value.StartsWith("正在静音检查选歌片段", StringComparison.Ordinal))
                return;
            Start = value;
            source.Cancel();
        }
    }
}
