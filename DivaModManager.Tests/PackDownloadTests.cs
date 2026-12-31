using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PackDownloadTests
{
    private static readonly PackDownloadLink FileLink = new(DriveLink.Parse(
        "https://drive.google.com/file/d/shared_1/view?usp=sharing&resourcekey=0-abc"));
    private const string Warning =
        "<p class='uc-warning-caption'>Google Drive can't scan this file for viruses.</p>" +
        "<span class='uc-name-size'><a href='/open?id=shared_1'>Full &amp; New.zip</a> (2G)</span>" +
        "<form action='https://drive.usercontent.google.com/download' id='download-form' method='get'>" +
        "<input type='hidden' name='id' value='shared_1'>" +
        "<input name='export' type='hidden' value='download'>" +
        "<input type='hidden' name='confirm' value='t'>" +
        "<input type='hidden' name='uuid' value='server&amp;nonce'>" +
        "<input type='hidden' name='continue' value='https://example.org'></form>";

    [Theory]
    [InlineData("https://drive.google.com/file/d/file-1/view?usp=sharing", false)]
    [InlineData("https://drive.google.com/file/u/3/d/file-1/preview", false)]
    [InlineData("https://docs.google.com/file/d/file-1/edit", false)]
    [InlineData("https://drive.google.com/open?id=file-1#footer", false)]
    [InlineData("https://drive.google.com/uc?export=download&id=file-1", false)]
    [InlineData("https://drive.usercontent.google.com/download?id=file-1&confirm=anything", false)]
    [InlineData("https://drive.google.com/drive/folders/file-1?usp=drive_link", true)]
    [InlineData("https://drive.google.com/drive/u/0/folders/file-1/", true)]
    [InlineData("https://drive.google.com/folderview?id=file-1", true)]
    public void OnlyBuildsRequestsForTheSelectedGoogleItem(string input, bool folder)
    {
        var parsed = DriveLink.Parse(input);
        Assert.Equal("file-1", parsed.Id);
        Assert.Equal(folder, parsed.IsFolder);
        Assert.Equal(folder ? "https://drive.google.com/embeddedfolderview?id=file-1" :
            "https://drive.usercontent.google.com/download?id=file-1&export=download", parsed.RequestUri.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://drive.google.com/file/d/abc/view")]
    [InlineData("https://drive.google.com.example.com/file/d/abc/view")]
    [InlineData("https://drive.google.com:8080/file/d/abc/view")]
    [InlineData("https://x@drive.google.com/file/d/abc/view")]
    [InlineData("https://drive.google.com/open?id=a&id=b")]
    [InlineData("https://drive.google.com/file/d/a?id=b")]
    [InlineData("https://drive.google.com/uc?id=a%26confirm%3Dt")]
    [InlineData("https://drive.google.com/open?id=a&resourcekey=abc%0a")]
    [InlineData("https://drive.google.com/file/d/%2Fxyz/view")]
    [InlineData("https://drive.google.com/drive/my-drive")]
    [InlineData("https://docs.google.com/spreadsheets/d/abc/edit")]
    [InlineData("https://drive.google.com/redirect?id=a")]
    public void RejectsAmbiguousOrUntrustedShareLinks(string address) => Assert.Null(DriveLink.Parse(address));

    [Theory]
    [InlineData("Update Package (2.7.1 to 2.8)", true)]
    [InlineData("Updater v1.0 to v3.0", true)]
    [InlineData("123_Hotfix.7z", true)]
    [InlineData("歌曲增量更新包.rar", true)]
    [InlineData("Full song pack v1.0.zip", false)]
    [InlineData("Updated full mod", false)]
    [InlineData("Dispatcher.zip", false)]
    public void PartialPackagesAreNotOfferedAsAutomaticReplacements(string name, bool partial) =>
        Assert.Equal(partial, DriveLink.LooksPartial(name));

    [Fact]
    public void PreviewOneCachedPlaceholderFilesAreNotOfferedAsInstallers()
    {
        var release = new SongPackRelease { Id = 500 };
        var source = new PackSource("download_from_alternate_file_sources.zip  ·  214.0 Bytes",
            "https://gamebanana.com/dl/1000", true);
        Assert.Null(PackDownloadLink.From(source, release));
        Assert.Null(PackDownloadLink.From(source with { Label = "notes.rar  ·  1,2 KB  ·  use Drive" }, release));
        Assert.NotNull(PackDownloadLink.From(source with { Label = "Full.zip  ·  2.0 GB" }, release));
        Assert.NotNull(PackDownloadLink.From(source with { Label = "Full.7z  ·  14.1 KB" }, release));
        Assert.Null(PackDownloadLink.From(source with { Label = "readme.zip", Size = 22 }, release));
        Assert.NotNull(PackDownloadLink.From(source with { Label = "Full.rar  ·  4.1 KB", Size = 4096 }, release));
    }

    [Fact]
    public async Task PublicFolderListsSubfoldersAndFullArchivesWithKeysAndNoOtherLinks()
    {
        static string Row(string url, string name) =>
            $"<div class='flip-entry'><div><a href='{url}'><div class='flip-entry-title'>{name}</div></a></div>" +
            "<div class='flip-entry-last-modified'><div>Oct 2</div></div></div>";
        var page = Row("https://drive.google.com/drive/folders/child", "Files") +
            Row("https://drive.google.com/file/d/abc/view?usp=drive_web&amp;resourcekey=key", "Test &amp; New.ZIP") +
            Row("https://drive.google.com/file/d/abc/view", "Duplicate.zip") +
            Row("https://drive.google.com/file/d/note/view", "README.txt") +
            Row("https://drive.google.com/file/d/patch/view", "Patch.rar") +
            Row("https://drive.google.com/file/d/fake/view", "Update.7z.exe") +
            Row("https://example.org/file/d/download/view", "Untrusted.7z");
        using var client = Client(url =>
        {
            Assert.Equal("https://drive.google.com/embeddedfolderview?id=root&resourcekey=abc", url.AbsoluteUri);
            return Html(page);
        });
        var result = await client.ListAsync(DriveLink.Parse(
            "https://drive.google.com/drive/folders/root?resourcekey=abc"), default);
        Assert.Collection(result,
            folder => { Assert.True(folder.Link.IsFolder); Assert.Equal("child", folder.Link.Id); },
            item => { Assert.Equal("Test & New.ZIP", item.Name); Assert.Equal("key", item.Link.ResourceKey); Assert.Equal("Oct 2", item.Modified); });
    }

    [Fact]
    public async Task LargeFileRequiresConsentAndIsStreamedToAnOwnedPathWithProgressAndChecksum()
    {
        using var temp = new PackWorkspace();
        var data = MakeZip(temp);
        var calls = 0;
        using var client = Client(url =>
        {
            calls++;
            Assert.Equal("drive.usercontent.google.com", url.IdnHost);
            Assert.Contains("resourcekey=0-abc", url.Query);
            if (calls == 1)
                return Html(Warning);
            Assert.Contains("confirm=t", url.Query);
            Assert.Contains("uuid=server%26nonce", url.Query);
            Assert.DoesNotContain("continue", url.Query);
            var response = Content(data, "../outside.zip");
            response.Headers.TryAddWithoutValidation("X-Goog-Hash", "md5=" + Convert.ToBase64String(MD5.HashData(data)));
            return response;
        });
        var reports = new List<PackTransferProgress>();
        var consent = 0;
        string path;
        using (var archive = await client.DownloadAsync(FileLink, temp.Mods, description =>
        {
            consent++;
            Assert.Equal("Full & New.zip (2G)", description);
            return Task.FromResult(true);
        }, new InlineProgress(reports.Add), default))
        {
            Assert.Equal(2, calls);
            Assert.Equal(1, consent);
            Assert.Equal("outside.zip", archive.Name);
            Assert.Equal(data.Length, reports.Last().Received);
            Assert.Equal(data.LongLength, reports.Last().Length);
            path = archive.FilePath;
            Assert.Equal(temp.Root, Path.GetDirectoryName(path));
            Assert.StartsWith(".dmm-download-", Path.GetFileName(path));
            Assert.Equal(data, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        }
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DecliningWarningStopsBeforeSecondRequest()
    {
        using var temp = new PackWorkspace();
        var calls = 0;
        using var client = Client(_ => { calls++; return Html(Warning); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(FileLink, temp.Mods,
            _ => Task.FromResult(false), null, default));
        Assert.Equal(1, calls);
        Assert.Empty(Directory.GetFiles(temp.Root));
    }

    [Theory]
    [InlineData("https://drive.usercontent.google.com/download", "https://auth.example.com/download")]
    [InlineData("shared_1", "different_id")]
    [InlineData("name='confirm'", "name='unknown'")]
    [InlineData("method='get'", "method='post'")]
    [InlineData("download-form", "login-form")]
    public void CannotPostCredentialsOrSubstituteIdsInConfirmation(string before, string after) =>
        Assert.Throws<InvalidDataException>(() => DrivePage.ReadConfirmation(FileLink.Drive, Warning.Replace(before, after)));

    [Theory]
    [InlineData("https://accounts.google.com/ServiceLogin", "登录")]
    [InlineData("https://drive.usercontent.google.com.evil.example/download", "跳转")]
    [InlineData("https://drive.google.com/uc?id=someone_else", "跳转")]
    [InlineData("http://drive.google.com/uc?id=shared_1", "不安全")]
    [InlineData("https://127.0.0.1/download", "跳转")]
    [InlineData("https://drive.usercontent.google.com:4321/download", "不安全")]
    [InlineData("https://user@drive.usercontent.google.com/download", "不安全")]
    public async Task RedirectsNeverLeaveTrustedDownloadEndpoints(string address, string expected)
    {
        using var temp = new PackWorkspace();
        var calls = 0;
        using var client = Client(_ => { calls++; return Redirect(address); });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Contains(expected, error.Message);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(200, "Too many users have viewed or downloaded", "配额")]
    [InlineData(403, "Download quota exceeded for this file", "配额")]
    [InlineData(403, "Access denied", "权限")]
    [InlineData(404, "", "失效")]
    [InlineData(429, "", "配额")]
    [InlineData(200, "You need access", "权限")]
    [InlineData(200, "Unknown confirmation", "未返回")]
    [InlineData(200, "File is infected with a virus", "阻止")]
    [InlineData(206, "", "部分文件")]
    public async Task SoftAndHardErrorsNeverCreateAnInstallableFile(int status, string html, string expected)
    {
        using var temp = new PackWorkspace();
        using var client = Client(_ => Html(html, (HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Contains(expected, error.Message);
        Assert.Empty(Directory.GetFiles(temp.Root));
    }

    [Theory]
    [InlineData("invalid signature", "不是 ZIP")]
    [InlineData("oversized", "上限")]
    [InlineData("mismatch", "扩展名")]
    [InlineData("truncated", "长度")]
    [InlineData("overrun", "实际下载大小")]
    [InlineData("hash", "校验失败")]
    [InlineData("partial", "补丁")]
    public async Task InterruptedOrMisleadingPayloadsCleanUpTheTemporaryFile(string scenario, string reason)
    {
        using var temp = new PackWorkspace();
        var data = MakeZip(temp);
        using var client = Client(_ =>
        {
            var payload = scenario == "invalid signature" ? Encoding.UTF8.GetBytes("<html>not an archive</html>") : data;
            var response = Content(payload, scenario == "mismatch" ? "pack.exe" :
                scenario == "partial" ? "Update_Package_1.2.zip" : "pack.zip");
            if (scenario == "oversized") response.Content.Headers.ContentLength = PackArchive.MaximumBytes + 1;
            if (scenario == "truncated") response.Content.Headers.ContentLength = data.Length + 50;
            if (scenario == "overrun") response.Content.Headers.ContentLength = data.Length - 1;
            if (scenario == "hash") response.Content.Headers.ContentMD5 = new byte[16];
            return response;
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Contains(reason, error.Message);
        Assert.Empty(Directory.GetFiles(temp.Root, ".dmm-download-*"));
    }

    [Fact]
    public async Task CancellingMidStreamLeavesNoFilesAndNoInstallReceipt()
    {
        using var temp = new PackWorkspace();
        var bytes = MakeZip(temp);
        using var cancel = new CancellationTokenSource();
        using var client = Client(_ => Content(bytes, "packed.zip"));
        var progress = new InlineProgress(_ => cancel.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DownloadAsync(FileLink, temp.Mods, null, progress, cancel.Token));
        Assert.Empty(Directory.GetFiles(temp.Root, ".dmm-download-*"));
        Assert.Empty(Directory.GetDirectories(temp.Mods));
    }

    [Fact]
    public async Task TimeoutIsDistinctFromUserCancellationAndUntrustedHtmlHasABound()
    {
        using var temp = new PackWorkspace();
        using var client = new PackDownloadClient(new StalledHandler(), TimeSpan.FromMilliseconds(60));
        var slow = await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Contains("超时", slow.Message);
        using var large = Client(_ => Html(new string('x', 600000)));
        var tooLarge = await Assert.ThrowsAsync<InvalidDataException>(() => large.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Contains("过大", tooLarge.Message);
    }

    [Theory]
    [InlineData("504B0304", ".zip")]
    [InlineData("526172211A0700", ".rar")]
    [InlineData("526172211A070100", ".rar")]
    [InlineData("377ABCAF271C", ".7z")]
    public void DetectsArchiveFormatFromFileSignature(string hex, string expected) =>
        Assert.Equal(expected, PackArchive.Extension(Convert.FromHexString(hex)));

    [Theory]
    [InlineData("etag")]
    [InlineData("date")]
    public async Task InterruptedTransferOnlyAppendsTheMatchingRemainderOfTheSameFile(string kind)
    {
        using var temp = new PackWorkspace();
        var original = MakeZip(temp);
        var handler = new BreakOnce(original, kind);
        var reports = new List<PackTransferProgress>();
        using var client = new PackDownloadClient(handler);
        using var archive = await client.DownloadAsync(FileLink, temp.Mods, null, new InlineProgress(reports.Add), default);
        Assert.Equal(original, File.ReadAllBytes(archive.FilePath));
        Assert.Equal(2, handler.Calls);
        Assert.Contains(reports, r => r.Retry == 1 && r.Received == 60);
        Assert.Equal(original.Length, reports.Last().Received);
    }

    [Theory]
    [InlineData("changed tag", 2)]
    [InlineData("changed length", 2)]
    [InlineData("wrong offset", 2)]
    [InlineData("server ignored range", 2)]
    [InlineData("redirect", 2)]
    [InlineData("weak", 1)]
    [InlineData("recent date", 1)]
    [InlineData("no ranges", 1)]
    [InlineData("forever", 3)]
    public async Task RefusesToSpliceVersionsOrRetryWithoutReliableRangeSupport(string scenario, int calls)
    {
        using var temp = new PackWorkspace();
        var handler = new BreakOnce(MakeZip(temp), scenario);
        using var client = new PackDownloadClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(FileLink, temp.Mods, null, null, default));
        Assert.Equal(calls, handler.Calls);
        Assert.Empty(Directory.EnumerateFiles(temp.Root, ".dmm-download-*"));
    }

    private sealed class BreakOnce : HttpMessageHandler
    {
        private readonly byte[] original;
        private readonly string scenario;
        internal int Calls { get; private set; }

        internal BreakOnce(byte[] original, string scenario)
        {
            this.original = original;
            this.scenario = scenario;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var first = Calls == 1;
            var offset = (Calls - 1) * 60;
            var partial = first || scenario == "forever";
            var content = partial ? original[offset..(offset + 60)] : original[offset..];
            var response = Content(content, "Full.zip");
            response.RequestMessage = request;
            response.Content.Headers.ContentLength = original.Length - offset;
            response.Content.Headers.LastModified = DateTimeOffset.FromUnixTimeSeconds(10000);
            response.Headers.Date = DateTimeOffset.FromUnixTimeSeconds(scenario == "recent date" ? 10001 : 12000);
            if (scenario != "no ranges")
                response.Headers.AcceptRanges.Add("bytes");
            if (scenario is not ("date" or "recent date"))
                response.Headers.ETag = new EntityTagHeaderValue(!first && scenario == "changed tag" ? "\"B\"" : "\"A\"", scenario == "weak");
            if (!first)
            {
                Assert.Equal(FileLink.Address, request.RequestUri);
                Assert.Equal(offset, Assert.Single(request.Headers.Range!.Ranges).From);
                if (scenario == "date")
                    Assert.Equal(response.Content.Headers.LastModified, request.Headers.IfRange!.Date);
                else
                    Assert.Equal("\"A\"", request.Headers.IfRange!.EntityTag!.Tag);
                response.StatusCode = scenario switch
                {
                    "server ignored range" => HttpStatusCode.OK,
                    "redirect" => HttpStatusCode.Redirect,
                    _ => HttpStatusCode.PartialContent
                };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    scenario == "wrong offset" ? 0 : offset, original.Length - 1,
                    scenario == "changed length" ? original.Length + 1 : original.Length);
            }
            return Task.FromResult(response);
        }
    }

    internal static byte[] MakeZip(PackWorkspace temp, string version = "2", params int[] ids)
    {
        var directory = temp.CreatePack("input-" + version, version, ids.Length > 0 ? ids : new[] { 9854 });
        var path = Path.Combine(temp.Root, "fixture-" + version + ".zip");
        ZipFile.CreateFromDirectory(directory, path, CompressionLevel.Fastest, true);
        return File.ReadAllBytes(path);
    }

    internal static PackDownloadClient Client(Func<Uri, HttpResponseMessage> reply) =>
        new(new Handler(reply));

    internal static HttpResponseMessage Html(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    internal static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location) } };

    internal static HttpResponseMessage Content(byte[] bytes, string name)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = name };
        return response;
    }

    private sealed class InlineProgress : IProgress<PackTransferProgress>
    {
        private readonly Action<PackTransferProgress> report;
        internal InlineProgress(Action<PackTransferProgress> report) => this.report = report;
        public void Report(PackTransferProgress value) => report(value);
    }

    internal sealed class Handler : HttpMessageHandler
    {
        private readonly Func<Uri, HttpResponseMessage> reply;
        internal Handler(Func<Uri, HttpResponseMessage> reply) => this.reply = reply;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            var response = reply(request.RequestUri!);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class StalledHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new Exception("timeout expected");
        }
    }
}
