using System.Net;
using System.Text;
using System.Web;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class CloudSongCatalogTests
{
    private static PublishedSong Song(string name, string artist = "") => new(91010, [name], artist, "作者公布");
    private static CloudRecording Match(long id, string name, string artist) => new(id, name, [artist], []);

    private sealed class Metadata(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> get) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        public List<string> AliasQueries { get; } = [];
        public string AliasJson { get; init; } = """{"items":[]}""";
        public string AppleJson { get; init; } = """{"resultCount":0,"results":[]}""";
        public string DeezerJson { get; init; } = """{"data":[]}""";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            var address = request.RequestUri!;
            if (address.IdnHost == "vocadb.net")
            {
                Assert.Equal("https://vocadb.net/api/songs", address.GetLeftPart(UriPartial.Path));
                Assert.Contains("DivaModManager", request.Headers.UserAgent.ToString());
                var fields = HttpUtility.ParseQueryString(address.Query);
                Assert.Equal("Names,Artists", fields["fields"]);
                Assert.Equal("Exact", fields["nameMatchMode"]);
                AliasQueries.Add(fields["query"]!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AliasJson) });
            }
            if (address.IdnHost == "itunes.apple.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AppleJson) });
            if (address.IdnHost == "api.deezer.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(DeezerJson) });
            Assert.Equal("https://music.163.com/api/cloudsearch/pc", address.GetLeftPart(UriPartial.Path));
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Empty(address.Fragment);
            var args = HttpUtility.ParseQueryString(address.Query);
            Assert.Equal(4, args.Count);
            Assert.Equal("1", args["type"]);
            Assert.Equal("0", args["offset"]);
            Assert.Equal("20", args["limit"]);
            Queries.Add(args["s"]!);
            return get(request, token);
        }
    }

    private static Task<HttpResponseMessage> Json(string records) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"code\":200,\"result\":{\"songs\":" + records + "}}",
                Encoding.UTF8, "application/json")
        });

    [Fact]
    public async Task UsesOnlyTheNameAndArtistAndPassesANumericSongIdToTheClient()
    {
        using var metadata = new Metadata((_, _) => Json("""
            [
              {"id":1,"name":"另一首","artists":[{"name":"初音ミク"}]},
              {"id":2,"name":"晨光 & 星屑 (live)","artists":[{"name":"作曲甲"}]},
              {"id":"3&command=other","name":"晨光 & 星屑"},
              {"id":3539999987,"name":"晨光 & 星屑 (feat. 初音ミク)","artists":[{"name":"作曲甲"},{"name":"初音ミク"}],"url":"file:///ignored"}
            ]
            """));
        using var http = new HttpClient(metadata);
        var sent = new List<string>();
        var player = new CloudSongPlayer(new CloudSongCatalog(http), () => true, sent.Add);
        var found = await player.Catalog.MatchAsync(Song("晨光 & 星屑", "作曲甲"), default);
        Assert.Empty(sent);
        player.Play(Assert.Single(found));
        Assert.Equal("晨光 & 星屑 作曲甲", Assert.Single(metadata.Queries));
        Assert.Empty(metadata.AliasQueries);
        var command = Assert.Single(sent);
        Assert.StartsWith("orpheus://", command);
        Assert.Equal("""{"type":"song","id":3539999987,"cmd":"play"}""",
            Encoding.UTF8.GetString(Convert.FromBase64String(command["orpheus://".Length..])));
    }

    [Fact]
    public async Task ReadsCloudSearchAliasAndPopularityFields()
    {
        using var metadata = new Metadata((_, _) => Json("""
            [{"id":99,"name":"愛言葉","alia":["Ai Kotoba"],"pop":25,"ar":[{"name":"DECO*27"}]}]
            """));
        using var http = new HttpClient(metadata);
        var result = await new CloudSongCatalog(http).MatchAsync(Song("Ai Kotoba 5"), default);
        Assert.Equal(99, Assert.Single(result).Id);
    }

    [Fact]
    public async Task UsesAnApplePreviewWhenNeteaseHasNoTrustedMatch()
    {
        using var metadata = new Metadata((_, _) => Json("[]"))
        {
            AppleJson = """
            {"resultCount":1,"results":[
              {"trackId":501,"trackName":"试听曲","artistName":"示例作者",
               "previewUrl":"https://audio-ssl.itunes.apple.com/itunes-assets/AudioPreview123.m4a",
               "artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/example/100x100bb.jpg",
               "trackViewUrl":"https://music.apple.com/us/album/example"}
            ]}
            """
        };
        using var http = new HttpClient(metadata);
        var result = await new CloudSongCatalog(http).MatchAsync(Song("试听曲"), default);
        var recording = Assert.Single(result);
        Assert.Equal("Apple Music 试听", recording.Provider);
        Assert.Equal(501, recording.Id);
        Assert.NotNull(recording.PreviewUrl);
        Assert.Equal("audio-ssl.itunes.apple.com", recording.PreviewUrl.Host);
    }

    [Fact]
    public async Task ResolvesANameVariantThroughVocaDbBeforeGivingUp()
    {
        using var metadata = new Metadata((request, _) =>
            HttpUtility.ParseQueryString(request.RequestUri!.Query)["s"] == "脳内革命ガール MARETU"
                ? Json("""[{"id":100,"name":"脳内革命ガール","ar":[{"name":"MARETU"},{"name":"初音ミク"}]}]""")
                : Json("[]"))
        {
            AliasJson = """
            {"items":[
              {"name":"脳内革命ガール","songType":"Original","names":[{"value":"Brain revolution girl"}],"artists":[{"categories":"Producer","name":"MARETU"}]}
            ]}
            """
        };
        using var http = new HttpClient(metadata);
        var song = new PublishedSong(0, ["Brain revolution girl Sekai ver"], "", "登记");
        var result = await new CloudSongCatalog(http).MatchAsync(song, default);
        Assert.Equal(100, Assert.Single(result).Id);
        Assert.Contains("Brain revolution girl", metadata.AliasQueries);
    }

    [Fact]
    public async Task TriesAnAlternativeTitleWithoutFollowingUrlsOrAcceptingPartialNames()
    {
        var count = 0;
        using var metadata = new Metadata((_, _) => ++count == 1
            ? Json("""[{"id":1,"name":"星の窓 remix","artists":[{"name":"初音ミク"}]}]""")
            : Json("""[{"id":2,"name":"Star Window","ar":[{"name":"初音ミク"}]}]"""));
        using var http = new HttpClient(metadata);
        var result = await new CloudSongCatalog(http).MatchAsync(new(0, ["星の窓", "Star Window"], "", "登记"), default);
        Assert.Equal(2, Assert.Single(result).Id);
        Assert.Equal(["星の窓", "Star Window"], metadata.Queries);
    }

    [Fact]
    public async Task ResolvesTheOriginalNameByCreditAndRetriesWithoutManualSearch()
    {
        using var metadata = new Metadata((request, _) =>
            HttpUtility.ParseQueryString(request.RequestUri!.Query)["s"] == "流れ星 星海"
                ? Json("""[{"id":1234,"name":"流れ星 (feat. 初音ミク)","artists":[{"name":"星海"},{"name":"初音ミク"}]}]""")
                : Json("[]"))
        {
            AliasJson = """
            {"items":[
              {"name":"違う","songType":"Original","names":[{"value":"Nagareboshi"}],"artists":[{"categories":"Producer","name":"他人"}]},
              {"name":"流れ星","songType":"Original","names":[{"value":"Nagareboshi"}],"artists":[{"categories":"Producer","name":"星海"}]}
            ]}
            """
        };
        using var http = new HttpClient(metadata);
        var catalog = new CloudSongCatalog(http);
        var match = await catalog.MatchAsync(Song("Nagareboshi", "星海"), default);
        Assert.Equal(1234, Assert.Single(match).Id);
        Assert.Equal("Nagareboshi", Assert.Single(metadata.AliasQueries));
        Assert.Equal("流れ星 星海", metadata.Queries.Last());
        var ambiguous = await catalog.MatchAsync(Song("Nagareboshi"), default);
        Assert.Empty(ambiguous);
        Assert.Equal(2, metadata.AliasQueries.Count);
        Assert.Single(metadata.Queries, q => q == "流れ星 星海");
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"items":[{"name":"A","songType":"Original","names":[{"value":"Wrong"}]}]}""")]
    [InlineData("""{"items":[{"name":"A","songType":"Cover","names":[{"value":"Original"}]}]}""")]
    [InlineData("""{"totalCount":20,"items":[{"name":"A","songType":"Original","names":[{"value":"Original"}]}]}""")]
    public async Task UnreliableAliasMetadataDoesNotTriggerANewRecordingLookup(string aliases)
    {
        using var metadata = new Metadata((_, _) => Json("[]")) { AliasJson = aliases };
        using var http = new HttpClient(metadata);
        Assert.Empty(await new CloudSongCatalog(http).MatchAsync(Song("Original"), default));
        Assert.Single(metadata.AliasQueries);
        Assert.Equal(2, metadata.Queries.Count);
    }

    [Fact]
    public void FavorsVoiceAndCorrectArtistOverSearchOrder()
    {
        CloudRecording[] records =
        [
            Match(1, "星の旅", "同名乐队"), Match(2, "星の旅 (feat. 初音ミク)", "初音ミク"),
            Match(3, "星の旅", "创作者"), Match(4, "星の旅 - instrumental", "初音ミク")
        ];
        Assert.Equal(2, Assert.Single(CloudSongCatalog.Rank(Song("星の旅"), records)).Id);
        Assert.Equal(3, Assert.Single(CloudSongCatalog.Rank(Song("星の旅", "创作者"), records)).Id);
        Assert.Empty(CloudSongCatalog.Rank(Song("星の旅", "不同的作者"), records));
        Assert.Empty(CloudSongCatalog.Rank(Song("星の旅"), [records[0], records[2]]));
        Assert.Empty(CloudSongCatalog.Rank(Song("A"), [Match(1, "A", "陌生歌手")]));
    }

    [Theory]
    [InlineData("星の旅 (Remix)")]
    [InlineData("星の旅 - Off Vocal")]
    [InlineData("星之旅（伴奏）")]
    [InlineData("星の旅 - Cover")]
    public void AliasOfTheOriginalDoesNotMatchADifferentArrangement(string title)
    {
        var track = new CloudRecording(5, title, ["初音ミク"], ["星之旅"]);
        Assert.Empty(CloudSongCatalog.Rank(Song("星之旅"), [track]));
        Assert.Equal(5, Assert.Single(CloudSongCatalog.Rank(Song(title), [track])).Id);
    }

    [Fact]
    public void AnUnlabelledArtistFirstPostCanMatchOnlyWhenBothFieldsAgree()
    {
        var page = new SongPackRelease { Id = 27, Title = "Luna - Midnight" };
        var song = Assert.Single(PublishedSong.From(page, null));
        CloudRecording[] records =
        [
            Match(1, "Midnight", "Laura"), Match(2, "Midnight", "Luna"), Match(3, "Dawn", "Luna")
        ];
        Assert.Equal(2, Assert.Single(CloudSongCatalog.Rank(song, records)).Id);
        var labelled = Assert.Single(PublishedSong.From(page with { Title = "Luna by Midnight" }, null));
        Assert.Empty(CloudSongCatalog.Rank(labelled, records));
        var credited = Assert.Single(PublishedSong.From(page with { Description = "Music: Midnight" }, null));
        Assert.Empty(CloudSongCatalog.Rank(credited, records));
    }

    [Fact]
    public void RecognizesAlternativeNamesAndDeduplicatesVersionsBySongId()
    {
        CloudRecording[] records =
        [
            new(5, "星の旅", ["初音ミク"], ["星之旅"]), new(5, "星の旅", ["初音ミク"], ["星之旅"]),
            new(6, "星ノ旅", ["初音ミク"], ["星之旅"]), new(7, "其他", ["其他"], ["星之旅"])
        ];
        Assert.Equal([5L, 6L], CloudSongCatalog.Rank(Song("星之旅"), records).Select(s => s.Id));
    }

    [Fact]
    public void MatchesArrangementSuffixesAndAliasesWithoutTreatingShortTitlesAsFuzzy()
    {
        var records = new[]
        {
            Match(10, "化けの花 (Bake no hana)", "KAITO"),
            new CloudRecording(11, "愛言葉", ["DECO*27"], ["Ai Kotoba"], 25),
            Match(12, "A", "陌生歌手")
        };
        Assert.Equal(10, Assert.Single(CloudSongCatalog.Rank(Song("Bake no Hana Remix"), records)).Id);
        Assert.Equal(11, Assert.Single(CloudSongCatalog.Rank(Song("Ai Kotoba 5"), records)).Id);
        Assert.Empty(CloudSongCatalog.Rank(Song("A"), [records[2]]));
    }

    [Fact]
    public void SplitsMultiplePublishedCreditsBeforeComparingArtists()
    {
        var song = Song("BRAIN", "Ado and Kanaria");
        var records = new[] { Match(13, "BRAIN", "Kanaria") };
        Assert.Equal(13, Assert.Single(CloudSongCatalog.Rank(song, records)).Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(9007199254740992)]
    public void RejectsInvalidCatalogueIds(long id) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudSongPlayer.Command(id));

    [Fact]
    public async Task EmptyRecordsAndInvalidEntriesNeverTriggerPlayback()
    {
        using var metadata = new Metadata((_, _) => Json("""
            [null,{},{"id":1,"name":"空白","status":-1},{"id":0,"name":"空白"},{"id":1,"name":["空白"]}]
            """));
        using var http = new HttpClient(metadata);
        Assert.Empty(await new CloudSongCatalog(http).MatchAsync(Song("空白"), default));
        Assert.Equal(["空白", "空白 初音ミク"], metadata.Queries);
    }

    [Fact]
    public async Task UserCancellationStopsTheLookupWithoutAnAlternateQuery()
    {
        using var cts = new CancellationTokenSource();
        using var metadata = new Metadata((_, _) =>
        {
            cts.Cancel();
            return Json("""[{"id":70,"name":"取消操作"}]""");
        });
        using var http = new HttpClient(metadata);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CloudSongCatalog(http).MatchAsync(Song("取消操作"), cts.Token));
        Assert.Single(metadata.Queries);
    }

    [Theory]
    [InlineData(302, "")]
    [InlineData(429, "")]
    [InlineData(200, "{}")]
    [InlineData(200, "<html>sign in</html>")]
    [InlineData(200, """{"code":500,"result":{}}""")]
    public async Task ErrorsStayInThePlayerAndDontRetryOrExposeTheRequest(int code, string content)
    {
        using var metadata = new Metadata((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)
        {
            Content = new StringContent(content)
        }));
        using var http = new HttpClient(metadata);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CloudSongCatalog(http).MatchAsync(Song("标题甲"), default));
        Assert.Contains(code == 429 ? "网易云" : "在线曲目", error.Message);
        Assert.DoesNotContain("标题甲", error.Message);
        if (code == 429)
            Assert.Equal(2, metadata.Queries.Count);
        else
            Assert.Single(metadata.Queries);
    }

    [Fact]
    public async Task RetriesNeteaseJsonRateLimitOnceAndThenRanksTheResult()
    {
        var calls = 0;
        using var metadata = new Metadata((_, _) => ++calls == 1
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":405,"msg":"操作频繁"}""")
            })
            : Json("""[{"id":77,"name":"标题甲","artists":[{"name":"初音ミク"}]}]"""));
        using var http = new HttpClient(metadata);
        var result = await new CloudSongCatalog(http).MatchAsync(Song("标题甲"), default);
        Assert.Equal(77, Assert.Single(result).Id);
        Assert.Equal(2, metadata.Queries.Count);
    }

    [Fact]
    public async Task GivesTheRateLimitMessageAfterTheAutomaticRetryIsUsed()
    {
        using var metadata = new Metadata((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"code":405,"msg":"操作频繁"}""")
        }));
        using var http = new HttpClient(metadata);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CloudSongCatalog(http).MatchAsync(Song("标题乙"), default));
        Assert.Contains("过于频繁", error.Message);
        Assert.Equal(2, metadata.Queries.Count);
    }

    [Fact]
    public void NoAssociatedPlayerDoesNotLaunchAnythingOrFallBackToTheBrowser()
    {
        var sent = new List<string>();
        var player = new CloudSongPlayer(connected: () => false, launch: sent.Add);
        Assert.Throws<InvalidDataException>(() => player.Play(Match(1, "示例", "样例")));
        Assert.Empty(sent);
        var failed = new CloudSongPlayer(connected: () => true, launch: _ => throw new InvalidOperationException("private"));
        Assert.DoesNotContain("private", Assert.Throws<InvalidDataException>(() => failed.Play(Match(1, "示例", "样例"))).Message);
    }

    [Fact]
    public void PreviewRecordingUsesTheApplicationPlayerWithoutRequiringNetease()
    {
        var played = new List<Uri>();
        var player = new CloudSongPlayer(preview: played.Add, connected: () => false);
        var recording = new CloudRecording(7, "试听", ["作者"], [], PreviewUrl:
            new Uri("https://audio-ssl.itunes.apple.com/itunes-assets/AudioPreview123.m4a"));
        player.Play(recording);
        Assert.Equal(recording.PreviewUrl, Assert.Single(played));
    }

    [Theory]
    [InlineData("https://audio-ssl.itunes.apple.com/preview.m4a", true)]
    [InlineData("https://cdnt-preview.dzcdn.net/preview.mp3", true)]
    [InlineData("https://example.org/preview.mp3", false)]
    [InlineData("http://audio-ssl.itunes.apple.com/preview.m4a", false)]
    public void OnlyKnownPreviewHostsAreAccepted(string address, bool expected) =>
        Assert.Equal(expected, OnlinePreviewPlayer.IsAllowedPreview(new Uri(address)));
}
