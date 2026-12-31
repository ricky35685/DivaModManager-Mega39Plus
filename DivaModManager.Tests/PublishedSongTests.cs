using System.Net;
using System.Text.Json;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PublishedSongTests
{
    private static readonly SongPackRelease Collection = new() { Id = 41, Title = "Moon Song Pack", Author = "Pack Author" };

    private static PackPvIndex Index() => new(DateTimeOffset.UtcNow, new() { [-73] = [8080, 8081] })
    {
        BananaHints = new() { [41] = [8080, 8081, 8082] },
        Titles = new()
        {
            [-73] = new() { [8080] = ["Star", "ほし"], [8081] = ["Another Star"] },
            [41] = new() { [8080] = ["Star"], [8081] = ["Unrelated"], [8082] = ["Third / みっつ"] },
            [42] = new() { [8272] = ["Another release"] }
        }
    };

    [Fact]
    public void BothSitesCombineByPVWithoutUsingAConflictingReferenceOrThePackAuthor()
    {
        var page = Collection with { MirrorId = -73 };
        var songs = PublishedSong.From(page, Index());
        Assert.Equal([8080, 8081, 8082], songs.Select(x => x.Pv));
        Assert.Equal(["ほし", "Star"], songs[0].Names);
        Assert.Equal(["Another Star"], songs[1].Names);
        Assert.Equal(["みっつ", "Third"], songs[2].Names);
        Assert.All(songs, song => Assert.Empty(song.Artist));
        Assert.Equal(songs.Select(x => x.Name), PublishedSong.From(page with { Id = -73, MirrorId = 41 }, Index()).Select(x => x.Name));
    }

    [Fact]
    public void SeparatePvsWithSameTitleAreNotCollapsed()
    {
        var sheet = Index();
        sheet.Titles![41][8083] = ["Star"];
        Assert.Equal(2, PublishedSong.From(Collection, sheet).Count(s => s.Name == "Star"));
    }

    [Theory]
    [InlineData("月の色 (Moonlight)", "月の色", "Moonlight")]
    [InlineData("Moonlight | 月の色", "月の色", "Moonlight")]
    [InlineData("光 / ひかり", "ひかり", "光")]
    [InlineData("ひかり/ Light", "ひかり", "Light")]
    [InlineData("D/N/A", "D/N/A", "")]
    [InlineData("w/o U", "w/o U", "")]
    [InlineData("Mint (Acoustic)", "Mint (Acoustic)", "")]
    [InlineData("Mint (★8.5)", "Mint", "")]
    public void ReadsSingleTrackTitles(string pageName, string name, string other)
    {
        var song = Assert.Single(PublishedSong.From(Collection with { Title = pageName }, null));
        Assert.Equal(name, song.Name);
        Assert.Equal(other, song.Names.Skip(1).FirstOrDefault() ?? "");
        Assert.Equal("", song.Artist);
    }

    [Theory]
    [InlineData("Original songpack")]
    [InlineData("New song pack 2")]
    [InlineData("Cloud Charts Pack")]
    [InlineData("空白曲包")]
    [InlineData("Original chart collection")]
    [InlineData("https://example.org/hello")]
    [InlineData(@"C:\private\title")]
    [InlineData("PV_9090")]
    public void UnlistedPacksAndNonTitlesDoNotBecomeMusicQueries(string name)
    {
        var release = Collection with
        {
            Title = name,
            Description = "Song List (click here)\nInstallation notes\n1. use the link\n2. enable your mod\nPV_123: https://example.org",
            Changes = "Added new charts and lyrics.\nFixed chart timing."
        };
        Assert.Empty(PublishedSong.From(release, null));
    }

    [Fact]
    public void DetectsOnlyLabeledSongsAndStripsChartRatingsAndCredits()
    {
        var release = Collection with
        {
            Description = """
                V2 Song List:
                - Star: Song by Linn, feat. Singer
                ♡ Starlight | ほしの光 -> ✩ 8.5 (EX)
                Shadow - hard and extreme
                Credits:
                1. Other
                pv_6512---明日の空-------------------(EX9)    BY 演示作者
                pv_6513: Another Sky // Normal(5.5★) Hard(7.0★) Extreme(8.5★)
                """,
            Changes = "New song: Star [EXTREME, HARD]\nNew song: Today [EXEXTREME, HARD]\nRemoval: Sunset"
        };
        var songs = PublishedSong.From(release, null);
        Assert.Equal(["Star", "ほしの光", "Shadow", "明日の空", "Another Sky", "Today"], songs.Select(s => s.Name));
        Assert.Equal("Linn", songs[0].Artist);
        Assert.Equal(6512, songs[3].Pv);
        Assert.Equal("演示作者", songs[3].Artist);
    }

    [Fact]
    public void ReadsHtmlListsAndNumericTablesEvenWhenTheShortDescriptionHidesThem()
    {
        using var json = JsonDocument.Parse("""
            {"_idRow":41,"_tsDateAdded":100,"_sName":"Cloud Song Pack","_aCategory":{"_idRow":17345},
             "_aGame":{"_idRow":16522},"_sDescription":"A new release.",
             "_sText":"<h1>Song List</h1><ul><li>まほう(Magic)</li><li>Gold &amp; Green</li></ul><h1>Requirements</h1><ul><li>Not a track</li></ul><table><tr><td><b>1534</b></td><td>3 Clouds</td><td>EX: 8</td></tr></table>"}
            """);
        var page = SongPackClient.Parse(json.RootElement);
        Assert.Equal("A new release.", page.Description);
        var songs = PublishedSong.From(page, null);
        Assert.Equal(["まほう", "Gold & Green", "3 Clouds"], songs.Select(t => t.Name));
        Assert.Equal(1534, songs[2].Pv);
        Assert.Equal(page.Stamp, (page with { TrackNotes = null }).Stamp);
    }

    [Fact]
    public void ExplicitRenameKeepsTheOldNameAndPvWithoutAddingADuplicate()
    {
        var page = Collection with
        {
            Description = "Song list:\n- Northern Light: Song by Sunrise",
            Changes = "Renamed \"Star\" to \"Northern Light\"\nUnrelated notes"
        };
        var songs = PublishedSong.From(page, Index());
        var song = Assert.Single(songs, x => x.Name == "Northern Light");
        Assert.Equal(8080, song.Pv);
        Assert.Contains("Star", song.Names);
        Assert.Equal("Sunrise", song.Artist);
        Assert.Equal(3, songs.Count);
    }

    [Fact]
    public void SeparatesAliasesFromUnnumberedChangelogAdditions()
    {
        var page = Collection with
        {
            Description = "90060Umbrella: かさEX: 7.5 | HD: 6.0\n90061Wave RemixEXEX: 9.0\n90062StarEX: 9.0",
            Changes = "New song: Umbrella [EXEXTREME, HARD]\nNew song: Wave (studio remix) [HARD]\nNew song: Star (hoshi) [HARD]\nNew song: Dawn"
        };
        var songs = PublishedSong.From(page, null);
        Assert.Equal(["かさ", "Wave Remix", "Star", "Dawn"], songs.Select(s => s.Name));
        Assert.Equal([90060, 90061, 90062, 0], songs.Select(s => s.Pv));
    }

    [Fact]
    public void ReusesAudioOnlyIfTheInstalledTitleAndPVBothMatch()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("Mods/first", "1.0", 9301, 9302);
        PublishedSong[] songs =
        [
            new(9301, ["主标题", "Test 9301"], "", "Diva 云盘登记"),
            new(9302, ["Other"], "", "Diva 云盘登记"),
            new(9303, ["Test 9302"], "", "Diva 云盘登记"),
            new(0, ["New Song"], "", "作者公布")
        ];
        using var playlist = PackPlaylist.FromPublication(Collection, songs, root, default);
        Assert.True(playlist.Published);
        Assert.True(playlist.Compared);
        var first = playlist.Tracks[0];
        Assert.False(first.Online);
        Assert.True(first.Matches("Test 9301"));
        Assert.True(first.Matches("主标题"));
        Assert.NotNull(first.Entry);
        Assert.Single(first.Files);
        Assert.All(playlist.Tracks.Skip(1), t =>
        {
            Assert.True(t.CanPlay);
            Assert.True(t.Online);
            Assert.Null(t.Entry);
            Assert.Empty(t.Files);
        });
        Assert.Equal(9303, Assert.Single(playlist.Tracks, t => t.Added).Id);
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-song-preview-*"));
    }

    private sealed class Pages : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Assert.Equal("https://gamebanana.com/apiv11/Mod/Multi", request.RequestUri!.GetLeftPart(UriPartial.Path));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    [{"_idRow":41,"_tsDateAdded":100,"_sName":"Moon Song Pack","_aCategory":{"_idRow":17345},
                     "_aGame":{"_idRow":16522},"_sDescription":"Short","_sText":"<h2>Song List</h2>PV_9104 - Blue<br>PV_9105 - Green"}]
                    """)
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShortOldPostCanBeExpandedOnceWithoutTouchingDownloadsOrPreferences(bool truncated)
    {
        using var temp = new PackWorkspace();
        var store = new SongPackStore(temp.Mods, temp.Root);
        var page = Collection with
        {
            Description = truncated ? "Song List:\n- Blue\n- Green\n…" : "Short",
            Sources = [new("Google Drive", "https://drive.google.com/file/d/abcdefghi12345/view")]
        };
        var catalog = store.ReadCatalog();
        catalog.Releases.Add(page.Id, page);
        store.Save(catalog);
        var index = Index();
        index.Titles!.Remove(page.Id);
        store.Save(index);
        using var pages = new Pages();
        using var http = new HttpClient(pages);
        var session = new SongPackSession(temp.Mods, store, new SongPackClient(http), new DivaPackClient(http));
        var row = Assert.Single(session.Rows);
        for (var pass = 0; pass < 2; pass++)
        {
            using var playlist = await session.PublicPlaylistAsync(row, default);
            Assert.Equal(["Blue", "Green"], playlist.Tracks.Select(t => t.Title));
            Assert.Equal([9104, 9105], playlist.Tracks.Select(t => t.Id));
        }
        Assert.Equal(1, pages.Requests);
        Assert.False(store.IsEnabled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Mods));
        Assert.Null(row.Preference.Pending);
        Assert.Empty(row.Preference.History);
    }
}
