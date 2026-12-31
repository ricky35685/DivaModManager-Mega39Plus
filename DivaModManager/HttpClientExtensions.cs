using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    public static class HttpClientExtensions
    {
        public static long GetDirectorySize(this DirectoryInfo directoryInfo, bool recursive = true)
        {
            if (directoryInfo?.Exists != true || directoryInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            long bytes = 0;
            foreach (var file in directoryInfo.EnumerateFiles("*", options))
                bytes += file.Length;
            return bytes;
        }

        public static async Task DownloadAsync(this HttpClient client, string requestUri, Stream destination,
            string fileName, IProgress<DownloadProgress> progress = null, CancellationToken cancellationToken = default)
        {
            using var response = await client.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            await ReceiveAsync(response, destination, fileName, progress, cancellationToken).ConfigureAwait(false);
        }

        internal static async Task ReceiveAsync(HttpResponseMessage response, Stream destination, string fileName,
            IProgress<DownloadProgress> progress, CancellationToken cancellationToken, long limit = Int64.MaxValue)
        {
            response.EnsureSuccessStatusCode();
            if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentRange != null)
                throw new InvalidDataException("服务器只返回了部分文件，请重新下载。");
            if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml")
                throw new InvalidDataException("下载链接返回了网页，请检查访问权限或下载配额。");

            var expected = response.Content.Headers.ContentLength;
            if (expected > limit)
                throw new InvalidDataException("文件大小超过下载上限。");
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            // ResponseHeadersRead stops the HttpClient timeout when headers arrive.
            // Reset the idle deadline on each read instead of timing the whole file.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var started = Stopwatch.StartNew();
            long lastReport = -150;
            long total;
            try
            {
                total = await StreamExtensions.CopyBlocksAsync(source, destination, 128 * 1024, bytes =>
                {
                    if (progress == null || started.ElapsedMilliseconds - lastReport < 150)
                        return;
                    lastReport = started.ElapsedMilliseconds;
                    var fraction = expected is > 0 ? Math.Min(0.999f, (float)bytes / expected.Value) : 0;
                    progress.Report(new DownloadProgress(fraction, bytes, expected ?? 0, fileName));
                }, cancellationToken, idle, expected ?? limit).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && idle.IsCancellationRequested)
            {
                throw new IOException("下载长时间没有响应，请检查网络后重试。", ex);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (total == 0 || expected.HasValue && expected != total)
                throw new InvalidDataException("文件为空或下载不完整，请重新下载。");
            progress?.Report(new DownloadProgress(1, total, total, fileName));
        }
    }

    public static class StreamExtensions
    {
        // Archive extraction runs on a worker thread. Reuse one buffer per
        // archive and observe cancellation even inside a large video entry.
        internal static void CopyExact(Stream source, Stream destination, long length, byte[] buffer, CancellationToken token)
        {
            if (length < 0 || buffer.Length == 0)
                throw new InvalidDataException("文件长度或复制缓冲区无效。");
            long remaining = length;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = source.Read(buffer, 0, buffer.Length);
                token.ThrowIfCancellationRequested();
                if (count == 0)
                    break;
                if (count > remaining)
                    throw new InvalidDataException("文件内容超出声明大小。");
                destination.Write(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0)
                throw new InvalidDataException("文件不完整，已停止复制。");
        }

        public static async Task CopyToAsync(this Stream source, Stream destination, int bufferSize,
            IProgress<long> progress = null, CancellationToken cancellationToken = default)
        {
            await CopyBlocksAsync(source, destination, bufferSize, progress == null ? null : progress.Report,
                cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<long> CopyBlocksAsync(Stream source, Stream destination, int bufferSize,
            Action<long> onBlock, CancellationToken token, CancellationTokenSource idle = null,
            long maximumBytes = Int64.MaxValue)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            if (!source.CanRead)
                throw new ArgumentException("无法从源数据流读取。", nameof(source));
            if (!destination.CanWrite)
                throw new ArgumentException("无法写入目标数据流。", nameof(destination));
            if (bufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferSize), "缓冲区大小必须大于零。");

            token.ThrowIfCancellationRequested();
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                long total = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    idle?.CancelAfter(TimeSpan.FromSeconds(60));
                    var count = await source.ReadAsync(buffer.AsMemory(0, bufferSize), idle?.Token ?? token)
                        .ConfigureAwait(false);
                    idle?.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (count == 0)
                        return total;
                    if (count > maximumBytes - total)
                        throw new InvalidDataException("收到的数据超过预期文件大小。");
                    await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    total += count;
                    onBlock?.Invoke(total);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
