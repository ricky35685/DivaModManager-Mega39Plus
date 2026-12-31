using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongPackSessionRepairTests
{
    private static LibraryPack Target(PackWorkspace temp, bool linked = false)
    {
        var path = temp.CreatePack(Path.Combine("Mods", "My folder"), "1.0", 9201, 9202);
        if (linked)
            File.WriteAllText(Path.Combine(path, "mod.json"), "{\"homepage\":\"https://divamodarchive.com/post/24\"}");
        var target = new LibraryPack(path, "Example", "1.0", "", true, 1);
        foreach (var pv in new[] { 9201, 9202 })
            target.Songs.Add(new LibrarySong(new SongEntry
            {
                PvId = pv, SongName = "Test", AudioReference = $"rom/sound/song/pv_{pv}.ogg"
            }, target));
        return target;
    }

    private static SongPackStore Cache(PackWorkspace temp)
    {
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(new PackCatalog
        {
            Releases = new()
            {
                [7] = new SongPackRelease { Id = 7, Title = "Other", Updated = 1000 },
                [-24] = new SongPackRelease
                {
                    Id = -24, Title = "Renamed", Updated = 1000,
                    Sources = new[] { new PackSource("Cached", "https://drive.google.com/drive/folders/abc321") }
                }
            }
        });
        store.Save(new PackPvIndex(DateTimeOffset.UtcNow.AddDays(-2), new() { [-24] = new[] { 9201, 9202 } }));
        return store;
    }

    private static SongPackSession Session(PackWorkspace temp, SongPackStore store, HttpClient http) =>
        new(temp.Mods, store, new SongPackClient(http), new DivaPackClient(http));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalSearchScansAndUsesExpiredMetadataWithoutRequestsOrWrites(bool linked)
    {
        using var temp = new PackWorkspace();
        var target = Target(temp, linked);
        var store = Cache(temp);
        if (linked)
            store.Save(new PackPreferences());
        var server = new Metadata();
        using var http = new HttpClient(server);
        var session = Session(temp, store, http);
        var changes = 0;
        session.Changed += () => changes++;
        (string, DateTime)[] Files() => Directory.EnumerateFiles(temp.Root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path).Select(path => (path, File.GetLastWriteTimeUtc(path))).ToArray();
        var before = Files();
        var result = Assert.Single(await session.FindRepairsAsync(target, false, server, default));
        Assert.Equal(linked, result.Linked);
        Assert.Equal("Cached", result.Source.Label);
        Assert.Contains("PV 重合 2 / 2", result.Evidence);
        Assert.Empty(server.Requests);
        Assert.Equal(0, changes);
        Assert.Empty(session.Preferences.Items);
        Assert.Equal(before, Files());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineSearchRefreshesOldPostsAndCachesMetadataWithoutOptingIntoTracking(bool linked)
    {
        using var temp = new PackWorkspace();
        var target = Target(temp, linked);
        var store = Cache(temp);
        var server = new Metadata();
        using var http = new HttpClient(server);
        var session = Session(temp, store, http);
        foreach (var _ in Enumerable.Range(1, 2))
        {
            var result = Assert.Single(await session.FindRepairsAsync(target, true, server, default));
            Assert.Equal(linked, result.Linked);
            Assert.Equal("Bundle.zip", result.Source.FileName);
            Assert.Contains("PV 重合 2 / 2", result.Evidence);
            Assert.True(String.IsNullOrEmpty(session.Warning));
        }
        Assert.Single(server.Requests.Where(url => url == PackPvIndex.Address));
        Assert.Equal(2, server.Requests.Count(url => url.Contains("/Multi?")));
        Assert.DoesNotContain(server.Requests, url => url.Contains("_sOrderBy=_tsDateUpdated"));
        Assert.Contains(server.Messages, message => message.Contains("PV 登记表"));
        Assert.Equal("Refreshed", store.ReadCatalog().Releases[7].Title);
        Assert.True(store.ReadPvIndex().Fetched > DateTimeOffset.UtcNow.AddHours(-1));
        Assert.False(store.IsEnabled);
        Assert.Empty(session.Preferences.Items);
        var restarted = Session(temp, store, http);
        var count = server.Requests.Count;
        Assert.Single(await restarted.FindRepairsAsync(target, false, server, default));
        Assert.Equal(count, server.Requests.Count);
    }

    [Fact]
    public async Task FailedProvidersKeepCachedSuggestionsAndReportAllWarnings()
    {
        using var temp = new PackWorkspace();
        var target = Target(temp);
        var store = Cache(temp);
        var server = new Metadata { Offline = true };
        using var http = new HttpClient(server);
        var session = Session(temp, store, http);
        var result = Assert.Single(await session.FindRepairsAsync(target, true, server, default));
        Assert.Equal("Cached", result.Source.Label);
        Assert.Contains("曲包目录", session.Warning);
        Assert.Contains("Diva 云盘", session.Warning);
        Assert.Contains("PV 登记表", session.Warning);
        Assert.Contains(session.Warning, server.Messages);
        Assert.True(store.ReadPvIndex().Fetched < DateTimeOffset.UtcNow.AddDays(-1));
        Assert.False(store.IsEnabled);
    }

    [Fact]
    public async Task LocalSearchAndCancellingOnlineWaitLeaveStartupRunning()
    {
        using var temp = new PackWorkspace();
        var target = Target(temp);
        var server = new Metadata { Block = _ => true };
        using var http = new HttpClient(server);
        var session = Session(temp, Cache(temp), http);
        var startup = session.RefreshAsync(scan: false);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        try
        {
            var waiting = session.FindRepairsAsync(target, true, server, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Single(await session.FindRepairsAsync(target, false, server, default).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(session.Refreshing);
        }
        finally
        {
            server.Resume.TrySetResult();
            await startup;
        }
        Assert.DoesNotContain(server.Requests, url => url == PackPvIndex.Address);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineSearchJoinsFullScanButCompletesAnIncrementalScan(bool full)
    {
        using var temp = new PackWorkspace();
        var target = Target(temp);
        var server = new Metadata { Block = _ => true };
        using var http = new HttpClient(server);
        var session = Session(temp, Cache(temp), http);
        var startup = session.RefreshAsync(full);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var searching = session.FindRepairsAsync(target, true, server, default);
        server.Resume.TrySetResult();
        await startup;
        Assert.Single(await searching);
        Assert.Single(server.Requests.Where(url => url.Contains("/Multi?")));
        Assert.Equal(full ? 1 : 2, server.Requests.Count(url => url.Contains("posts?")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancellationStopsOwnedMetadataRequests(bool duringPv)
    {
        using var temp = new PackWorkspace();
        var target = Target(temp);
        var store = new SongPackStore(temp.Mods, temp.Root);
        var server = new Metadata { Block = uri => !duringPv || uri.AbsoluteUri == PackPvIndex.Address };
        using var http = new HttpClient(server);
        var session = Session(temp, store, http);
        using var cancel = new CancellationTokenSource();
        var searching = session.FindRepairsAsync(target, true, server, cancel.Token);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => searching.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(session.Refreshing);
        Assert.False(store.IsEnabled);
        Assert.Null(store.ReadPvIndex());
        Assert.Equal(duringPv, File.Exists(store.CatalogPath));
    }

    private sealed class Metadata : HttpMessageHandler, IProgress<string>
    {
        internal bool Offline { get; init; }
        internal Func<Uri, bool>? Block { get; init; }
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Requests = new();
        internal readonly ConcurrentQueue<string> Messages = new();
        public void Report(string value) => Messages.Enqueue(value);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue(uri.AbsoluteUri);
            if (Block?.Invoke(uri) == true)
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(token);
            }
            if (Offline)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var payload = uri.AbsolutePath switch
            {
                "/apiv6/Mod/ByCategory" => "[{\"_idRow\":7,\"_tsDateAdded\":1,\"_tsDateUpdated\":1000}]",
                "/apiv11/Mod/Multi" => JsonSerializer.Serialize(new[] { new
                {
                    _idRow = 7, _tsDateAdded = 1, _tsDateUpdated = 1000, _sName = "Refreshed",
                    _aGame = new { _idRow = SongPackRelease.GameId }, _aCategory = new { _idRow = SongPackRelease.CategoryId }
                } }),
                "/api/v1/posts" => JsonSerializer.Serialize(new[] { new
                {
                    id = 24, name = "Renamed", post_type = "Song", time = "2025-01-01T00:00:00Z",
                    files = new[] { "https://divamodarchive.com/api/v1/posts/24/download/0" },
                    file_names = new[] { "Bundle.zip" }, file_sizes = new[] { 1500000 }
                } }),
                "/pv_spreadsheet" => "<table><tr><td>9201<td>One<td>Name<td><a href=/post/24>Pack</a>" +
                    "<tr><td>9202<td>Two<td>Name<td><a href=/post/24>Pack</a></table>",
                _ => throw new InvalidOperationException("Unexpected non-metadata URL " + uri)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }
    }
}
