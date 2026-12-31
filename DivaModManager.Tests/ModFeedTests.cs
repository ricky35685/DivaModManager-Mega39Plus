using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModFeedTests
{
    private static HttpResponseMessage Reply(string body, string? count = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        if (count != null)
            response.Headers.TryAddWithoutValidation("X-GbApi-Metadata_nRecordCount", count);
        return response;
    }

    private sealed class Handler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> read) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            read(request.RequestUri!, token);
    }

    private static HttpClient Http(Func<Uri, HttpResponseMessage> handle) =>
        new(new Handler((uri, _) => Task.FromResult(handle(uri))));

    [Fact]
    public async Task SearchPreservesChineseNamesAndEscapesSeparatorsWithoutTrustingServerFilters()
    {
        const string query = "初音 & #2 + 50%";
        using var client = Http(uri =>
        {
            Assert.Equal("/apiv6/Mod/ByName", uri.AbsolutePath);
            Assert.Contains($"_sName=*{Uri.EscapeDataString(query)}*&_idGameRow=16522", uri.Query);
            Assert.Contains("_nPage=2", uri.Query);
            Assert.Contains("_sbIsNsfw", uri.Query);
            Assert.Empty(uri.Fragment);
            return Reply("""
                [
                  {"_sName":"0001","_nViewCount":"10","_aGame":{"_idRow":"16522"},
                   "_aFiles":[{"_idRow":45,"_sFile":"新.7z"},{"_idRow":"44","_bIsArchived":true}]},
                  {"_sName":"隐藏","_bIsNsfw":true},
                  {"_sName":"其他游戏","_aGame":{"_idRow":123}}
                ]
                """, "21");
        });
        var page = await new GameBananaFeed(client).GetAsync(2, GameFilter.MMP, TypeFilter.Mods,
            FeedFilter.None, null, null, 10, false, query, default);
        Assert.Equal(3, page.TotalPages);
        var item = Assert.Single(page.Records);
        Assert.Equal("0001", item.Title);
        Assert.Equal(10, item.Views);
        Assert.Equal("45", Assert.Single(item.AllFiles).Id);
    }

    [Fact]
    public async Task CachedPagesKeepTheirOriginalTimestampAndDoNotShareViewCollections()
    {
        int calls = 0;
        using var client = Http(_ =>
        {
            calls++;
            return Reply("""[{"_sName":"一"}]""", "1");
        });
        var browser = new GameBananaFeed(client);
        Task<GameBananaModList> Read(CancellationToken token = default) =>
            browser.GetAsync(1, GameFilter.MMP, TypeFilter.Mods, FeedFilter.Recent, null, null, 10, false, "", token);
        var first = await Read();
        first.Records.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(new CancellationToken(true)));
        var second = await Read();
        Assert.Equal("一", Assert.Single(second.Records).Title);
        Assert.Equal(first.TimeFetched, second.TimeFetched);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MostSpecificCategoryIsUsedAndHiddenRowsDoNotEndPagination()
    {
        using var client = Http(uri =>
        {
            Assert.Equal("/apiv6/Wip/ByCategory", uri.AbsolutePath);
            Assert.Contains("_aCategoryRowIds[]=12", uri.Query);
            Assert.Contains("&_sOrderBy=_tsDateAdded,DESC", uri.Query);
            return Reply("""
                [
                  {"_aCategory":{"_idRow":11}},
                  {"_aCategory":{"_idRow":12},"_sName":"保留"},
                  {"_aCategory":{"_idRow":12},"_bIsNsfw":true}
                ]
                """, "unknown");
        });
        var page = await new GameBananaFeed(client).GetAsync(1, GameFilter.MMP, TypeFilter.WiPs,
            FeedFilter.Featured, new() { ID = 11 }, new() { ID = 12 }, 3, false, "  ", default);
        Assert.Equal("保留", Assert.Single(page.Records).Title);
        Assert.Equal(2, page.TotalPages);
    }

    [Fact]
    public async Task CategoriesAreCachedByTypeWithoutStrippingQuotesFromNumericNames()
    {
        var requests = new List<Uri>();
        using var client = Http(uri =>
        {
            requests.Add(uri);
            if (uri.AbsolutePath.Contains("SoundCategory"))
                return Reply("[]", "0");
            if (uri.Query.Contains("_nPage=1"))
                return Reply(JsonSerializer.Serialize(Enumerable.Range(1, 50)
                    .Select(id => new { _idRow = id.ToString(), _sName = id.ToString("D3") })), "52");
            return Reply("""[{"_idRow":50,"_sName":"重复"},{"_idRow":51,"_idParentCategoryRow":"1","_sName":"子类"}]""", "52");
        });
        var browser = new GameBananaFeed(client);
        var categories = await browser.GetCategoriesAsync(GameFilter.MMP, TypeFilter.Mods, default);
        Assert.Equal(51, categories.Count);
        Assert.Equal("001", categories[0].Name);
        Assert.Equal(0, categories[0].RootID);
        Assert.Equal(1, categories[^1].RootID);
        await browser.GetCategoriesAsync(GameFilter.MMP, TypeFilter.Mods, default);
        Assert.Empty(await browser.GetCategoriesAsync(GameFilter.MMP, TypeFilter.Sounds, default));
        Assert.Equal(3, requests.Count);
    }

    [Fact]
    public async Task ServerErrorsAndInvalidResultsAreNotCached()
    {
        int calls = 0;
        using var client = Http(uri =>
        {
            Assert.Equal("/apiv6/Sound/ByGame", uri.AbsolutePath);
            return ++calls switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => Reply("{}"),
                3 => Reply("not json"),
                _ => Reply("[]", "0")
            };
        });
        var browser = new GameBananaFeed(client);
        Task<GameBananaModList> Read() => browser.GetAsync(1, GameFilter.MMP, TypeFilter.Sounds,
            FeedFilter.Popular, null, null, 10, false, null, default);
        var error = await Assert.ThrowsAsync<HttpRequestException>(Read);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        await Assert.ThrowsAsync<InvalidDataException>(Read);
        var invalid = await Assert.ThrowsAsync<InvalidDataException>(Read);
        Assert.Contains("模组目录", invalid.Message);
        Assert.Equal(1, (await Read()).TotalPages);
        Assert.Empty((await Read()).Records);
        Assert.Equal(4, calls);
        browser.Clear();
        await Read();
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task DivaCountsInParallelAndReusesCountsAcrossPagesAndSorts()
    {
        var seen = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(async (uri, token) =>
        {
            seen.Enqueue(uri.AbsoluteUri);
            Assert.Contains("filter=post_type=UI&query=%E6%AD%8C%26%2B", uri.Query);
            if (seen.Count == 2)
                started.TrySetResult();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            return uri.AbsolutePath.EndsWith("/count") ? Reply("31") :
                Reply("""[{"id":1,"post_type":"UI"},{"id":2,"private":true},{"id":3,"explicit":true}]""");
        }));
        var browser = new DivaArchiveFeed(client);
        var first = await browser.GetAsync(1, DMAFeedSort.Latest, DMAFeedFilter.Ui, "歌&+", 10, default);
        Assert.Equal(1, Assert.Single(first.Posts).ID);
        Assert.Equal(4, first.TotalPages);
        var second = await browser.GetAsync(2, DMAFeedSort.Downloads, DMAFeedFilter.Ui, "歌&+", 20, default);
        Assert.Equal(2, second.TotalPages);
        Assert.Single(seen, url => url.Contains("/count?"));
        Assert.Single(seen, url => url.Contains("sort=download_count:desc") && url.EndsWith("offset=20&limit=20"));
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public async Task UnavailableCountStillDisplaysThePageAndRetriesOnlyTheCount()
    {
        int countRequests = 0, pageRequests = 0;
        using var client = Http(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/count"))
                return ++countRequests == 1 ? Reply("invalid") : Reply("20");
            pageRequests++;
            return Reply("""[{"id":1},{"id":2}]""");
        });
        var browser = new DivaArchiveFeed(client);
        Task<DivaModArchiveModList> Read() => browser.GetAsync(1, DMAFeedSort.Likes, DMAFeedFilter.None, "", 2, default);
        Assert.Equal(2, (await Read()).TotalPages);
        Assert.Equal(10, (await Read()).TotalPages);
        Assert.Equal(1, pageRequests);
        Assert.Equal(2, countRequests);
    }

    [Fact]
    public async Task FailedPostRequestCancelsOutstandingCountInsteadOfWaitingForItsTimeout()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(async (uri, token) =>
        {
            if (!uri.AbsolutePath.EndsWith("/count"))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
            catch (OperationCanceledException)
            {
                stopped.TrySetResult();
                throw;
            }
            return Reply("0");
        }));
        var page = new DivaArchiveFeed(client).GetAsync(1, DMAFeedSort.Latest, DMAFeedFilter.None, "", 20, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => page.WaitAsync(TimeSpan.FromSeconds(3)));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task CancellationStopsBothDivaRequestsAndAllowsAnImmediateRetry()
    {
        using var cancel = new CancellationTokenSource();
        int started = 0;
        using var client = new HttpClient(new Handler(async (uri, token) =>
        {
            if (Interlocked.Increment(ref started) == 2)
                cancel.Cancel();
            if (token.IsCancellationRequested || started < 2)
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            return Reply(uri.AbsolutePath.EndsWith("/count") ? "0" : "[]");
        }));
        var browser = new DivaArchiveFeed(client);
        Task<DivaModArchiveModList> Read(CancellationToken token) =>
            browser.GetAsync(1, DMAFeedSort.Latest, DMAFeedFilter.None, "", 20, token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(cancel.Token));
        Assert.Empty((await Read(default)).Posts);
        Assert.Equal(4, started);
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds;
        public override long GetTimestamp() => Milliseconds;
        public override long TimestampFrequency => 1000;
    }

    [Fact]
    public async Task CacheIsBoundedAndAccessDoesNotExtendFreshness()
    {
        var clock = new Clock();
        var cache = new ModFeedCache<string>(clock);
        int queries = 0;
        Task<string> Read(int key) => cache.ReadAsync(key.ToString(), () => Task.FromResult((++queries).ToString()), default);
        for (int i = 0; i < 15; i++, clock.Milliseconds++)
            await Read(i);
        Assert.Equal("1", await Read(0));
        await Read(15);
        Assert.Equal("17", await Read(1));
        clock.Milliseconds = 900000;
        Assert.Equal("18", await Read(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateResponseCannotOverwriteANewerPageOrRecreateAClearedEntry(bool clear)
    {
        var cache = new ModFeedCache<string>();
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cache.ReadAsync("key", () => late.Task, default);
        if (clear)
            cache.Clear();
        else
            await cache.ReadAsync("key", () => Task.FromResult("新"), default);
        late.SetResult("旧");
        Assert.Equal("旧", await pending);
        var actual = await cache.ReadAsync("key", () => Task.FromResult("再取"), default);
        Assert.Equal(clear ? "再取" : "新", actual);
    }

    [Fact]
    public async Task LateFailureCannotReplaceALaterSuccessfulLegacyResult()
    {
        var published = new List<(string Result, Exception? Error)>();
        var state = new ModFeedState<string>((page, error) => published.Add((page, error)));
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = state.RefreshAsync(() => pending.Task);
        await state.RefreshAsync(() => Task.FromResult("新"));
        pending.SetException(new HttpRequestException());
        await earlier;
        var result = Assert.Single(published);
        Assert.Equal("新", result.Result);
        Assert.Null(result.Error);
    }
}
