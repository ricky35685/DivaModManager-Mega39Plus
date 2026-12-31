using Onova.Services;
using SevenZipExtractor;
using SharpCompress.Archives;
using SharpCompress.Readers;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    public class ZipExtractor : IPackageExtractor
    {
        private static string NativeLibraryPath =>
            Path.Combine(AppContext.BaseDirectory, Environment.Is64BitProcess ? "x64" : "x86", "7z.dll");

        internal static ArchiveFile OpenSevenZip(string path) => new(path, NativeLibraryPath);

        internal static bool IsUnsupportedEntry(IArchiveEntry entry)
        {
            var attributes = entry.Attrib.GetValueOrDefault();
            return entry.IsEncrypted || !String.IsNullOrEmpty(entry.LinkTarget) ||
                (attributes & (int)FileAttributes.ReparsePoint) != 0 || (attributes >> 16 & 0xf000) == 0xa000;
        }

        internal static void VerifyNativeLibrary()
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("check").Open())
                entry.WriteByte(1);

            buffer.Position = 0;
            using var archive = new ArchiveFile(buffer, SevenZipFormat.Zip, NativeLibraryPath);
            using var extracted = new MemoryStream();
            archive.Entries[0].Extract(extracted);
            if (extracted.Length != 1 || extracted.GetBuffer()[0] != 1)
                throw new InvalidDataException("随程序提供的 7-Zip 解压库无法读取测试压缩包。");
        }

        // Onova owns the .onv input and keeps it as a marker while preparation
        // is incomplete. Deleting it here on failure would mark a partial update ready.
        public Task ExtractPackageAsync(string sourceFilePath, string destDirPath,
            IProgress<double> progress = null, CancellationToken cancellationToken = default) =>
            Task.Run(async () =>
            {
                var root = Path.GetFullPath(destDirPath);
                using var archive = ArchiveFactory.OpenArchive(sourceFilePath, ReaderOptions.ForFilePath);
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long total = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsUnsupportedEntry(entry))
                        throw new InvalidDataException("管理器更新包包含加密文件或链接。");
                    if (entry.IsDirectory)
                        continue;
                    var path = PackagePath(root, entry.Key);
                    if (!files.Add(path) || files.Count > 4096 || entry.Size < 0 ||
                        entry.Size > 1024L * 1024 * 1024 - total)
                        throw new InvalidDataException("管理器更新包包含重复文件，或解压大小超过限制。");
                    total += entry.Size;
                }
                foreach (var required in new[] { "DivaModManager.exe", @"x64\7z.dll", @"x86\7z.dll" })
                    if (!files.Contains(Path.Combine(root, required)))
                        throw new InvalidDataException($"管理器更新包缺少 {required}。");

                long completed = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.IsDirectory)
                        continue;
                    var path = PackagePath(root, entry.Key);
                    if (!files.Remove(path))
                        throw new InvalidDataException("管理器更新包中的文件与目录清单不符。");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using var input = entry.OpenEntryStream();
                    await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await input.CopyToAsync(output, 81920, cancellationToken).ConfigureAwait(false);
                    if (output.Length != entry.Size ||
                        output.Length == 0 && Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll")
                        throw new InvalidDataException("管理器更新包中的程序文件为空或长度不符。");
                    completed += output.Length;
                    progress?.Report(total == 0 ? 0 : (double)completed / total);
                }
                if (files.Count != 0 || completed != total)
                    throw new InvalidDataException("管理器更新包未完整解压。");
            }, cancellationToken);

        private static string PackagePath(string root, string key)
        {
            if (String.IsNullOrWhiteSpace(key) || Path.IsPathRooted(key) || key.Contains(':'))
                throw new InvalidDataException("管理器更新包中的文件路径无效。");
            var parts = key.Split('/', '\\');
            foreach (var part in parts)
            {
                if (String.IsNullOrWhiteSpace(part) || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("管理器更新包中存在无效目录或越界路径。");
            }
            if (parts[0].ToLowerInvariant() is "config.json" or "downloads" or "config.toml" or
                "dinput8.dll" or "divamegamix.exe" or "mods" or ".divamodmanager-backups")
                throw new InvalidDataException("管理器更新包可能覆盖个人设置或游戏文件，已停止更新。");
            var path = Path.GetFullPath(key, root);
            SongEditService.ValidatePathUnderRoot(root, path);
            return path;
        }
    }
}
