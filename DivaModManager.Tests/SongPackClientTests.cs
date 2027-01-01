using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongPackClientTests
{
    [Fact]
    public void ExtractsUnambiguousWebLinksAndKeepsMirrorLabelsWhenBananaHostsADummy()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            _idRow = "222", _sName = "Name &amp; more",
            _aGame = new { _idRow = 16522 }, _aRootCategory = new { _idRow = 17345 },
            _aCategory = new { _idRow = 49046, _sName = "Edit Ports" },
            _aPreviewMedia = new
            {
                _aImages = new[]
                {
                    new
                    {
                        _sType = "screenshot", _sBaseUrl = "https://images.gamebanana.com/img/ss/mods",
                        _sFile = "cover.png", _sFile530 = "530-90_cover.png", _sFile220 = ""
                    },
                    new
                    {
                        _sType = "screenshot", _sBaseUrl = "https://images.gamebanana.com/img/ss/mods",
                        _sFile = "second.png", _sFile530 = "", _sFile220 = "220-90_second.png"
                    }
                }
            },
            _tsDateAdded = 200, _tsDateUpdated = 400,
            _aSubmitter = new { _sName = "Person" },
            _sText = "<a href=\"https://drive.google.com/drive/folders/ABC?resourcekey=1&amp;usp=share\">Mirror</a>" +
                " https://docs.google.com/spreadsheets/d/list https://drive.google.com.example.com/x",
            _aAlternateFileSources = new[]
            {
                new { url = "file:///C:/something.exe", description = "invalid" },
                new { url = "https://drive.google.com/drive/folders/ABC?resourcekey=1&usp=share", description = "Full version" },
                new { url = "https://example.net/share", description = "Download here" }
            },
            _aLatestUpdates = new[]
            {
                new { _tsDateAdded = 210, _sVersion = "1.0", _sText = "ignore", _sTitle = "initial" },
                new { _tsDateAdded = 405, _sVersion = "2.0", _sText = "New<br>https://drive.google.com/file/d/update/view", _sTitle = "Patch" }
            },
            _aFiles = new[]
            {
                new { _idRow = 999, _sFile = "placeholder.zip", _nFilesize = 210, _bIsArchived = false },
                new { _idRow = 901, _sFile = "OLD.zip", _nFilesize = 1000, _bIsArchived = true }
            }
        }));
        var record = SongPackClient.Parse(json.RootElement);
        Assert.Equal("Name & more", record.Title);
        Assert.Equal("Person", record.Author);
        Assert.Equal(200, record.Published);
        Assert.Equal(405, record.Updated);
        Assert.Equal("2.0", record.Version);
        Assert.Equal("1.0", record.Previous.Label);
        Assert.Equal(210, record.Previous.Updated);
        Assert.Equal("Patch", record.UpdateTitle);
        Assert.Equal("https://images.gamebanana.com/img/ss/mods/cover.png", record.Cover.AbsoluteUri);
        Assert.StartsWith("New\n", record.Changes);
        Assert.Collection(record.Sources,
            mirror => { Assert.True(mirror.IsDrive); Assert.Equal("Full version", mirror.Label); },
            text => { Assert.True(text.IsDrive); Assert.Contains("update", text.Url); },
            external => Assert.Equal("example.net", external.Host),
            file =>
            {
                Assert.True(file.OnSite);
                Assert.Contains("小文件", file.Label);
                Assert.Equal("https://gamebanana.com/dl/999", file.Url);
            });
    }

    [Fact]
    public void ExtractsDivaCoverFromCommonImageFields()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            id = 345, post_type = "Song", time = "2026-12-31T12:00:00Z", name = "Diva pack",
            image = new { url = "https://divamodarchive.com/uploads/covers/345.webp" },
            authors = new[] { new { display_name = "作者", name = "Author" } },
            files = Array.Empty<string>(), file_names = Array.Empty<string>(), file_sizes = Array.Empty<long>()
        }));

        var record = DivaPackClient.Parse(json.RootElement);

        Assert.NotNull(record);
        Assert.Equal(-345, record.Id);
        Assert.Equal("https://divamodarchive.com/uploads/covers/345.webp", record.Cover.AbsoluteUri);
    }

    [Fact]
    public void KeepsCoverWhenOnlyTheMirrorReleaseHasOne()
    {
        var banana = new SongPackRelease
        {
            Id = 12, Title = "Mirror pack", Author = "作者", Published = 100, Updated = 100
        };
        var diva = new SongPackRelease
        {
            Id = -34, Title = "Mirror pack", Author = "作者", Updated = 110,
            Cover = new Uri("https://divamodarchive.com/uploads/covers/34.webp")
        };

        var joined = PackMirrors.Join(new PackCatalog(), banana, diva, preferDiva: false);

        Assert.Equal(diva.Cover, joined.Cover);
    }

    [Theory]
    [InlineData("file:///C:/Temp/install.bat")]
    [InlineData("javascript:alert(0)")]
    [InlineData("https://drive.google.com@example.org")]
    [InlineData("http://localhost/a")]
    [InlineData("\\\\server\\share")]
    [InlineData("https://example.net/\nsecond")]
    public void RejectsNonWebOrMisleadingSources(string address) => Assert.False(PackSource.TryParse(address, out _));

    [Fact]
    public async Task FetchesBothTimelinesAndTrackedIdsAndMatchesByIdWhenABatchContainsADeletedPage()
    {
        var urls = new List<string>();
        using var http = new HttpClient(new Handler(url =>
        {
            urls.Add(url);
            if (url.Contains("ByCategory"))
                return Json(Index(url.Contains("Updated,DESC") ? 12 : 11));
            var ids = url.Split("_csvRowIds=").Last().Split(',').Select(Int32.Parse).ToArray();
            if (ids.Contains(999))
                return Json(new { _sErrorCode = "NO_SUCH_RECORD" }, HttpStatusCode.BadRequest);
            return Json(ids.Reverse().Select(i => Release(i)));
        }));
        var client = new SongPackClient(http);
        var result = await client.SyncAsync(new[] { 999, 77, 77 }, new Dictionary<int, SongPackRelease>(), 0, false, null, default);
        Assert.True(result.DiscoveryComplete);
        Assert.Equal(999, Assert.Single(result.Missing));
        Assert.Equal(new[] { 11, 12, 77 }, result.Releases.Select(r => r.Id).OrderBy(id => id));
        Assert.All(result.Releases, release => Assert.Equal("Pack " + release.Id, release.Title));
        Assert.Contains(urls, url => url.Contains("_tsDateAdded,DESC"));
        Assert.Contains(urls, url => url.Contains("_tsDateUpdated,DESC"));
        Assert.All(urls, url => Assert.StartsWith("https://gamebanana.com/api", url));
    }

    [Fact]
    public async Task SlowOrUnavailableCatalogDoesNotPreventCheckingTrackedPacksOrEraseKnownResults()
    {
        using var http = new HttpClient(new Handler(url => url.Contains("ByCategory")
            ? Json(new { }, HttpStatusCode.ServiceUnavailable) : Json(new[] { Release(21) })));
        var client = new SongPackClient(http);
        var before = DateTimeOffset.UtcNow.AddHours(-1);
        var catalog = new PackCatalog { LastRefresh = before, Releases = new() { [45] = new SongPackRelease { Id = 45 } } };
        var result = await client.SyncAsync(new[] { 21 }, catalog.Releases, 0, false, null, default);
        var updated = catalog.Merge(result, DateTimeOffset.UtcNow);
        Assert.False(result.DiscoveryComplete);
        Assert.Equal(before, updated.LastRefresh);
        Assert.Equal(2, updated.Releases.Count);
        Assert.Contains("获取失败", result.Error);
    }

    [Fact]
    public async Task ScansPastOnePageAfterALongAbsenceAndKeepsRemoteRequestsBounded()
    {
        var batches = 0;
        using var http = new HttpClient(new Handler(url =>
        {
            if (url.Contains("ByCategory"))
                return url.Contains("_nPage=1") ? Json(Enumerable.Range(1, 50).Select(i => Index(i)[0])) : Json(Index(51));
            var ids = url.Split("_csvRowIds=").Last().Split(',').Select(Int32.Parse).ToArray();
            Assert.InRange(ids.Length, 1, 50);
            batches++;
            return Json(ids.Select(i => Release(i)));
        }));
        var result = await new SongPackClient(http).SyncAsync(new[] { 51 }, new Dictionary<int, SongPackRelease>(), 10, false, null, default);
        Assert.Equal(51, result.Releases.Count);
        Assert.Equal(2, batches);
    }

    [Fact]
    public async Task FullSyncDoesNotStopEarlyWhenSomeRowsAreFiltered()
    {
        using var http = new HttpClient(new Handler(url =>
        {
            if (url.Contains("ByCategory"))
                return url.Contains("_nPage=1")
                    ? Json(Enumerable.Range(1, 50).Select(i => new { _idRow = i, _tsDateAdded = 100, _bIsNsfw = i <= 8 }))
                    : Json(Index(51));
            var ids = url.Split("_csvRowIds=").Last().Split(',').Select(Int32.Parse);
            return Json(ids.Select(i => Release(i)));
        }));
        var result = await new SongPackClient(http).SyncAsync(Array.Empty<int>(), new Dictionary<int, SongPackRelease>(),
            200, true, null, default);
        Assert.Equal(43, result.Releases.Count);
        Assert.Contains(result.Releases, item => item.Id == 51);
    }

    [Fact]
    public async Task WrongGameAndCategoryAreNotTreatedAsSongPacks()
    {
        using var http = new HttpClient(new Handler(_ => Json(new[] { Release(1, 9999), Release(2, 16522, 10) })));
        Assert.Null(await new SongPackClient(http).LookupAsync(1, default));
        Assert.Null(await new SongPackClient(http).LookupAsync(2, default));
    }

    private static object[] Index(int id) => new object[] { new { _idRow = id, _tsDateAdded = 100, _tsDateUpdated = 120 } };
    private static object Release(int id, int game = 16522, int category = 17345) => new
    {
        _idRow = id, _sName = "Pack " + id, _aGame = new { _idRow = game },
        _aRootCategory = new { _idRow = category }, _tsDateAdded = 100, _tsDateUpdated = 120, _sVersion = "1.5"
    };

    private static HttpResponseMessage Json(object obj, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json") };

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> handle;
        internal Handler(Func<string, HttpResponseMessage> handle) => this.handle = handle;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(handle(request.RequestUri!.AbsoluteUri));
        }
    }
}
