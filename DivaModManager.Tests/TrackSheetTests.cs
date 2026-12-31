using System.Net;
using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class TrackSheetTests
{
    private const string Document = "https://docs.google.com/spreadsheets/d/Abcdefghijk_LMNOpqr-12345678";
    private const string Short = "https://bit.ly/exampleSongTable";
    private const string Query = Document + "/gviz/tq?tqx=out:csv&headers=0&range=A1:L1001";
    private const string Table = """"
        "","English Name","Japanese Name","Main Track Vocalist(s)","Covers"
        "9010","Moon, ""Night""","月の夜","月子","With
        Two Lines"
        "9011","Snow","雪","A / B",""
        "","English Name","Japanese Name","Main Track Vocalist(s)","Covers"
        "9020","Sequel","続編","Other",""
        """";

    private sealed class Network(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> request)
        : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            Assert.Null(message.Headers.Authorization);
            Assert.False(message.Headers.Contains("Cookie"));
            return request(message, token);
        }
    }

    private static Task<HttpResponseMessage> TableResponse(string text, string type = "text/csv") =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(text, Encoding.UTF8, type) });

    private static Task<HttpResponseMessage> Redirect(string address)
    {
        var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
        response.Headers.Location = new Uri(address);
        return Task.FromResult(response);
    }

    [Fact]
    public void RecognizesAnAuthorLabelAndKeepsOnlyTheDocumentAndTab()
    {
        Assert.Equal(Document + "?gid=52", TrackSheetClient.Find("[Song list](" + Document + "/edit?usp=sharing#gid=52)"));
        Assert.Equal(Short, TrackSheetClient.Find($"Song List (2): <a href='{Short}'>New Google Sheet</a>"));
        Assert.Equal(Document, TrackSheetClient.Find("曲目表 " + Document + "/edit?x=1"));
        Assert.Null(TrackSheetClient.Find("Download the pack from " + Document));
        Assert.Null(TrackSheetClient.Find("Song List " + Short));
        Assert.Null(TrackSheetClient.Find($"Song List <a href='{Short}'>Download</a> <b>Google Sheets</b>"));
        Assert.Null(TrackSheetClient.Find("Song List " + Document + " " + Document + "B"));
    }

    [Fact]
    public void QuotedNamesAndWrappedCellsKeepTheirRowAndTheNextTableIsExcluded()
    {
        var rows = TrackSheetClient.Parse(Table, default);
        Assert.Equal([9010, 9011], rows.Select(x => x.Pv));
        Assert.Equal(["Moon, \"Night\"", "月の夜"], rows[0].Titles);
        Assert.Equal("月子", rows[0].Artist);
        Assert.Empty(rows[1].Artist);
    }

    [Fact]
    public void UsesANumberedTitleAfterTheBannerAndMergesTranslationsWithThePost()
    {
        var rows = TrackSheetClient.Parse("""
            Festival Songs,,,,,
            PV_ID,Num,Song Name (EN | JPN),Artist(s) | Producer(s)
            pv_9902,1,Flower | はな,Kiki
            pv_9902,2,Wrong Song,Someone
            pv_9903,3,Blue,Other
            """, default);
        var post = new SongPackRelease { Id = 5, Title = "Festival Song Pack", Description = "Song List:\n- Flower" };
        var songs = PublishedSong.From(post, null, null, rows);
        Assert.Equal([9902, 9903], songs.Select(t => t.Pv));
        Assert.Equal(["はな", "Flower"], songs[0].Names);
        Assert.Equal("Kiki", songs[0].Artist);
        Assert.Equal("作者公开表格", songs[0].Source);
    }

    [Theory]
    [InlineData("Order,Song Name\n1000,Not numbered by PV")]
    [InlineData("PV,Description\n1000,Not a title")]
    [InlineData("歌名,PV编号\n未知,abc")]
    [InlineData("PV,Song Name\n500,\"Unclosed")]
    [InlineData("PV,Song\n10,")]
    public void RejectsOtherTablesAndMalformedRows(string text) =>
        Assert.Empty(TrackSheetClient.Parse(text, default));

    [Theory]
    [InlineData("https://docs.google.com.other.example/spreadsheets/d/Abcdefghijk_LMNOpqr-12345678")]
    [InlineData("http://docs.google.com/spreadsheets/d/Abcdefghijk_LMNOpqr-12345678")]
    [InlineData("https://docs.google.com/spreadsheets/d/Abcdefghijk_LMNOpqr-12345678/export")]
    [InlineData("https://bit.ly@example.org/other")]
    [InlineData("https://bit.ly/example?tracking=1")]
    [InlineData("file:///C:/song.csv")]
    public async Task NoOtherAddressIsOpened(string address)
    {
        using var handler = new Network((_, _) => throw new Exception("Unexpected request"));
        using var http = new HttpClient(handler);
        var sheets = new TrackSheetClient(http);
        Assert.Empty(await sheets.ReadAsync(address, default));
        Assert.Equal(0, handler.Count);
    }

    [Theory]
    [InlineData("https://drive.google.com/file/d/abcdefghijk/view")]
    [InlineData("https://example.org/archive.7z")]
    [InlineData("https://bit.ly/another")]
    [InlineData("https://accounts.google.com/")]
    public async Task NeverFollowsASecondShortLinkLoginOrDownload(string target)
    {
        using var handler = new Network((r, _) =>
        {
            Assert.Equal(HttpMethod.Head, r.Method);
            Assert.Equal(Short, r.RequestUri!.AbsoluteUri);
            return Redirect(target);
        });
        using var http = new HttpClient(handler);
        Assert.Empty(await new TrackSheetClient(http).ReadAsync(Short, default));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task OnlyRequestsBoundedCsvAndSkipsLoginResponses()
    {
        using var handler = new Network((r, _) =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal(Query + "&gid=55", r.RequestUri!.OriginalString);
            return TableResponse(Table, "text/html");
        });
        using var http = new HttpClient(handler);
        Assert.Empty(await new TrackSheetClient(http).ReadAsync(Document + "/edit?foo=1#gid=55", default));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task PreviewReadsOnlyTheLinkedTableOnDemandAndDoesNotMakeAnInstallRecord()
    {
        using var temp = new PackWorkspace();
        var store = new SongPackStore(temp.Mods, temp.Root);
        var catalog = store.ReadCatalog();
        var post = new SongPackRelease { Id = 87, Title = "Quiet Song Pack", TrackSheet = Short };
        var stamp = post.Stamp;
        Assert.Equal(stamp, (post with { TrackSheet = null }).Stamp);
        catalog.Releases.Add(post.Id, post);
        store.Save(catalog);
        store.Save(new PackPvIndex(DateTimeOffset.UtcNow, new() { [-52] = [4234] })
        {
            BananaHints = new() { [2] = [3210] },
            Titles = new() { [2] = new() { [3210] = ["Other"] } }
        });
        using var handler = new Network((r, _) =>
        {
            if (r.Method == HttpMethod.Head && r.RequestUri!.AbsoluteUri == Short)
                return Redirect(Document + "/edit?gid=9&usp=sharing");
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal(Query + "&gid=9", r.RequestUri!.OriginalString);
            return TableResponse(Table);
        });
        using var http = new HttpClient(handler);
        var session = new SongPackSession(temp.Mods, store, new SongPackClient(http), new DivaPackClient(http))
            { TrackSheets = new TrackSheetClient(http) };
        var row = Assert.Single(session.Rows);
        Assert.Equal(0, handler.Count);
        for (int pass = 0; pass < 2; pass++)
        {
            using var tracks = await session.PublicPlaylistAsync(row, default);
            Assert.Equal([9010, 9011], tracks.Tracks.Select(x => x.Id));
            Assert.All(tracks.Tracks, t => Assert.True(t.Online));
        }
        Assert.Equal(2, handler.Count);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        Assert.Empty(row.Preference.History);
        Assert.Null(row.Preference.Pending);
        Assert.False(store.IsEnabled);
    }

    [Fact]
    public async Task OfflinePvDirectoryDoesNotDelayEverySubsequentClick()
    {
        using var temp = new PackWorkspace();
        var store = new SongPackStore(temp.Mods, temp.Root);
        var catalog = store.ReadCatalog();
        catalog.Releases.Add(83, new SongPackRelease { Id = 83, Title = "ひかり" });
        store.Save(catalog);
        using var handler = new Network((request, _) =>
        {
            Assert.Equal(PackPvIndex.Address, request.RequestUri!.AbsoluteUri);
            throw new HttpRequestException("offline");
        });
        using var http = new HttpClient(handler);
        var session = new SongPackSession(temp.Mods, store, new SongPackClient(http), new DivaPackClient(http));
        var row = Assert.Single(session.Rows);
        for (var pass = 0; pass < 2; pass++)
        {
            using var playlist = await session.PublicPlaylistAsync(row, default);
            Assert.Equal("ひかり", Assert.Single(playlist.Tracks).Title);
        }
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task CancellationDiscardsAnAlreadyReturningTableWithoutCaching()
    {
        using var stop = new CancellationTokenSource();
        using var handler = new Network((r, _) =>
        {
            stop.Cancel();
            return TableResponse(Table);
        });
        using var http = new HttpClient(handler);
        var client = new TrackSheetClient(http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(Document, stop.Token));
        Assert.Equal(2, (await client.ReadAsync(Document, default)).Length);
        Assert.Equal(2, handler.Count);
    }
}
