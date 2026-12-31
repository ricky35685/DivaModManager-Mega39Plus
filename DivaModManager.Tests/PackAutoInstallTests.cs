using System.Net.Http;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PackAutoInstallTests
{
    private static readonly SongPackRelease Release = new()
    {
        Id = 41,
        Title = "Example",
        Author = "Person",
        Version = "v2",
        Published = 1000,
        Updated = 2000
    };

    private static readonly PackInspection Preview = new("Example", "Person", "2", "Example", 10, 10, 0, null, false);
    private static SongPackRow Row(SongPackRelease page, PackPreference? pref = null, LocalSongPack? local = null) =>
        new(page.Id, page, pref ?? new(), local == null ? Array.Empty<LocalSongPack>() : new[] { local }, 1, false);

    [Fact]
    public void MatchingTitleAndVersionNeedNoPromptButSafetyExceptionsRequireReview()
    {
        var row = Row(Release);
        Assert.Null(Preview.ReviewReason(row));
        Assert.Null((Preview with { Name = "EX-AM-PLE" }).ReviewReason(row));
        Assert.Null((Preview with { Name = "Other name", PageId = 41 }).ReviewReason(row));
        Assert.Null((Preview with { PageId = -65, Name = "Mirror title" }).ReviewReason(Row(Release with { MirrorId = -65 })));
        Assert.NotNull((Preview with { Name = "Other" }).ReviewReason(row));
        Assert.NotNull((Preview with { HasDeclaredName = false }).ReviewReason(row));
        Assert.NotNull((Preview with { ConfigVersion = null }).ReviewReason(row));
        Assert.NotNull((Preview with { ConfigVersion = "1" }).ReviewReason(row));
        Assert.NotNull((Preview with { HasPlugin = true }).ReviewReason(row));
        Assert.NotNull((Preview with { Removed = 1 }).ReviewReason(row));
        Assert.NotNull((Preview with { Name = "Example Patch", PageId = 41 }).ReviewReason(row));
        var previous = Release with { Updated = 1300, Version = "1" };
        Assert.NotNull(Preview.ReviewReason(Row(Release, new PackPreference().Queue(previous, "browser"))));
        Assert.NotNull(Preview.ReviewReason(Row(Release with { Version = null }),
            new PackSource("Full", "https://divamodarchive.com/api/v1/posts/41/download/0", true)));
    }

    [Fact]
    public void ReinstallsAndDowngradesAreNotSilentEvenWhenTheRemotePackageIsACompleteRelease()
    {
        var local = new LocalSongPack("Local", "Example", "Person", "2", 41, 2000);
        var recorded = new PackPreference().Record(new InstalledPack("Local", "2", PackRevision.From(Release),
            "Google Drive", DateTimeOffset.UtcNow, null));
        Assert.NotNull(Preview.ReviewReason(Row(Release, recorded, local)));
        var freshPost = Release with { Updated = 2010 };
        Assert.NotNull(Preview.ReviewReason(Row(freshPost, null, local with { Version = "3" })));
        Assert.Null(Preview.ReviewReason(Row(freshPost, null, local with { Version = "1" })));
    }

    [Fact]
    public async Task StagingAudioChecksSuspendAnOtherwiseAutomaticUpdateAndLeaveOldPackUntouched()
    {
        using var temp = new PackWorkspace();
        var old = temp.CreatePack("Mods/original", "1", 9305);
        var source = temp.CreatePack("new", "2", 9305);
        var audio = Path.Combine(source, "rom", "sound", "song", "pv_9305.ogg");
        var invalid = File.ReadAllBytes(audio);
        invalid[^2] ^= 1;
        File.WriteAllBytes(audio, invalid);
        var local = LocalSongPack.Read(old);
        var row = Row(Release, null, local);
        Assert.Null(Preview.ReviewReason(row));
        PackInspection? preview = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SongEditService().ImportTrackedPackAsync(source, temp.Mods, new(Release, local, p =>
            {
                preview = p;
                return p.ReviewReason(row) == null ? PackRevision.From(Release) : null;
            })));
        Assert.NotNull(preview);
        Assert.Contains("无法解码", preview.ReviewNotes);
        Assert.Contains("pv_9305.ogg", preview.ReviewNotes);
        Assert.Equal("1", LocalSongPack.Read(old).Version);
        Assert.False(Directory.Exists(preview.BackupPath));
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-song-import-*"));
    }

    [Fact]
    public async Task DriveTransferThroughInstallerAndBackupRetainsOnlyOneFolderAndNoTemporaryFiles()
    {
        using var temp = new PackWorkspace();
        var source = new PackSource("Full", "https://drive.google.com/file/d/archive/view");
        var link = PackDownloadLink.From(source, Release);
        var history = new PackPreference();
        LocalSongPack? local = null;
        foreach (var version in new[] { "1", "2" })
        {
            var page = Release with { Version = version, Updated = version == "1" ? 1000 : 2000, Sources = new[] { source } };
            var row = Row(page, history, local);
            var bytes = version == "1" ? PackDownloadTests.MakeZip(temp, version, 9876)
                : PackDownloadTests.MakeZip(temp, version, 9876, 9877);
            using var client = PackDownloadTests.Client(_ => PackDownloadTests.Content(bytes, "Example.zip"));
            using var archive = await client.DownloadAsync(link, temp.Mods, null, null, default);
            PackInspection? inspection = null;
            var result = await new SongEditService().ImportTrackedPackAsync(archive.FilePath, temp.Mods, new(page, local, p =>
            {
                inspection = p;
                return p.ReviewReason(row) == null ? PackRevision.From(page) : null;
            }));
            Assert.True(result.Success, result.Message);
            Assert.NotNull(inspection);
            var path = Assert.Single(Directory.GetDirectories(temp.Mods));
            local = LocalSongPack.Read(path);
            Assert.Equal(version, local.Version);
            Assert.Equal(41, local.PageId);
            history = history.Record(new InstalledPack(inspection.Folder, inspection.ConfigVersion, PackRevision.From(page),
                "Google Drive", DateTimeOffset.UtcNow, result.BackupPath));
            Assert.False(Row(page, history, local).UpdateAvailable);
        }
        Assert.Equal("1", LocalSongPack.Read(history.History[0].Backup).Version);
        Assert.Equal("2", history.History[0].ConfigVersion);
        Assert.Empty(Directory.EnumerateFiles(temp.Root, ".dmm-download-*"));
    }

    [Theory]
    [InlineData("unexpected.dll")]
    [InlineData("unexpected.EXE")]
    [InlineData("unexpected.cmd")]
    [InlineData("unexpected.ps1")]
    public async Task ExecutableContentSuspendsAutomaticInstallationBeforeWritingMods(string name)
    {
        using var temp = new PackWorkspace();
        var pack = temp.CreatePack("input", "2", 9910);
        File.WriteAllBytes(Path.Combine(pack, "rom", name), Array.Empty<byte>());
        PackInspection? preview = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SongEditService().ImportTrackedPackAsync(pack, temp.Mods, new(Release, null, p =>
            {
                preview = p;
                return p.ReviewReason(Row(Release)) == null ? PackRevision.From(Release) : null;
            })));
        Assert.True(preview?.HasPlugin);
        Assert.Empty(Directory.GetDirectories(temp.Mods));
    }

    [Fact]
    public async Task GameBananaOnlyAcceptsRealSiteDownloadsAndChecksTheCatalogSize()
    {
        using var temp = new PackWorkspace();
        var source = new PackSource("Full.zip", "https://gamebanana.com/dl/123456", true, "Full.zip", 6000);
        Assert.Null(PackDownloadLink.From(source with { Size = 125 }, Release));
        Assert.Null(PackDownloadLink.From(source with { Url = "https://other.example.org/dl/123456" }, Release));
        Assert.Null(PackDownloadLink.From(source with { OnSite = false }, Release));
        Assert.Null(PackDownloadLink.From(source with { Url = "https://gamebanana.com/dl/123?url=another" }, Release));
        Assert.Null(PackDownloadLink.From(source with { Label = "Update Package from 1 to 2" }, Release));
        var link = PackDownloadLink.From(source, Release);
        Assert.NotNull(link);
        Assert.Throws<InvalidDataException>(() => link.Redirect(link.Address, new Uri("https://files.gamebanana.com.evil.example/full.zip")));
        var bytes = PackDownloadTests.MakeZip(temp);
        using var client = PackDownloadTests.Client(uri => uri.Host == "gamebanana.com"
            ? PackDownloadTests.Redirect("https://files.gamebanana.com/mods/full.zip")
            : PackDownloadTests.Content(bytes, "Full.zip"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(link, temp.Mods, null, null, default));
        Assert.Contains("大小", error.Message);
        var previousCache = PackDownloadLink.From(new PackSource("Full.zip  ·  8.0 MB", source.Url, true), Release);
        using var archive = await client.DownloadAsync(previousCache, temp.Mods, null, null, default);
        Assert.Equal(bytes, File.ReadAllBytes(archive.FilePath));
    }

    [Fact]
    public async Task TinyChunksAndUnknownLengthAreSupportedWithoutBufferingTheWholeArchive()
    {
        using var temp = new PackWorkspace();
        var bytes = PackDownloadTests.MakeZip(temp);
        var link = PackDownloadLink.From(new PackSource("Full", "https://drive.google.com/open?id=full"), Release);
        using var client = PackDownloadTests.Client(_ => new HttpResponseMessage
        {
            Content = new StreamContent(new FragmentedStream(bytes))
        });
        using var archive = await client.DownloadAsync(link, temp.Mods, null, null, default);
        Assert.Equal(bytes, File.ReadAllBytes(archive.FilePath));
        Assert.EndsWith(".zip", archive.FilePath);
    }

    private sealed class FragmentedStream : MemoryStream
    {
        internal FragmentedStream(byte[] bytes) : base(bytes) { }
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
    }
}
