using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed record PackTransferProgress(string Name, long Received, long? Length, double BytesPerSecond, int Retry = 0)
    {
        internal double? Percent => Length is > 0 ? Math.Clamp(Received * 100.0 / Length.Value, 0, 100) : null;

        internal string Summary
        {
            get
            {
                var received = StringConverters.FormatSize(Received);
                var speed = StringConverters.FormatSize((long)BytesPerSecond) + "/秒";
                return Percent is double percent
                    ? $"{received} / {StringConverters.FormatSize(Length.Value)}  ·  {speed}  ·  {percent:F1}%"
                    : $"{received}  ·  {speed}";
            }
        }
    }

    // The temporary archive lives next to Mods, never inside it. Only use the remote
    // filename for display, even when Content-Disposition contains a path.
    internal sealed class PackArchive : IDisposable
    {
        internal const long MaximumBytes = 100L * 1024 * 1024 * 1024;
        internal string FilePath { get; }
        internal string Name { get; }

        private PackArchive(string filePath, string name)
        {
            FilePath = filePath;
            Name = name;
        }

        internal static string Extension(ReadOnlySpan<byte> header)
        {
            if (header.StartsWith(new byte[] { 0x50, 0x4b, 0x03, 0x04 }))
                return ".zip";
            if (header.StartsWith(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }))
                return ".7z";
            if (header.StartsWith(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x00 }) ||
                header.StartsWith(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x01, 0x00 }))
                return ".rar";
            throw new InvalidDataException("下载内容不是 ZIP、7z 或 RAR 完整包。请核对分享文件。");
        }

        private static string DisplayName(PackDownloadLink file, HttpResponseMessage response, string extension)
        {
            var disposition = response.Content.Headers.ContentDisposition;
            var raw = disposition?.FileNameStar ?? disposition?.FileName ?? file.FileName;
            if (String.IsNullOrWhiteSpace(raw))
                return file.Provider + extension;
            var name = Path.GetFileName(raw.Trim(' ', '"'));
            name = new string(name.Where(c => !Char.IsControl(c) && Char.GetUnicodeCategory(c) !=
                System.Globalization.UnicodeCategory.Format).Take(256).ToArray());
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载文件的扩展名和压缩包格式不一致，已停止安装。");
            if (DriveLink.LooksPartial(name))
                throw new InvalidDataException("文件名显示这可能是增量补丁。请改选完整包，以免丢失旧歌曲。");
            return name;
        }

        private static byte[] ExpectedHash(HttpResponseMessage response)
        {
            if (response.Content.Headers.ContentMD5 is byte[] hash)
                return hash;
            if (!response.Headers.TryGetValues("X-Goog-Hash", out var values))
                return null;
            var md5 = values.SelectMany(value => value.Split(',')).Select(v => v.Trim())
                .FirstOrDefault(value => value.StartsWith("md5=", StringComparison.OrdinalIgnoreCase));
            if (md5 == null)
                return null;
            var bytes = new byte[16];
            if (!Convert.TryFromBase64String(md5[4..], bytes, out var count) || count != bytes.Length)
                throw new InvalidDataException("服务器返回的文件校验信息无效。");
            return bytes;
        }

        internal static async Task<PackArchive> SaveAsync(PackDownloadLink file, HttpResponseMessage response, string modsFolder,
            Func<Memory<byte>, ValueTask<int>> read, IProgress<PackTransferProgress> progress, CancellationToken token)
        {
            var length = response.Content.Headers.ContentLength ?? file.Size;
            if (file.Size.HasValue && length != file.Size)
                throw new InvalidDataException("下载文件大小与目录中记录的不符，请刷新动态后核对版本。");
            if (length > MaximumBytes)
                throw new InvalidDataException("压缩包超过 100 GiB 下载上限。");
            var parent = Directory.GetParent(Path.GetFullPath(modsFolder))?.FullName;
            if (parent == null || !Directory.Exists(modsFolder))
                throw new DirectoryNotFoundException("未找到模组目录，请先检查管理器设置。");
            if (length != null && Path.GetPathRoot(parent) is string root && !root.StartsWith(@"\\") &&
                new DriveInfo(root).AvailableFreeSpace < length)
                throw new IOException("模组目录所在磁盘的剩余空间不足，无法下载完整包。");

            var expected = ExpectedHash(response);
            // A checksum supplied by the server can detect transport corruption, not publisher identity.
            using var hash = expected == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = new byte[128 * 1024];
            var count = 0;
            while (count < 8)
            {
                var bytes = await read(buffer.AsMemory(count)).ConfigureAwait(false);
                if (bytes == 0)
                    throw PackDownloadClient.TransferFailure("下载的文件过短或下载中断。");
                count += bytes;
            }
            var extension = Extension(buffer.AsSpan(0, count));
            var name = DisplayName(file, response, extension);
            var outputPath = Path.Combine(parent, ".dmm-download-" + Guid.NewGuid().ToString("N") + extension);
            var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var archive = new PackArchive(outputPath, name);
            try
            {
                await using (output)
                {
                    var watch = Stopwatch.StartNew();
                    long received = 0;
                    long lastUpdate = -250;
                    while (count > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        received += count;
                        if (received > MaximumBytes || received > length)
                            throw new InvalidDataException("实际下载大小超过文件声明或 100 GiB 上限。");
                        hash?.AppendData(buffer, 0, count);
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        if (watch.ElapsedMilliseconds - lastUpdate >= 200)
                        {
                            lastUpdate = watch.ElapsedMilliseconds;
                            progress?.Report(new PackTransferProgress(name, received, length,
                                received / Math.Max(0.25, watch.Elapsed.TotalSeconds)));
                        }
                        count = await read(buffer).ConfigureAwait(false);
                    }
                    if (length.HasValue && received != length.Value)
                        throw PackDownloadClient.TransferFailure("下载未完成，文件长度不符合预期。请重试。");
                    if (expected != null && !expected.SequenceEqual(hash.GetHashAndReset()))
                        throw PackDownloadClient.TransferFailure("下载校验失败，文件可能损坏。请重试。");
                    token.ThrowIfCancellationRequested();
                    await output.FlushAsync(token).ConfigureAwait(false);
                    progress?.Report(new PackTransferProgress(name, received, length, received / Math.Max(0.25, watch.Elapsed.TotalSeconds)));
                }
                return archive;
            }
            catch
            {
                archive.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { File.Delete(FilePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Global.logger?.WriteLine($"无法清理曲包临时文件 {FilePath}。", LoggerType.Warning);
            }
        }
    }
}
