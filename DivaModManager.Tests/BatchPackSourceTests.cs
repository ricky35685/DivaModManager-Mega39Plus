using System.Net;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class BatchPackSourceTests
{
    private const string Drive = "https://drive.google.com/file/d/pack_A/view";
    private const string Folder = "https://drive.google.com/drive/folders/folder_A";
    private const long Now = 1780400000;
    private static readonly PackSource Banana = new("Example.zip", "https://gamebanana.com/dl/999", true,
        "Example.zip", 2000000);
    private static readonly PackSource Diva = new("Example.zip",
        "https://divamodarchive.com/api/v1/posts/24/download/0", true, "Example.zip", 2000000);
    private static readonly PackSource Cloud = new("Download from Google Drive", Drive);
    private static readonly PackSource Directory = new("Full", Folder + "?resourcekey=parent");
    private static readonly LocalSongPack Local = new("Local", "Example", "Author", "1.0", 42, 0);
    private static SongPackRelease Release(params PackSource[] sources) => new()
    {
        Id = 42, Title = "Example", Author = "Author", Updated = Now, Version = "2.0", Sources = sources
    };
    private static SongPackRow Row(SongPackRelease release, PackPreference? preference = null,
        LocalSongPack? local = null) =>
        new(release.Id, release, preference ?? new(), new[] { local ?? Local }, 1, false);

    // A non-folder resolution must not fetch any bytes, including from Drive.
    private static async Task<BatchPackSource> Resolve(SongPackRow row)
    {
        using var client = PackDownloadTests.Client(_ => throw new InvalidOperationException("Unexpected network request"));
        return await BatchPackSource.ResolveAsync(row, client, default);
    }

    private static void Review(BatchPackSource source)
    {
        Assert.Null(source.Source);
        Assert.Null(source.Link);
        Assert.False(String.IsNullOrWhiteSpace(source.Reason));
        Assert.DoesNotContain("https://", source.Reason);
        Assert.DoesNotContain("resourcekey", source.Reason);
        Assert.False(source.MatchesDownload("Example.zip", "2.0"));
    }

    [Fact]
    public async Task UniquePublishedArchivesFromEitherSiteAndDriveAreResolvedWithoutDownloading()
    {
        var gb = await Resolve(Row(Release(Banana)));
        Assert.Equal(Banana, gb.Source);
        Assert.Equal(Banana.Url, gb.Link.Address.AbsoluteUri);
        var dma = await Resolve(Row(Release(Diva) with { Id = -24, Version = null }, local: Local with { PageId = -24 }));
        Assert.True(dma.Link.IsDiva);
        Assert.Equal(Diva.Size, dma.Link.Size);
        var file = await Resolve(Row(Release(Cloud)));
        Assert.Equal("pack_A", file.Link.Drive.Id);
        var withSize = await Resolve(Row(Release(Cloud with { Label = "Full v2.0 (3.4 GB)" })));
        Assert.Equal("pack_A", withSize.Link.Drive.Id);
        Assert.True(file.MatchesDownload("Example v2.0.7z", "2.0"));
        Assert.False(file.MatchesDownload("Example v1.0.7z", "2.0"));
        Assert.False(file.MatchesDownload("Google Drive.zip", "2.0"));
    }

    [Fact]
    public async Task PlaceholdersAndPatchesDoNotHideTheRealPublishedFileOrItsResourceKey()
    {
        var release = Release(Banana with { Size = 200 }, Banana with
        {
            Url = "https://gamebanana.com/dl/333", FileName = null, Size = null, Label = "download.zip  ·  226 字节"
        }, Cloud, new PackSource("Full", "https://drive.google.com/open?id=pack_A&resourcekey=key"),
            new PackSource("Update package", "https://drive.google.com/file/d/diff/view"));
        var file = await Resolve(Row(release));
        Assert.Equal("key", file.Link.Drive.ResourceKey);
        Assert.Equal("key", DriveLink.Parse(file.Source.Url).ResourceKey);
        var saved = await Resolve(Row(Release(Cloud), new PackPreference { CustomUrl = Drive + "?resourcekey=mine" }));
        Assert.Equal("mine", saved.Link.Drive.ResourceKey);
    }

    [Fact]
    public async Task GenericAliasesNeverOverrideAConflictOrSupplyAnUnpublishedFile()
    {
        foreach (var alternate in new[]
        {
            Cloud with { Label = "Patch only" }, Cloud with { FileName = "Update.zip" },
            Cloud with { Url = "https://drive.google.com/drive/folders/pack_A" },
            Cloud with { Url = Drive + "?resourcekey=second" }
        })
            Review(await Resolve(Row(Release(Cloud with { Url = Drive + "?resourcekey=first" }, alternate))));
        Review(await Resolve(Row(Release(Cloud), new PackPreference { CustomUrl = Folder })));
        Review(await Resolve(Row(Release(), new PackPreference { CustomUrl = Drive })));
        Review(await Resolve(Row(Release(Cloud with { FileName = "One.zip" }, Cloud with { FileName = "Two.zip" }))));
        Review(await Resolve(Row(Release(Banana, Banana with { Size = 100000 }))));
    }

    [Fact]
    public async Task InvalidMismatchedOrOlderSourcesRequireManualReview()
    {
        foreach (var source in new[]
        {
            Banana with { Url = "https://example.com/dl/999" }, Banana with { OnSite = false }, Diva,
            Banana with { Size = PackArchive.MaximumBytes + 1 }, Banana with { Size = 4095 },
            Banana with { SourceUpdated = Now - 2 * 86400 }, Banana with { SourceUpdated = Now + 200 },
            Cloud with { SourceVersion = "1.0" }, Cloud with { Label = "Version 1.0", FileName = "Full.zip" },
            Cloud with { Label = "v1.0 full" }, Cloud with { Label = "files.pdf" },
            Cloud with { Label = "sample.mp4" }, Cloud with { Label = "old version" },
            Banana with { FileName = "Example v3.0.zip" }, Banana with { Label = "Example.zip  ·  hotfix" },
            new PackSource("Full", "https://drive.google.com.example.com/file/d/pack_A/view")
        })
            Review(await Resolve(Row(Release(source))));
        Review(await Resolve(Row(Release(Banana), new PackPreference { Ignored = true })));
        Review(await Resolve(Row(Release(Banana), new PackPreference { LinkedFolder = "Other" })));
        Review(await Resolve(Row(Release(Banana), local: Local with { PageId = 17 })));
        Review(await Resolve(Row(Release(Banana), local: Local with { Version = "3.0" })));
        Review(await Resolve(Row(Release(Banana) with { Title = "Feature patch" })));
        Review(await Resolve(Row(Release(Banana), local: Local with { Folder = "Update package" })));
        Review(await Resolve(Row(Release(Banana, Cloud with { Label = "Vocaloid only version" }))));
        Review(await Resolve(new SongPackRow(42, Release(Banana), new(), new[] { Local, Local }, 1, false)));
        Review(await Resolve(new SongPackRow(42, Release(Banana), new(), new[] { Local }, 1, true)));
    }

    [Fact]
    public async Task OnlyExplicitlyPairedByteAndNameMatchesUseTheInstalledPageAsTieBreaker()
    {
        var paired = Release(Banana, Diva) with { MirrorId = -24 };
        Assert.Equal(Banana, (await Resolve(Row(paired))).Source);
        Assert.Equal(Diva, (await Resolve(Row(paired, local: Local with { PageId = -24 }))).Source);
        Review(await Resolve(Row(paired with { Sources = new[] { Banana, Diva with { Size = 9999999 } } })));
        Review(await Resolve(Row(Release(Banana, Cloud))));
        Review(await Resolve(Row(Release(Banana, Diva))));
        Review(await Resolve(Row(Release(Banana, Banana with { Url = "https://gamebanana.com/dl/1000" }))));
    }

    [Fact]
    public async Task AReceiptNeedsTheExactReleaseProviderFileAndCurrentFolderVersion()
    {
        var release = Release(Banana, Cloud);
        var current = Local with { Version = "2.0" };
        var receipt = new InstalledPack(current.Folder, "2.0", PackRevision.From(release),
            "GameBanana  ·  Example.zip", DateTimeOffset.UtcNow, null);
        var selected = await Resolve(Row(release, new PackPreference().Record(receipt), current));
        Assert.Equal(Banana, selected.Source);
        foreach (var stale in new[]
        {
            receipt with { Source = "GameBanana" }, receipt with { Source = "GameBanana  ·  Other.zip" },
            receipt with { ConfigVersion = "1.0" }, receipt with { Revision = receipt.Revision with { Stamp = "old" } }
        })
            Review(await Resolve(Row(release, new PackPreference().Record(stale), current)));
    }

    private static string Entry(string name, string id = "abc") =>
        $"<a href='https://drive.google.com/file/d/{id}/view?resourcekey=child'>" +
        $"<div class='flip-entry-title'>{WebUtility.HtmlEncode(name)}</div></a>";

    [Fact]
    public async Task FolderAliasesFetchOneListingAndUseTheChildsOwnKeyOnly()
    {
        var requests = new List<Uri>();
        using var client = PackDownloadTests.Client(uri =>
        {
            requests.Add(uri);
            return PackDownloadTests.Html(Entry("README.zip", "readme") + Entry("Patch.zip", "patch") +
                Entry("Example & Stars v2.0.zip") + Entry("notes.txt", "text"));
        });
        var release = Release(Directory, Directory with { Url = Folder }, new PackSource("Full", "https://drive.google.com/open?id=abc"));
        var source = await BatchPackSource.ResolveAsync(Row(release), client, default);
        Assert.Equal("https://drive.google.com/embeddedfolderview?id=folder_A&resourcekey=parent",
            Assert.Single(requests).AbsoluteUri);
        Assert.False(source.Link.Drive.IsFolder);
        Assert.Equal("abc", source.Link.Drive.Id);
        Assert.Equal("child", source.Link.Drive.ResourceKey);
        Assert.Equal("Example & Stars v2.0.zip", source.Source.FileName);
        Assert.Equal(source.Link.Drive, DriveLink.Parse(source.Source.Url));
        Assert.True(source.MatchesDownload("example_%26_stars_v2.0.ZIP", "v2.0"));
        Assert.False(source.MatchesDownload("Other v2.0.zip", "2.0"));
    }

    [Fact]
    public async Task AFolderDisplayNameIsNotAnArchiveNameOrTheDownloadedSize()
    {
        var folder = Directory with { FileName = "Diva Folder", Size = 0 };
        var page = Release(folder) with { Id = -24 };
        var local = Local with { PageId = -24 };
        using var client = PackDownloadTests.Client(_ => PackDownloadTests.Html(Entry("Example.zip")));
        var source = await BatchPackSource.ResolveAsync(Row(page, local: local), client, default);
        Assert.Equal("Example.zip", source.Source.FileName);
        Assert.Null(source.Source.Size);
        Assert.True(source.MatchesDownload("Example.zip", "2.0"));
        var patch = page with { Sources = new[] { folder with { FileName = "Patch" } } };
        Review(await Resolve(Row(patch, local: local)));
    }

    [Fact]
    public async Task NoGuessingFromFolderOrderDatesSubfoldersOrUnreachableListings()
    {
        foreach (var html in new[]
        {
            Entry("Example v1.zip", "old") + Entry("Example v2.zip", "new"),
            Entry("Example Lite.zip", "lite") + Entry("Example Full.zip", "full"),
            "<div class='flip-entry'>" + Entry("Example.zip") +
                "<div class='flip-entry-last-modified'>Oct 2, 2021</div></div>",
            Entry("Example v1.zip"), Entry("Pack.part001.rar"), Entry("Only patch.zip"),
            "<a href='" + Folder + "'><div class='flip-entry-title'>Other</div></a>" + Entry("Example.zip"),
            Entry("Example.zip") + Entry("Example.zip", "another"),
            "<html>Request access</html>", ""
        })
        {
            using var client = PackDownloadTests.Client(_ => PackDownloadTests.Html(html));
            Review(await BatchPackSource.ResolveAsync(Row(Release(Directory)), client, default));
        }
        using var blocked = PackDownloadTests.Client(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        Review(await BatchPackSource.ResolveAsync(Row(Release(Directory)), blocked, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BatchPackSource.ResolveAsync(Row(Release(Directory)), blocked, cancelled.Token));
    }

    [Fact]
    public async Task ACancelledListingIsNeverTreatedAsAnUnavailableMirror()
    {
        using var cancel = new CancellationTokenSource();
        using var client = PackDownloadTests.Client(_ =>
        {
            cancel.Cancel();
            return PackDownloadTests.Html(Entry("Example.zip"));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BatchPackSource.ResolveAsync(Row(Release(Directory)), client, cancel.Token));
    }

    [Theory]
    [InlineData("Google Drive.zip")]
    [InlineData("README.txt.zip")]
    [InlineData("Pack - previous version.zip")]
    [InlineData("patch.zip")]
    [InlineData("update_v2.0.7z")]
    [InlineData("Full%20Patch.rar")]
    [InlineData("HatsuneHotfix.zip")]
    [InlineData("Pack 1.0-2.0.zip")]
    [InlineData("Pack 1 to 2.zip")]
    [InlineData("Pack 1→2.7z")]
    [InlineData("Pack part 1.rar")]
    [InlineData("下载说明.zip")]
    [InlineData("Full.7z.001")]
    [InlineData("Pack part01 2.zip")]
    [InlineData("Pack Add-On.7z")]
    [InlineData("Pack no PV.rar")]
    [InlineData("Pack精简版.zip")]
    [InlineData("Only chart.7z")]
    [InlineData("Pack.7z.exe")]
    [InlineData("../full.zip")]
    [InlineData("full\u202e.zip")]
    public void ActualFileNameIsAnIndependentGate(string name) => Assert.False(BatchPackSource.EligibleFile(name));

    [Theory]
    [InlineData("Example_1.10.7z", "1.10", true)]
    [InlineData("Example_v1_10.zip", "1.10", true)]
    [InlineData("Example_v1_10.zip", "1.4", false)]
    [InlineData("Example v1.0.7z", "1.1", false)]
    [InlineData("Example%20v1.0.rar", "2.0", false)]
    [InlineData("Example Full.zip", null, true)]
    [InlineData("Updated full mod.zip", "2.0", true)]
    public void VersionsAreComparedNumericallyAcrossArchiveExtensions(string name, string? version, bool expected) =>
        Assert.Equal(expected, BatchPackSource.EligibleFile(name, version!));

    [Fact]
    public async Task HtmlEscapingAndSeparatorDifferencesAreAllowedButEditionAndVersionSwapsAreBlocked()
    {
        var file = Banana with { FileName = "夏空 & Stars v2.0.zip" };
        var source = await Resolve(Row(Release(file)));
        Assert.True(source.MatchesDownload("夏空_&amp;_Stars-v2.0.zip", "2.0"));
        Assert.True(source.MatchesDownload("%E5%A4%8F%E7%A9%BA%20%26%20Stars%20v2.0.zip", "2.0"));
        Assert.False(source.MatchesDownload("夏空 & Stars v2.0.7z", "2.0"));
        Assert.False(source.MatchesDownload("夏空 & Stars v1.0.zip", "2.0"));
        Assert.False(source.MatchesDownload("夏空 & Stars VOCALOID v2.0.zip", "2.0"));
    }
}
