using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class DivaPackTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private static readonly SongPackRelease Banana = new()
    {
        Id = 44,
        Title = "Example",
        Author = "Author",
        Published = 100,
        Updated = 200,
        Version = "2",
        Sources = new[] { new PackSource("Drive", "https://drive.google.com/file/d/full/view"),
            new PackSource("Diva", "https://divamodarchive.com/post/44") }
    };
    private static readonly SongPackRelease Diva = new()
    {
        Id = -44,
        Title = "Example",
        Author = "Author",
        Updated = 201,
        Sources = new[]
        {
            new PackSource("Complete", "https://divamodarchive.com/api/v1/posts/44/download/0", true, "Example.zip", 10000)
        }
    };

    [Theory]
    [InlineData("https://divamodarchive.com/posts/44", -44)]
    [InlineData("https://divamodarchive.com/post/44?lang=en#files", -44)]
    [InlineData("divamodarchive.com/post/44", -44)]
    [InlineData("DMA:44", -44)]
    [InlineData("dma #44", -44)]
    [InlineData("44", 44)]
    [InlineData("https://gamebanana.com/mods/44", 44)]
    public void ParsesBothSitesWithoutConfusingNumericIds(string input, int id)
    {
        Assert.True(PackPage.TryParse(input, out var parsed));
        Assert.Equal(id, parsed);
        Assert.True(PackPage.TryParse(PackPage.Url(id), out var roundTrip));
        Assert.Equal(id, roundTrip);
    }

    [Theory]
    [InlineData("https://divamodarchive.com/user/44")]
    [InlineData("https://divamodarchive.com:8888/post/44")]
    [InlineData("https://divamodarchive.com.fake.net/post/44")]
    [InlineData("https://divamodarchive.com/post/44/other")]
    [InlineData("DMA:0")]
    [InlineData("DMA:2147483648")]
    [InlineData("-44")]
    public void AmbiguousOrInvalidPageIdsAreRejected(string input) =>
        Assert.False(PackPage.TryParse(input, out _));

    [Fact]
    public void BrowserUsesTheSameEscapedSearchForPostsAndThePageCount()
    {
        Assert.Equal("filter=post_type=Song&query=A%26B%2BC", DMAFeedGenerator.SearchQuery(DMAFeedFilter.Song, "A&B+C"));
        Assert.Equal("query=", DMAFeedGenerator.SearchQuery(DMAFeedFilter.None, ""));
        Assert.Equal("filter=post_type=UI&query=", DMAFeedGenerator.SearchQuery(DMAFeedFilter.Ui, ""));
        Assert.False(new DivaModArchivePost { ID = 10, PostType = "Module" }.IsSongPack);
        Assert.True(new DivaModArchivePost { ID = 10, PostType = "Song" }.IsSongPack);
    }

    [Fact]
    public void OlderMirrorRequiresARevisionCheckAndAFileChangeOnEitherSiteIsDetectable()
    {
        var catalog = Both();
        var time = Now.ToUnixTimeSeconds();
        catalog.Releases[44] = Banana with { Updated = time };
        catalog.Releases[-44] = Diva with { Updated = time - 2 * 86400 };
        var row = Assert.Single(SongPackLibrary.Build(catalog, new PackPreferences(), Array.Empty<LocalSongPack>()));
        var preview = new PackInspection("Example", "Author", "2", "Example", 1, 1, 0, null, false);
        Assert.Null(preview.ReviewReason(row, row.Release.Sources.Single(s => s.IsDrive)));
        Assert.Contains("更晚", preview.ReviewReason(row, row.Release.Sources.Single(s => s.IsDiva)));
        var preferences = new PackPreferences().Change(new[] { row.Id }, p => p.Follow(row.Release));
        var next = catalog.MergeDiva(Feed(catalog.Releases[-44] with { Updated = time - 86400 }), Now);
        Assert.True(Assert.Single(SongPackLibrary.Build(next, preferences, Array.Empty<LocalSongPack>())).UpdateAvailable);
        Assert.False(Assert.Single(SongPackLibrary.Build(catalog with { Unavailable = new[] { -44 } },
            preferences, Array.Empty<LocalSongPack>())).UpdateAvailable);
    }

    [Fact]
    public void AddingASameDayMirrorPreservesExistingFollowsAndSkipsUntilTheMirrorChanges()
    {
        var cache = Both();
        var prefs = new PackPreferences().Change(new[] { 44 }, p => p.Follow(Banana));
        SongPackRow Row() => Assert.Single(SongPackLibrary.Build(cache, prefs, Array.Empty<LocalSongPack>()));
        Assert.False(Row().UpdateAvailable);
        prefs = prefs.Change(new[] { 44 }, p => p with { Skipped = Banana.Stamp });
        Assert.True(Row().Skipped);
        cache = cache.MergeDiva(Feed(Diva with { Updated = 220 }), Now);
        Assert.False(Row().Skipped);
        Assert.True(Row().UpdateAvailable);
    }

    [Fact]
    public void LaterDivaReleaseDoesNotInheritAnOlderGameBananaVersion()
    {
        var cache = Both();
        var time = Now.ToUnixTimeSeconds();
        cache.Releases[44] = Banana with { Updated = time - 3 * 86400 };
        cache.Releases[-44] = Diva with { Updated = time };
        var row = Assert.Single(SongPackLibrary.Build(cache, new PackPreferences(), Array.Empty<LocalSongPack>()));
        var drive = row.Release.Sources.Single(source => source.IsDrive);
        var dma = row.Release.Sources.Single(source => source.IsDiva);
        Assert.Equal("2", drive.SourceVersion);
        Assert.True(drive.OlderThan(row.Release));
        Assert.Null(row.Release.Version);
        Assert.Equal(SongPackRelease.FormatDate(time), row.RemoteText);
        var preview = new PackInspection("Example", "Author", "3", "Example", 1, 1, 0, null, false);
        Assert.Null(preview.ReviewReason(row, dma));
        Assert.Contains("更晚", preview.ReviewReason(row, drive));
        var remaining = SongPackLibrary.Build(cache with { Unavailable = new[] { -44 } },
            new PackPreferences(), Array.Empty<LocalSongPack>());
        Assert.Equal("2", Assert.Single(remaining).RemoteText);
        Assert.False(Assert.Single(remaining[0].Release.Sources).OlderThan(remaining[0].Release));
    }

    [Fact]
    public async Task OnlyPublicSongPostsAreIncludedWithTheCorrectFilesAndCrossLinks()
    {
        using var http = Http(_ => Json(new object[]
        {
            Post(44), Post(45, type:"Module"), Post(46, hidden:true), Post(47, adult:true),
            new { id=48, post_type="Song", time="invalid", name="bad time" }
        }));
        var result = await new DivaPackClient(http).SyncAsync(new PackCatalog(), new[] { -49, 10 }, null, default);
        var entry = Assert.Single(result.Releases);
        Assert.True(result.DiscoveryComplete);
        Assert.Equal(-49, Assert.Single(result.Missing));
        Assert.Equal(-44, entry.Id);
        Assert.Equal("https://divamodarchive.com/post/44", entry.Page);
        Assert.Equal("Author", entry.Author);
        Assert.Equal(44, entry.LinkedGameBananaId);
        Assert.Equal("Example", entry.Title);
        Assert.Equal(0, entry.Published);
        Assert.Equal(Now.ToUnixTimeSeconds(), entry.Updated);
        Assert.Contains("Dependency", entry.Description);
        Assert.Collection(entry.Sources,
            full =>
            {
                Assert.True(full.IsDiva); Assert.True(full.OnSite); Assert.Equal(9437184, full.Size);
                Assert.Equal("Complete.zip", full.FileName); Assert.NotNull(PackDownloadLink.From(full, entry));
            },
            other => { Assert.False(other.OnSite); Assert.Null(PackDownloadLink.From(other, entry)); },
            drive => Assert.True(drive.IsDrive));
    }

    [Fact]
    public async Task ScansPastFilteredPagesAndCanLookUpOneDivaPage()
    {
        using var http = Http(url =>
        {
            Assert.Equal("divamodarchive.com", url.Host);
            if (url.AbsolutePath.EndsWith("/44"))
                return Json(Post(44));
            Assert.Contains("filter=post_type=Song", url.Query);
            return url.Query.Contains("offset=0&")
                ? Json(Enumerable.Range(1, 100).Select(i => Post(i, hidden: i % 2 == 0)))
                : Json(new[] { Post(101) });
        });
        var client = new DivaPackClient(http);
        var result = await client.SyncAsync(new PackCatalog(), Array.Empty<int>(), null, default);
        Assert.True(result.DiscoveryComplete);
        Assert.Equal(51, result.Releases.Count);
        Assert.Contains(result.Releases, release => release.Id == -101);
        Assert.Equal(-44, (await client.LookupAsync(-44, default)).Id);
    }

    [Fact]
    public async Task AWholeFilteredPageIsSkippedButARepeatedPageDoesNotLoop()
    {
        var count = 0;
        var filtered = Enumerable.Range(1, 100).Select(i => Post(i, hidden: true)).ToArray();
        using var http = Http(url =>
        {
            Assert.True(++count <= 4);
            return url.Query.Contains("offset=0&") || count > 2 ? Json(filtered) : Json(new[] { Post(101) });
        });
        var client = new DivaPackClient(http);
        var result = await client.SyncAsync(new PackCatalog(), Array.Empty<int>(), null, default);
        Assert.Equal(-101, Assert.Single(result.Releases).Id);
        Assert.True(result.DiscoveryComplete);
        var repeated = await client.SyncAsync(Both(), Array.Empty<int>(), null, default);
        Assert.Equal(4, count);
        Assert.False(repeated.DiscoveryComplete);
        Assert.Empty(repeated.Missing);
    }

    [Fact]
    public async Task IndividualFailureDoesNotWipeTheOtherCatalogOrClaimPostsDisappeared()
    {
        using var temp = new PackWorkspace();
        var store = new SongPackStore(temp.Mods, temp.Root);
        var initial = new PackCatalog
        {
            Releases = new() { [-44] = Diva },
            LastDivaId = 44,
            LastDivaRefresh = Now
        };
        store.Save(initial);
        using var dma = Http(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var gb = Http(url => url.AbsolutePath.EndsWith("/ByCategory")
            ? Json(new[] { new { _idRow = 123, _tsDateAdded = 500, _tsDateUpdated = 510 } })
            : Json(new[] { new { _idRow=123, _tsDateAdded=500, _tsDateUpdated=510,
                _aGame=new { _idRow=16522 }, _aCategory=new { _idRow=17345 }, _sName="Banana" } }));
        var session = new SongPackSession(temp.Mods, store, new SongPackClient(gb), new DivaPackClient(dma));
        await session.RefreshAsync();
        var result = store.ReadCatalog();
        Assert.Contains("Diva 云盘", session.Warning);
        Assert.NotNull(result.LastRefresh);
        Assert.Equal(Now, result.LastDivaRefresh);
        Assert.Equal(44, result.LastDivaId);
        Assert.Equal(2, result.Releases.Count);
        Assert.Equal("Example", result.Releases[-44].Title);
        Assert.Equal("Banana", result.Releases[123].Title);
        Assert.Empty(result.Unavailable);
    }

    [Fact]
    public async Task FailedSecondDivaPageDoesNotReplaceTheFirstSyncBaseline()
    {
        using var http = Http(url => url.Query.Contains("offset=0&")
            ? Json(Enumerable.Range(1, 100).Select(i => Post(i)))
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var response = await new DivaPackClient(http).SyncAsync(new PackCatalog(), new[] { -1 }, null, default);
        Assert.False(response.DiscoveryComplete);
        Assert.Empty(response.Missing);
        Assert.Empty(response.Releases);
        var cache = new PackCatalog().MergeDiva(response, Now);
        Assert.Null(cache.LastDivaRefresh);
        Assert.Equal(0, cache.LastDivaId);
    }

    [Fact]
    public void InitialDivaInventoryIsNotNewAndAnOldPostBumpedToTheTopNeverBecomesNew()
    {
        var cache = new PackCatalog().MergeDiva(Feed(Diva), Now);
        var prefs = new PackPreferences { DiscoverFrom = 1 };
        var first = Assert.Single(SongPackLibrary.Build(cache, prefs, Array.Empty<LocalSongPack>()));
        Assert.False(first.IsNew);
        Assert.False(first.InView(PackView.Recent));
        Assert.Equal("已收录", first.Status);
        Assert.True(first.InView(PackView.Diva));
        prefs = prefs.Change(new[] { -44 }, p => p.Follow(first.Release));
        var bumped = Diva with { Updated = 401 };
        var recent = Diva with { Id = -47, Updated = 400 };
        var old = Diva with { Id = -22, Updated = 405 };
        cache = cache.MergeDiva(Feed(bumped, recent, old), Now.AddMinutes(5));
        var rows = SongPackLibrary.Build(cache, prefs, Array.Empty<LocalSongPack>());
        Assert.Equal(-47, Assert.Single(SongPackLibrary.Filter(rows, PackView.New, "")).Id);
        Assert.Equal(-44, Assert.Single(SongPackLibrary.Filter(rows, PackView.Updates, "")).Id);
        Assert.Equal(-44, Assert.Single(SongPackLibrary.Filter(rows, PackView.Recent, "")).Id);
        Assert.Equal(47, cache.LastDivaId);
        cache = cache.MergeDiva(Feed(bumped, recent with { Updated = 600 }, old), Now.AddDays(1));
        Assert.Equal(400, cache.Releases[-47].Published);
        Assert.Equal(0, cache.Releases[-22].Published);
    }

    [Fact]
    public void DivaListUsesItsOwnDatesAndKeepsSelectionsDistinct()
    {
        var cache = Both();
        cache.Releases[44] = Banana with { Updated = 600 };
        cache.Releases[-45] = Diva with { Id = -45, Title = "Second", Updated = 300 };
        cache.Releases[-46] = Diva with { Id = -46, Title = "Third", Updated = 400 };
        var rows = SongPackLibrary.Build(cache, new PackPreferences(), Array.Empty<LocalSongPack>());
        var ordered = SongPackLibrary.Filter(rows, PackView.Diva, "").ToArray();
        Assert.Equal(new[] { "-46", "-45", "44" }, ordered.Select(row => row.Key));
        Assert.Equal(201, ordered[2].Release.DivaTime);
        Assert.Equal(600, ordered[2].Release.Updated);
        var removed = SongPackLibrary.Build(cache with { Unavailable = new[] { -44 } },
            new PackPreferences(), Array.Empty<LocalSongPack>());
        Assert.DoesNotContain(SongPackLibrary.Filter(removed, PackView.Diva, ""), row => row.Id == 44);
    }

    [Fact]
    public void MatchingCrossPostSharesOneRowWithoutReassigningExistingReceiptsOrDuplicatingFiles()
    {
        var cache = Both();
        var local = new LocalSongPack("Local", "Example", "Author", "2", -44, 201);
        var pref = new PackPreferences().Change(new[] { -44 }, p =>
            p.Record(new InstalledPack("Local", "2", PackRevision.From(Diva), "Diva 云盘", Now, null)));
        var row = Assert.Single(SongPackLibrary.Build(cache, pref, new[] { local }));
        Assert.True(row.MatchesPage(44) && row.MatchesPage(-44));
        Assert.Equal(-44, row.Id);
        Assert.False(row.UpdateAvailable);
        Assert.False(row.IsNew);
        Assert.True(row.Installed);
        Assert.False(row.NeedsReview);
        Assert.Equal("已安装", row.Status);
        Assert.Equal("-44", row.Key);
        Assert.Equal(2, row.Release.Sources.Length);
        Assert.True(row.HasDrive);
        Assert.True(row.InView(PackView.Diva));
        Assert.True(row.Matches("DMA:44") && row.Matches("44"));
        Assert.Equal(new[] { -44, 44 }, SongPackLibrary.TrackedIds(new[] { row }).OrderBy(i => i));
        var change = cache.MergeDiva(Feed(Diva with { Updated = Now.AddDays(2).ToUnixTimeSeconds() }), Now.AddDays(2));
        Assert.True(Assert.Single(SongPackLibrary.Build(change, pref, new[] { local })).UpdateAvailable);
        Assert.Equal(2, cache.Releases.Count);
    }

    [Fact]
    public void SameTitleWithoutALinkAndIndependentChoicesAreNeverSilentlyMerged()
    {
        var cache = Both();
        cache.Releases[44] = Banana with { Sources = Array.Empty<PackSource>() };
        Assert.Equal(2, SongPackLibrary.Build(cache, new PackPreferences(), Array.Empty<LocalSongPack>()).Count);
        var prefs = new PackPreferences().Change(new[] { -44 }, p => p with { Ignored = true })
            .Change(new[] { 44 }, p => p.Follow(Banana));
        var rows = SongPackLibrary.Build(Both(), prefs, Array.Empty<LocalSongPack>());
        Assert.Equal(2, rows.Count);
        Assert.Equal(-44, Assert.Single(rows.Where(row => row.InView(PackView.Ignored))).Id);
        Assert.Equal(44, Assert.Single(rows.Where(row => row.InView(PackView.Following))).Id);
    }

    [Fact]
    public void OldDivaMetadataAndNewNegativeKeysRoundTripWithoutAffectingGameBanana()
    {
        using var temp = new PackWorkspace();
        var folder = temp.CreatePack("example", "1", 9920);
        var file = Path.Combine(folder, "mod.json");
        File.WriteAllText(file, "{\"id\":44,\"cat\":\"Song\"}");
        Assert.Equal(-44, LocalSongPack.Read(folder).PageId);
        File.WriteAllText(file, "{\"id\":44,\"homepage\":\"https://divamodarchive.com/posts/44\"}");
        Assert.Equal(-44, LocalSongPack.Read(folder).PageId);
        File.WriteAllText(file, "{\"id\":44,\"cat\":\"Song\",\"homepage\":\"https://gamebanana.com/mods/44\"}");
        Assert.Equal(44, LocalSongPack.Read(folder).PageId);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Both());
        store.Save(new PackPreferences().Change(new[] { -44 }, p => p.Follow(Diva))
            .Change(new[] { 44 }, p => p with { Ignored = true }));
        Assert.Equal(2, store.ReadCatalog().Releases.Count);
        Assert.NotNull(store.ReadPreferences().Get(-44).FollowedAt);
        Assert.True(store.ReadPreferences().Get(44).Ignored);
        Assert.False(store.ReadPreferences().Get(-44).Ignored);
    }

    [Fact]
    public async Task DmaDownloadCanFollowOnlyItsFileHostAndInstallASingleDatedPack()
    {
        using var temp = new PackWorkspace();
        var bytes = PackDownloadTests.MakeZip(temp);
        var source = Diva.Sources[0] with { Size = bytes.Length };
        var row = new SongPackRow(Diva.Id, Diva, new PackPreference(), Array.Empty<LocalSongPack>(), 1, false);
        var link = PackDownloadLink.From(source, Diva);
        Assert.NotNull(link);
        Assert.Throws<InvalidDataException>(() => link.Redirect(link.Address, new Uri("https://example.org/api/file/item")));
        var calls = 0;
        using var client = PackDownloadTests.Client(url =>
        {
            calls++;
            if (url.Host == "divamodarchive.com")
                return PackDownloadTests.Redirect("https://pixeldrain.com/api/filesystem/abc?download");
            Assert.Equal("pixeldrain.com", url.IdnHost);
            return PackDownloadTests.Content(bytes, "Example.zip");
        });
        using var archive = await client.DownloadAsync(link, temp.Mods, null, null, default);
        string? review = null;
        var result = await new SongEditService().ImportTrackedPackAsync(archive.FilePath, temp.Mods, new(Diva, null, preview =>
        {
            review = preview.ReviewReason(row, source);
            return PackRevision.From(Diva);
        }));
        Assert.True(result.Success, result.Message);
        Assert.Null(review);
        Assert.Equal(2, calls);
        var local = LocalSongPack.Read(result.InstalledModPath);
        Assert.Equal(-44, local.PageId);
        Assert.Equal("2", local.Version);
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.InstalledModPath!, "mod.json")));
        Assert.Equal(44, metadata.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(Diva.Page, metadata.RootElement.GetProperty("homepage").GetString());
    }

    [Theory]
    [InlineData("https://divamodarchive.com/api/v1/posts/777/download/0", "Full.zip")]
    [InlineData("https://divamodarchive.com/api/v1/posts/44/download/0", "Patch.zip")]
    [InlineData("https://divamodarchive.com/api/v1/posts/44/download/0", "Full.exe")]
    [InlineData("https://divamodarchive.com/api/v1/posts/44/download/abc", "Full.zip")]
    [InlineData("https://divamodarchive.com/post/44", "Full.zip")]
    [InlineData("https://pixeldrain.com/api/filesystem/abc?download", "Full.zip")]
    [InlineData("https://gamebanana.com/dl/44", "Full.zip")]
    public void UntrustedOrMismatchedDivaFilesHaveNoAutomaticAction(string url, string name) =>
        Assert.Null(PackDownloadLink.From(new PackSource(name, url, true, name, 7000), Diva));

    private static PackCatalog Both() => new() { Releases = new() { [44] = Banana, [-44] = Diva } };
    private static PackSyncResult Feed(params SongPackRelease[] items) => new(items, Array.Empty<int>(), "", true);
    private static HttpClient Http(Func<Uri, HttpResponseMessage> reply) => new(new PackDownloadTests.Handler(reply));
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static object Post(int id, string type = "Song", bool hidden = false, bool adult = false) => new
    {
        id,
        name = "Example",
        post_type = type,
        @private = hidden,
        @explicit = adult,
        time = Now.ToString("O"),
        text = "https://gamebanana.com/mods/44 https://drive.google.com/file/d/full/view",
        authors = new[] { new { display_name = "Author" } },
        dependencies = new[] { new { name = "Dependency" } },
        files = new[] { $"https://divamodarchive.com/api/v1/posts/{id}/download/0", "https://example.org/other" },
        file_names = new[] { "Complete.zip", "Alternate.zip" },
        file_sizes = new[] { 9437184, 1048576 }
    };
}
