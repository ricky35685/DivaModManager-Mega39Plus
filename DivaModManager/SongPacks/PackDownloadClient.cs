using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    // One anonymous session per user-initiated operation. Do not import browser
    // cookies, follow sign-in pages or forward arbitrary URLs from a response.
    internal sealed partial class PackDownloadClient : IDisposable
    {
        private readonly HttpClient http;
        private readonly TimeSpan timeout;

        // Keep the validation exception contract used by the single-file
        // dialogs. Tag transient transport errors without retaining a request
        // URL, cookie, or untrusted HTTP exception body in the user log.
        internal static InvalidDataException TransferFailure(string message) =>
            new(message) { Data = { [nameof(TransferFailure)] = true } };

        internal static bool CanRetry(Exception error) =>
            error is InvalidDataException && error.Data[nameof(TransferFailure)] is true;

        internal PackDownloadClient(HttpMessageHandler handler = null, TimeSpan? timeout = null)
        {
            this.timeout = timeout ?? TimeSpan.FromSeconds(60);
            http = new HttpClient(handler ?? new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                CookieContainer = new CookieContainer()
            }) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DivaModManager/1.6");
            http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        }

        public void Dispose() => http.Dispose();

        internal async Task<IReadOnlyList<DriveEntry>> ListAsync(DriveLink folder, CancellationToken token)
        {
            if (folder?.IsFolder != true)
                throw new ArgumentException("请选择 Google Drive 文件夹。");
            using var response = await SendAsync(new PackDownloadLink(folder), folder.RequestUri, token).ConfigureAwait(false);
            if (!IsPage(response))
                throw new InvalidDataException("Google Drive 没有返回公开文件夹列表。请核对分享链接。");
            var html = await ReadPageAsync(response, 4 * 1024 * 1024, token).ConfigureAwait(false);
            return DrivePage.ReadFolder(html);
        }

        internal async Task<PackArchive> DownloadAsync(PackDownloadLink file, string modsFolder,
            Func<string, Task<bool>> confirm, IProgress<PackTransferProgress> progress, CancellationToken token)
        {
            if (file == null || file.Drive?.IsFolder == true)
                throw new ArgumentException("请选择可直接下载的完整压缩包。");
            var url = file.Address;
            for (var stage = 0; stage <= 1; stage++)
            {
                using var response = await SendAsync(file, url, token).ConfigureAwait(false);
                if (!IsPage(response))
                    return await TransferAsync(file, response, modsFolder, progress, token).ConfigureAwait(false);
                if (file.Drive == null)
                    throw new InvalidDataException($"{file.Provider} 返回了网页，未收到完整包。请检查下载权限或配额。");
                if (stage != 0 || response.RequestMessage?.RequestUri is Uri origin &&
                    !DriveLink.IsDriveHost(origin.IdnHost))
                    throw new InvalidDataException("Google Drive 未提供可下载的文件。请检查权限或改用其他来源。");
                var html = await ReadPageAsync(response, 512 * 1024, token).ConfigureAwait(false);
                var warning = DrivePage.ReadConfirmation(file.Drive, html);
                token.ThrowIfCancellationRequested();
                if (confirm == null || !await confirm(warning.FileDescription).ConfigureAwait(false))
                    throw new OperationCanceledException(token);
                url = warning.Address;
            }
            throw new InvalidDataException("Google Drive 多次要求确认，已停止下载。");
        }

        private static bool IsPage(HttpResponseMessage response) =>
            response.Content.Headers.ContentDisposition?.DispositionType != "attachment" &&
            response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml";

        private async Task<HttpResponseMessage> SendAsync(PackDownloadLink item, Uri address, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            for (var redirects = 0; redirects <= 5; redirects++)
            {
                token.ThrowIfCancellationRequested();
                HttpResponseMessage response;
                try
                {
                    response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw TransferFailure($"连接 {item.Provider} 超时，请检查网络后重试。");
                }
                catch (HttpRequestException)
                {
                    token.ThrowIfCancellationRequested();
                    throw TransferFailure($"无法连接 {item.Provider}，请检查网络或代理设置后重试。");
                }
                if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentRange == null)
                    return response;
                using (response)
                {
                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                    {
                        address = item.Redirect(address, response.Headers.Location);
                        continue;
                    }
                    var error = response.StatusCode switch
                    {
                        HttpStatusCode.TooManyRequests => item.Drive != null ? DrivePage.Quota :
                            "下载配额已用尽或访问过于频繁，请稍后再试。",
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => item.Drive != null ? DrivePage.NoAccess :
                            "下载来源要求登录或未开放下载权限，请核对发布页。",
                        HttpStatusCode.NotFound or HttpStatusCode.Gone => "分享已失效、文件已移走或无权访问。",
                        HttpStatusCode.PartialContent or HttpStatusCode.OK => "下载来源只返回了部分文件，请重新下载。",
                        _ => $"{item.Provider} 暂时无法下载（HTTP {(int)response.StatusCode}），请稍后重试。"
                    };
                    if (item.Drive != null && response.StatusCode == HttpStatusCode.Forbidden && IsPage(response))
                        error = DrivePage.Failure(await ReadPageAsync(response, 512 * 1024, token).ConfigureAwait(false)) ?? error;
                    if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                        (int)response.StatusCode >= 500)
                        throw TransferFailure(error);
                    throw new InvalidDataException(error);
                }
            }
            throw new InvalidDataException("重定向次数过多，请检查分享链接。");
        }

        private async Task<string> ReadPageAsync(HttpResponseMessage response, int maximum, CancellationToken token)
        {
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var page = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await ReadAsync(stream, buffer, idle, token).ConfigureAwait(false)) > 0)
            {
                if (page.Length + count > maximum)
                    throw new InvalidDataException("Google Drive 页面过大，请使用具体文件的分享链接。");
                page.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(page.GetBuffer(), 0, (int)page.Length);
        }

        // Only time out stalled reads. Large archives can take hours over a slow connection.
        private async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationTokenSource idle,
            CancellationToken token)
        {
            idle.CancelAfter(timeout);
            try
            {
                return await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw TransferFailure("长时间未收到数据，下载超时。请检查网络后重试。");
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                token.ThrowIfCancellationRequested();
                throw TransferFailure("下载中断，未收到完整文件。请检查网络后重试。");
            }
            finally { idle.CancelAfter(Timeout.InfiniteTimeSpan); }
        }
    }
}
