using DivaModManager.SongPacks;
using System.IO.Compression;
using System.Text.Json;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongPackInstallerTests
{
    private static readonly SongPackRelease Page = new()
    {
        Id = 1234, Title = "Example", Author = "Person", Version = "2", Published = 1000, Updated = 2000
    };
    private static readonly SongEditService Service = new();

    [Fact]
    public async Task NewArchiveAndFullUpdateShareOneFolderKeepDisabledStateAndBackUpEverything()
    {
        using var temp = new PackWorkspace();
        var old = temp.CreatePack("original", "1", 9950, 9951);
        var firstZip = Path.Combine(temp.Root, "old.zip");
        ZipFile.CreateFromDirectory(old, firstZip, CompressionLevel.Fastest, true);
        var firstRelease = Page with { Version = "1", Updated = 1000 };
        var first = await Service.ImportTrackedPackAsync(firstZip, temp.Mods, new(firstRelease, null, preview =>
        {
            Assert.Equal(2, preview.Added);
            Assert.Equal("1", preview.ConfigVersion);
            Assert.Null(preview.BackupPath);
            return PackRevision.From(firstRelease);
        }));
        Assert.True(first.Success, first.Message);
        var target = first.InstalledModPath!;
        File.WriteAllText(Path.Combine(target, "user.txt"), "custom edits");
        var config = Path.Combine(target, "config.toml");
        File.WriteAllText(config, File.ReadAllText(config).Replace("true", "false"));
        var local = LocalSongPack.Read(target);
        Assert.Equal(Page.Id, local.PageId);
        Assert.Equal(1000, local.LegacyDate);

        var updated = temp.CreatePack("different-folder", "2", 9950, 9952, 9953);
        var result = await Service.ImportTrackedPackAsync(updated, temp.Mods, new(Page, local, preview =>
        {
            Assert.Equal(3, preview.Total);
            Assert.Equal(2, preview.Added);
            Assert.Equal(1, preview.Removed);
            Assert.Equal("Example", preview.Folder);
            return PackRevision.From(Page);
        }));

        Assert.True(result.Success, result.Message);
        Assert.Equal(target, result.InstalledModPath);
        Assert.Equal(target, Assert.Single(Directory.GetDirectories(temp.Mods)));
        Assert.False(File.Exists(Path.Combine(target, "user.txt")));
        Assert.DoesNotContain("9951", File.ReadAllText(Path.Combine(target, "rom", "mod_pv_db.txt")));
        Assert.Equal("custom edits", File.ReadAllText(Path.Combine(result.BackupPath!, "user.txt")));
        Assert.False(result.BackupPath!.StartsWith(temp.Mods, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("enabled = false", File.ReadAllText(config));
        Assert.Equal("2", LocalSongPack.Read(target).Version);
        Assert.Equal(2000, LocalSongPack.Read(target).LegacyDate);
        Assert.Equal("1", LocalSongPack.Read(result.BackupPath).Version);
        Assert.True(File.Exists(firstZip));
        Assert.False(File.Exists(Path.Combine(updated, "mod.json")));
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-song-import-*"));
    }

    [Fact]
    public async Task OnlyAVerifiedManifestOnlyDirectoryCanBeRecoveredWithoutPvOverlapAndRequiresReview()
    {
        using var temp = new PackWorkspace();
        var dest = Directory.CreateDirectory(Path.Combine(temp.Mods, "Missing")).FullName;
        File.WriteAllText(Path.Combine(dest, "config.toml"), "enabled=false\ninclude=['.']\nversion='1'");
        File.WriteAllText(Path.Combine(dest, "mod.json"), "{\"homepage\":\"https://gamebanana.com/mods/1234\",\"cat\":\"Custom Song\"}");
        var local = LocalSongPack.Read(dest);
        Assert.True(local.ManifestOnly);
        var pack = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Packs);
        Assert.False(pack.Active);
        Assert.Contains(pack.Notices, n => n.Title.Contains("仅剩"));
        var row = new SongPackRow(Page.Id, Page, new(), new[] { local }, 0, false);
        Assert.Equal("仅剩记录", row.Status);
        Assert.True(row.NeedsReview);
        var source = temp.CreatePack("new", "2", 9959);
        var unexpected = await Service.ImportTrackedPackAsync(source, temp.Mods,
            new(Page with { Id = 2345 }, local, _ => throw new Exception("wrong page")));
        Assert.False(unexpected.Success);

        File.WriteAllText(Path.Combine(dest, "custom.txt"), "keep");
        var changed = LocalSongPack.Read(dest);
        Assert.False(changed.ManifestOnly);
        var unrelated = await Service.ImportTrackedPackAsync(source, temp.Mods,
            new(Page, changed, _ => throw new Exception("unexpected replacement")));
        Assert.False(unrelated.Success);
        Assert.Contains("没有共同", unrelated.Message);
        File.Delete(Path.Combine(dest, "custom.txt"));
        var result = await Service.ImportTrackedPackAsync(source, temp.Mods, new(Page, local, p =>
        {
            Assert.NotNull(p.ReviewReason(row));
            Assert.Contains("重新安装", p.ReviewNotes);
            return PackRevision.From(Page);
        }));
        Assert.True(result.Success, result.Message);
        Assert.False(LocalSongPack.Read(dest).ManifestOnly);
        Assert.True(LocalSongPack.Read(result.BackupPath).ManifestOnly);
        Assert.False(new ModConfiguration(Path.Combine(dest, "config.toml")).Enabled);
    }

    [Fact]
    public async Task OverlappingAnExistingTemplateFragmentDoesNotCountAsAnUpdate()
    {
        using var temp = new PackWorkspace();
        var dest = InstallOld(temp);
        File.AppendAllText(Path.Combine(dest, "rom", "mod_pv_db.txt"), "pv_9850.sudden_timing=1\n");
        var source = temp.CreatePack("new", "2", 9850);
        var result = await Service.ImportTrackedPackAsync(source, temp.Mods,
            new(Page, LocalSongPack.Read(dest), _ => throw new Exception("unexpected review")));
        Assert.False(result.Success);
        Assert.Contains("没有共同", result.Message);
        Assert.Equal("1", LocalSongPack.Read(dest).Version);
    }

    [Fact]
    public async Task FragmentsAreNotCountedAndPreservedCollisionsRequireReview()
    {
        using var temp = new PackWorkspace();
        var dest = InstallOld(temp);
        var sibling = temp.CreatePack("Mods/other", "1", 9950);
        var source = temp.CreatePack("new", "2", 9950);
        File.AppendAllText(Path.Combine(source, "rom", "mod_pv_db.txt"), "pv_9992.sudden_timing=1\n");
        var result = await Service.ImportTrackedPackAsync(source, temp.Mods, new(Page, LocalSongPack.Read(dest), p =>
        {
            Assert.Equal(1, p.Total);
            Assert.Equal(0, p.Added);
            Assert.Contains("9950", p.ReviewNotes);
            return PackRevision.From(Page);
        }));
        Assert.True(result.Success, result.Message);
        Assert.Equal("1", LocalSongPack.Read(sibling).Version);
        Assert.Equal("2", LocalSongPack.Read(dest).Version);
    }

    [Fact]
    public void IfStagingDisappearsDuringCommitThePreviousFolderIsRestored()
    {
        using var temp = new PackWorkspace();
        var dest = InstallOld(temp);
        var backup = Path.Combine(temp.Root, "Backup", "Old");
        var result = SongEditService.CommitPack(Path.Combine(temp.Root, "Missing"), dest, backup, default);
        Assert.False(result.Success);
        Assert.Contains("已恢复", result.Message);
        Assert.Equal("1", LocalSongPack.Read(dest).Version);
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public async Task CancellationAtPreviewLeavesOriginalFolderAndNoStagingFiles()
    {
        using var temp = new PackWorkspace();
        var dest = InstallOld(temp);
        var next = temp.CreatePack("update", "2", 9950, 9951);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service.ImportTrackedPackAsync(next, temp.Mods, new(Page, LocalSongPack.Read(dest), _ => null)));
        Assert.Equal("1", LocalSongPack.Read(dest).Version);
        Assert.False(File.Exists(Path.Combine(dest, "mod.json")));
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-song-import-*"));
    }

    [Theory]
    [InlineData("pack/rom/test:stream", false)]
    [InlineData("pack/rom/link", true)]
    public async Task RejectsArchiveAlternateStreamsAndLinks(string name, bool link)
    {
        using var temp = new PackWorkspace();
        var source = Path.Combine(temp.Root, "unsafe.zip");
        using (var archive = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry(name);
            if (link)
                entry.ExternalAttributes = unchecked((int)0xA1FF0000);
        }
        var result = await Service.ImportTrackedPackAsync(source, temp.Mods, new(Page, null, _ => null));
        Assert.False(result.Success);
        Assert.Contains(link ? "符号链接" : "路径", result.Message);
        Assert.Empty(Directory.GetDirectories(temp.Mods));
    }

    [Theory]
    [InlineData("no overlap", "没有共同")]
    [InlineData("conflict", "9951")]
    [InlineData("wrong page", "发布页")]
    [InlineData("missing file", "音频")]
    [InlineData("changed target", "已变化")]
    [InlineData("invalid folder", "目录名")]
    public async Task IncorrectInputsNeverReplaceTheSelectedFolder(string scenario, string reason)
    {
        using var temp = new PackWorkspace();
        var dest = InstallOld(temp);
        var local = LocalSongPack.Read(dest);
        var next = scenario == "no overlap" ? temp.CreatePack("update", "2", 9910) :
            temp.CreatePack("update", "2", 9950, 9951);
        switch (scenario)
        {
            case "conflict":
                SongEditService.MovePackageDirectory(temp.CreatePack("conflict", "1", 9951), Path.Combine(temp.Mods, "second"));
                break;
            case "wrong page":
                File.WriteAllText(Path.Combine(next, "mod.json"),
                    JsonSerializer.Serialize(new { homepage = "https://gamebanana.com/mods/99" }));
                break;
            case "missing file":
                File.Delete(Path.Combine(next, "rom", "sound", "song", "pv_9950.ogg"));
                break;
            case "changed target":
                local = local with { Version = "something else" };
                break;
            case "invalid folder":
                local = local with { Folder = "..\\update" };
                break;
        }
        var result = await Service.ImportTrackedPackAsync(next, temp.Mods,
            new(Page, local, _ => throw new Exception("unexpected confirmation")));
        Assert.False(result.Success);
        Assert.Contains(reason, result.Message);
        Assert.Equal("1", LocalSongPack.Read(dest).Version);
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-song-import-*"));
    }

    private static string InstallOld(PackWorkspace temp)
    {
        var old = temp.CreatePack("original", "1", 9950);
        var dest = Path.Combine(temp.Mods, "My folder");
        SongEditService.MovePackageDirectory(old, dest);
        return dest;
    }
}
