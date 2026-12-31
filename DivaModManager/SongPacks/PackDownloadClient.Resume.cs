using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed partial class PackDownloadClient
    {
        private static RangeConditionHeaderValue ResumeValidator(HttpResponseMessage response)
        {
            if (response.RequestMessage?.RequestUri == null || response.Content.Headers.ContentLength is not > 0 ||
                !response.Headers.AcceptRanges.Contains("bytes") || response.Content.Headers.ContentEncoding.Count != 0)
                return null;
            // RFC 9110 §13.1.5. Never use weak tags for If-Range. Allow ample clock
            // skew before treating a date as a validator on a server without tags.
            if (response.Headers.ETag is EntityTagHeaderValue tag)
                return tag.IsWeak ? null : new RangeConditionHeaderValue(tag);
            if (response.Content.Headers.LastModified is DateTimeOffset modified &&
                response.Headers.Date is DateTimeOffset sent && sent - modified >= TimeSpan.FromMinutes(1))
                return new RangeConditionHeaderValue(modified);
            return null;
        }

        private async Task<PackArchive> TransferAsync(PackDownloadLink file, HttpResponseMessage initial, string modsFolder,
            IProgress<PackTransferProgress> progress, CancellationToken token)
        {
            var validator = ResumeValidator(initial);
            var total = initial.Content.Headers.ContentLength;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stream = await initial.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            HttpResponseMessage resumed = null;
            var retries = 0;
            long offset = 0;

            async ValueTask<int> Next(Memory<byte> buffer)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var canResume = validator != null && retries < 2 && offset > 0 && offset < total;
                    try
                    {
                        var count = await ReadAsync(stream, buffer, idle, token).ConfigureAwait(false);
                        offset += count;
                        if (count > 0 || !canResume)
                            return count;
                    }
                    catch (InvalidDataException) when (canResume && !token.IsCancellationRequested)
                    {
                        // Only a stalled or interrupted read reaches this catch. Archive
                        // validation errors and filesystem errors never trigger a retry.
                    }

                    stream.Dispose();
                    resumed?.Dispose();
                    retries++;
                    progress?.Report(new PackTransferProgress(file.FileName ?? file.Provider, offset, total, 0, retries));
                    token.ThrowIfCancellationRequested();
                    resumed = await ResumeAsync(initial.RequestMessage.RequestUri, validator, offset, total.Value, token)
                        .ConfigureAwait(false);
                    stream = await resumed.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                }
            }

            try
            {
                return await PackArchive.SaveAsync(file, initial, modsFolder, Next, progress, token).ConfigureAwait(false);
            }
            finally
            {
                resumed?.Dispose();
            }
        }

        private async Task<HttpResponseMessage> ResumeAsync(Uri address, RangeConditionHeaderValue validator,
            long offset, long total, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.IfRange = validator;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException("连接中断，无法继续下载，请检查网络后重试。");
            }

            var range = response.Content.Headers.ContentRange;
            var unchanged = validator.EntityTag != null
                ? validator.EntityTag.Equals(response.Headers.ETag)
                : validator.Date == response.Content.Headers.LastModified;
            if (response.StatusCode == HttpStatusCode.PartialContent && unchanged && !IsPage(response) &&
                range?.Unit == "bytes" && range.From == offset && range.To == total - 1 && range.Length == total &&
                response.Content.Headers.ContentEncoding.Count == 0 &&
                (response.Content.Headers.ContentLength == null || response.Content.Headers.ContentLength == total - offset))
                return response;
            response.Dispose();
            throw new InvalidDataException("下载来源不支持续传或文件已变化。已停止安装，请刷新后重新下载。");
        }
    }
}
