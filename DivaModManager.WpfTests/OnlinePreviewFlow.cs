using System.IO;
using System.Net;
using System.Net.Http;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.WpfTests;

public sealed partial class WorkspaceFlow
{
    private async Task ExerciseOnlinePreviewAsync(App app, DirectoryInfo root)
    {
        stage = "previewing published song names without opening a download or a browser";
        var mods = root.CreateSubdirectory("remote-only").FullName;
        var store = new SongPackStore(mods, root.FullName);
        var now = DateTimeOffset.UtcNow;
        var published = now.ToUnixTimeSeconds();
        var pack = new SongPackRelease
        {
            Id = 11, Published = published, Updated = published, Author = "制谱者", Title = "星空曲包",
            Cover = new Uri("https://images.gamebanana.com/img/ss/mods/test-cover.png"),
            Sources = [new PackSource("Google Drive", "https://drive.google.com/file/d/123456789012345/view")]
        };
        var catalog = new PackCatalog { LastRefresh = now, LastDivaRefresh = now };
        catalog.Releases[11] = pack;
        catalog.Releases[12] = pack with { Id = 12, Title = "月色小径", Sources = [] };
        store.Save(catalog);
        store.Save(new PackPvIndex(now, new() { [-77] = [3333] })
        {
            BananaHints = new() { [11] = [9411, 9412] },
            Titles = new() { [11] = new() { [9411] = ["遥远星空"], [9412] = ["未完成的歌"] } }
        });
        using var handler = new SongMetadata();
        using var client = new HttpClient(handler);
        var session = new SongPackSession(mods, store, new SongPackClient(client), new DivaPackClient(client));
        var sent = new List<string>();
        var transfers = 0;
        var feed = new SongPackWindow(session, downloadClientFactory: () =>
        {
            transfers++;
            throw new InvalidOperationException("Unexpected package transfer.");
        })
        {
            OnlinePlayer = new CloudSongPlayer(new CloudSongCatalog(client), () => true, sent.Add),
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000
        };
        feed.Show();
        await UntilAsync(() => feed.OnlineButton.IsEnabled && feed.Packs.Items.Count == 2, "public song catalogue");
        Assert.True(feed.PackCoverFrame.IsVisible);

        async Task<PackPlaylistWindow> Preview(string search)
        {
            feed.Search.Text = search;
            Assert.Single(feed.Packs.Items);
            Assert.True(feed.OnlineButton.IsVisible);
            Click(feed.OnlineButton);
            await UntilAsync(() => app.Windows.OfType<PackPlaylistWindow>().Any(w => w.IsVisible), "open online playlist");
            return Assert.Single(app.Windows.OfType<PackPlaylistWindow>());
        }

        var tracks = await Preview("星空曲包");
        Assert.Equal(2, tracks.Songs.Items.Count);
        Assert.Equal(0, handler.Calls);
        Assert.False(tracks.Install.IsVisible);
        Assert.False(tracks.Player.IsVisible);
        Assert.True(tracks.CloudPlay.IsVisible);
        Assert.Empty(sent);
        Click(FindRowElement<Button>(tracks.Songs, 1, "ListenButton"));
        await UntilAsync(() => handler.Calls == 1, "pending name lookup");
        Click(FindRowElement<Button>(tracks.Songs, 0, "ListenButton"));
        await UntilAsync(() => sent.Count == 1, "clicking a row starts the matching song");
        Assert.Equal(CloudSongPlayer.Command(8888888888L), sent[0]);
        Assert.Contains("已发送至网易云音乐", tracks.CloudStatus.Text);
        Assert.True(tracks.CloudAnother.IsVisible);
        Click(tracks.CloudAnother);
        Assert.Equal(CloudSongPlayer.Command(8888888889L), sent[1]);
        Assert.Equal(2, handler.Calls);
        tracks.Query.Text = "未完成";
        Assert.Single(tracks.Songs.Items);
        Click(tracks.CloudPlay);
        await UntilAsync(() => handler.Calls == 3, "another pending lookup");
        Click(tracks.CloudPlay);
        Assert.Contains("取消", tracks.CloudStatus.Text);
        Click(tracks.CloudPlay);
        await UntilAsync(() => handler.Calls == 4, "pending lookup when closing");
        tracks.Close();
        handler.Finish.TrySetResult();
        await UntilAsync(() => feed.OnlineButton.IsEnabled && handler.Finished == 3, "cancelled responses settling");
        Assert.Equal(2, sent.Count);

        stage = "one click for a single song with no download link";
        var single = await Preview("月色小径");
        await UntilAsync(() => sent.Count == 3, "automatic single-track playback request");
        Assert.Equal(CloudSongPlayer.Command(8899999999L), sent[^1]);
        Assert.Equal(5, handler.Calls);
        single.Close();
        await UntilAsync(() => feed.OnlineButton.IsEnabled, "return to release page");
        Assert.Equal(0, transfers);
        Assert.False(feed.ModsChanged);
        Assert.False(store.IsEnabled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(mods));
        Assert.Empty(Directory.GetDirectories(root.FullName, ".dmm-song-preview-*"));
        feed.Close();
    }

    private sealed class SongMetadata : HttpMessageHandler
    {
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public int Finished;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal("https://music.163.com/api/cloudsearch/pc", request.RequestUri!.GetLeftPart(UriPartial.Path));
            var name = HttpUtility.ParseQueryString(request.RequestUri.Query)["s"];
            if (name == "未完成的歌")
            {
                // Simulate a transport that returns a valid stale result after cancellation.
                await Finish.Task;
                Interlocked.Increment(ref Finished);
            }
            var songs = name switch
            {
                "遥远星空" => """[{"id":8888888888,"name":"遥远星空","artists":[{"name":"初音ミク"}]},{"id":8888888889,"name":"遥远星空","artists":[{"name":"初音ミク"}]}]""",
                "月色小径" => """[{"id":8899999999,"name":"月色小径","artists":[{"name":"示例"}]}]""",
                "未完成的歌" => """[{"id":24,"name":"未完成的歌","artists":[{"name":"初音ミク"}]}]""",
                _ => throw new InvalidOperationException("Unexpected music lookup")
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":200,\"result\":{\"songs\":" + songs + "}}")
            };
        }
    }
}
