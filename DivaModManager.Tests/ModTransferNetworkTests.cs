using System.Collections.Concurrent;
using System.Net;
using System.Text;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModTransferNetworkTests
{
    private sealed class Server(Func<Uri, HttpResponseMessage> response) : HttpMessageHandler
    {
        internal ConcurrentBag<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(response(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Json(string data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(data, Encoding.UTF8, "application/json")
    };

    [Theory]
    [InlineData("divamodmanager:https://gamebanana.com/dl/123,Mod,42", "Mod", 42, 123)]
    [InlineData("DIVAMODMANAGER://https://gamebanana.com/dl/123,Sound,71", "Sound", 71, 123)]
    [InlineData("divamodmanager:dma/42", "DMA", 42, 0)]
    [InlineData("divamodmanager://dma/71/", "DMA", 71, 0)]
    public void OneClickOnlySelectsProviderIdentifiers(string line, string type, int id, int fileId)
    {
        var link = ModTransferPage.ParseProtocol(line);
        Assert.Equal(new ModTransferPage(type, id), link.Page);
        Assert.Equal(fileId, link.FileId);
    }

    [Theory]
    [InlineData("divamodmanager:https://other.example/dl/123,Mod,42")]
    [InlineData("divamodmanager:https://gamebanana.com/dl/123,Mod")]
    [InlineData("divamodmanager:https://gamebanana.com/dl/123,Unknown,42")]
    [InlineData("divamodmanager:dma/1?other=2")]
    [InlineData("dma/1")]
    public void RejectsMalformedOneClickLinks(string input) =>
        Assert.Throws<InvalidDataException>(() => ModTransferPage.ParseProtocol(input));

    [Fact]
    public async Task BothProvidersMatchByVerifiedPageNotOrderAndEachDivaPostIsChecked()
    {
        const string banana = """
            [
              {"_idRow":8,"_sName":"Different game","_aGame":{"_idRow":1},"_sProfileUrl":"https://gamebanana.com/mods/8"},
              {"_idRow":7,"_sName":"Wrong identity","_aGame":{"_idRow":16522},"_sProfileUrl":"https://gamebanana.com/mods/8"},
              {"_idRow":"7","_sName":"Valid","_aGame":{"_idRow":"16522"},"_sProfileUrl":"https://www.gamebanana.com/mods/7/?test=1",
               "_aRootCategory":{"_idRow":17345,"_sName":"Custom Songs"},
               "_aPreviewMedia":[{"_sType":"video"},{"_sType":"image","_sBaseUrl":"https://images.gamebanana.com/mods","_sFile":"image.jpg"}],
               "_aFiles":[{"_idRow":9,"_bIsArchived":true},{"_idRow":111,"_sDownloadUrl":"https://gamebanana.com/dl/111"}]}
            ]
            """;
        using var server = new Server(url => url.AbsolutePath switch
        {
            "/apiv6/Mod/Multi" => Json(banana),
            "/api/v1/posts/7" => Json("""{"id":7,"name":"Module","post_type":"Module"}"""),
            "/api/v1/posts/8" => Json("""[{"id":8,"name":"Chart","post_type":"Song"}]"""),
            "/api/v1/posts/9" => Json("""{"id":10,"name":"Other post"}"""),
            _ => new(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(server);
        var first = new ModTransferPage("Mod", 7);
        var rows = await new ModTransferCatalog(client).LookupAsync([first, new("Mod", 8), first,
            new("DMA", 7), new("DMA", 8), new("DMA", 9), new("DMA", 10)], default);
        Assert.Equal(5, server.Requests.Count);
        Assert.Equal(6, rows.Count);
        Assert.Null(rows[first].Error);
        Assert.Equal("Valid", rows[first].Banana.Title);
        Assert.True(rows[first].IsSongPack);
        Assert.Equal("111", Assert.Single(rows[first].Banana.Files).Id);
        var metadata = ModTransferMetadata.From(rows[first].Banana);
        Assert.Equal("https://gamebanana.com/mods/7", metadata.homepage.AbsoluteUri);
        Assert.Equal("Custom Song", metadata.cat);
        Assert.Equal("https://images.gamebanana.com/mods/image.jpg", metadata.preview.AbsoluteUri);
        Assert.NotNull(rows[new("Mod", 8)].Error);
        Assert.False(rows[new("DMA", 7)].IsSongPack);
        Assert.True(rows[new("DMA", 8)].IsSongPack);
        Assert.NotNull(rows[new("DMA", 9)].Error);
        Assert.NotNull(rows[new("DMA", 10)].Error);
    }

    [Fact]
    public async Task RemovedGameBananaPageDoesNotHideOtherUpdates()
    {
        using var server = new Server(uri => uri.Query.EndsWith("=3", StringComparison.Ordinal)
            ? Json("""[{"_idRow":3,"_sName":"A","_aGame":{"_idRow":16522},"_sProfileUrl":"https://gamebanana.com/mods/3"}]""")
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("NO_SUCH_RECORD") });
        using var client = new HttpClient(server);
        var results = await new ModTransferCatalog(client).LookupAsync([new("Mod", 3), new("Mod", 4)], default);
        Assert.Equal(3, server.Requests.Count);
        Assert.Null(results[new("Mod", 3)].Error);
        Assert.NotNull(results[new("Mod", 4)].Error);
    }

    [Fact]
    public void ReadDoesNotAdvanceUnknownVersionAndSkipKeepsOldDateAndExtraFields()
    {
        using var temp = new PackWorkspace();
        void Add(string folder, string json) =>
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(temp.Mods, folder)).FullName, "mod.json"),
                json, Encoding.UTF8);
        Add("Diva", """{"id":88,"customKey":91}""");
        Add("Tracked", """{"homepage":"https://gamebanana.com/mods/88"}""");
        Add("Bad", """{"id":89,"homepage":"https://divamodarchive.com/post/5"}""");
        Add("Damaged", "{");
        var messages = new List<string>();
        var mod = Assert.Single(ModUpdater.ReadCandidates(temp.Mods, new HashSet<int> { 88 }, messages.Add, default));
        Assert.Equal(2, messages.Count);
        var file = Path.Combine(mod.Path, "mod.json");
        var result = new ModTransferResult(mod.Page, Diva: new DivaModArchivePost
            { ID = 88, Name = "A", Time = DateTime.UnixEpoch.AddDays(20000) });
        var update = Assert.IsType<ModUpdater.Pending>(ModUpdater.Available(mod.Metadata, result));
        Assert.Equal(mod.Original, File.ReadAllBytes(file));
        ModUpdater.Skip(mod, update.Stamp);
        var changed = ModTransferMetadata.Read(File.ReadAllBytes(file));
        Assert.Null(changed.lastupdate);
        Assert.NotNull(changed.skippedupdate);
        Assert.Null(ModUpdater.Available(changed, result));
        Assert.Contains("customKey", File.ReadAllText(file));
        result.Diva.Time = result.Diva.Time.AddHours(1);
        Assert.NotNull(ModUpdater.Available(changed, result));
        Assert.Throws<IOException>(() => ModUpdater.Skip(mod, update.Stamp));
    }

    private sealed class UnknownSize(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
    }

    private sealed class Counter(Action<DownloadProgress>? report = null) : IProgress<DownloadProgress>
    {
        internal List<DownloadProgress> Updates { get; } = [];
        public void Report(DownloadProgress progress)
        {
            Updates.Add(progress);
            report?.Invoke(progress);
        }
    }

    [Fact]
    public async Task UnknownLengthTracksBytesAndReportsCompletionOnce()
    {
        var bytes = "plain test transfer"u8.ToArray();
        using var client = new HttpClient(new Server(_ => new(HttpStatusCode.OK)
            { Content = new StreamContent(new UnknownSize(bytes)) }));
        using var output = new MemoryStream();
        var progress = new Counter();
        await client.DownloadAsync("https://example.org/data", output, "模组", progress);
        Assert.Equal(bytes, output.ToArray());
        Assert.Equal(0, progress.Updates.First().TotalBytes);
        Assert.Equal(bytes.Length, Assert.Single(progress.Updates, p => p.Percentage == 1).DownloadedBytes);
    }

    [Fact]
    public async Task CancelChunkedDownloadCleansOnlyOwnedTemporaryFile()
    {
        using var temp = new PackWorkspace();
        var existing = Path.Combine(temp.Root, "remote.zip");
        File.WriteAllText(existing, "keep");
        using var client = new HttpClient(new Server(_ => new(HttpStatusCode.OK)
            { Content = new StreamContent(new UnknownSize(new byte[1024])) }));
        using var cancellation = new CancellationTokenSource();
        var file = new TransferFile("remote.zip", new Uri("https://gamebanana.com/dl/234"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModTransferArchive.DownloadDirectAsync(client, file, temp.Mods, new Metadata(),
                new Counter(_ => cancellation.Cancel()), cancellation.Token));
        Assert.Empty(Directory.GetFiles(temp.Root, ".dmm-mod-download-*"));
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    [Fact]
    public async Task RejectsRedirectOutsideSourceAndNeverRequestsSecondHost()
    {
        using var temp = new PackWorkspace();
        using var server = new Server(_ => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.org/data.zip") } });
        using var client = new HttpClient(server);
        var file = new TransferFile("data.zip", new Uri("https://gamebanana.com/dl/234"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ModTransferArchive.DownloadDirectAsync(client, file, temp.Mods, new Metadata(), null, default));
        Assert.Single(server.Requests);
        Assert.Empty(Directory.GetFiles(temp.Root));
    }

    [Theory]
    [InlineData("https://gamebanana.com/dl/234", "https://files.gamebanana.com/mods/test.zip", 0)]
    [InlineData("https://divamodarchive.com/api/v1/posts/123/download/0", "https://pixeldrain.com/api/file/abc123", 123)]
    public async Task SiteDownloadUsesFileSignatureAndInstallsWithoutTrustingTheRemoteName(string url, string redirected, int id)
    {
        using var temp = new PackWorkspace();
        var original = ModTransferInstallerTests.CreateZip(temp, ("config.toml", "enabled=true\ninclude=['.']\n"));
        using var server = new Server(uri => uri.AbsoluteUri == url
            ? new(HttpStatusCode.Found) { Headers = { Location = new Uri(redirected) } }
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(original)) });
        using var client = new HttpClient(server);
        var file = new TransferFile("../user.zip", new Uri(url));
        var metadata = new Metadata { id = id > 0 ? id : null };
        using (var archive = await ModTransferArchive.DownloadDirectAsync(client, file, temp.Mods, metadata, null, default))
        {
            Assert.Equal(temp.Root, Path.GetDirectoryName(archive.FilePath));
            Assert.StartsWith(".dmm-mod-download-", Path.GetFileName(archive.FilePath));
            var target = Assert.Single(ModTransferInstaller.Install(archive.FilePath, temp.Mods, "New mod", metadata));
            Assert.Equal(metadata.id, ModTransferMetadata.Read(File.ReadAllBytes(Path.Combine(target, "mod.json"))).id);
        }
        Assert.Empty(Directory.GetFiles(temp.Root, ".dmm-mod-download-*"));
        Assert.Equal(2, server.Requests.Count);
        Assert.True(File.Exists(original));
    }

    [Theory]
    [InlineData("failed-status")]
    [InlineData("short")]
    [InlineData("empty")]
    [InlineData("html")]
    [InlineData("partial")]
    public async Task InvalidResponsesNeverCountAsFinished(string mode)
    {
        using var client = new HttpClient(new Server(_ =>
        {
            var response = new HttpResponseMessage(mode == "failed-status" ? HttpStatusCode.NotFound :
                mode == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
            response.Content = new StringContent(mode == "empty" ? "" : "invalid", Encoding.UTF8, mode == "html" ? "text/html" : "text/plain");
            if (mode == "short") response.Content.Headers.ContentLength = 50;
            return response;
        }));
        using var output = new MemoryStream();
        var progress = new Counter();
        var error = await Record.ExceptionAsync(() => client.DownloadAsync("https://example.org/data", output, "文件", progress));
        Assert.True(error is HttpRequestException or InvalidDataException);
        Assert.DoesNotContain(progress.Updates, p => p.Percentage == 1);
    }

    [Fact]
    public async Task AChunkCannotWritePastTheDownloadLimit()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new UnknownSize(new byte[10])) };
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            HttpClientExtensions.ReceiveAsync(response, output, "校验文件", null, default, 4));
        Assert.Equal(3, output.Length);
    }
}
