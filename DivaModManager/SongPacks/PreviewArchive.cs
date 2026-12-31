using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace DivaModManager.SongPacks
{
    // ZIP entries can be read independently. A solid 7z/RAR archive must be
    // traversed in order, so keep audio and selection art during the single pass.
    internal sealed class PreviewArchive : IDisposable
    {
        private readonly string archive;
        private readonly Dictionary<string, (string Name, long Length)> audio =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Name, long Length)> artwork =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> preparedArt = new(StringComparer.OrdinalIgnoreCase);
        private readonly object artLock = new();
        private ZipArchive imageZip;
        private readonly FileInfo original;
        private long artBytes;
        private long metadataBytes;
        private bool disposed;

        internal string Workspace { get; }
        internal bool IsIndexed(string path) => audio.ContainsKey(path);

        internal PreviewArchive(string path, string modsFolder)
        {
            archive = Path.GetFullPath(path);
            original = new FileInfo(archive);
            original.Refresh();
            if (!File.Exists(archive) || Path.GetExtension(archive).ToLowerInvariant() is not (".zip" or ".7z" or ".rar"))
                throw new InvalidDataException("请选择 ZIP、7z 或 RAR 曲包。");
            var parent = Directory.GetParent(Path.GetFullPath(modsFolder))?.FullName;
            if (parent == null || !Directory.Exists(modsFolder))
                throw new DirectoryNotFoundException("请先设置 Mods 目录。");
            Workspace = Path.Combine(parent, ".dmm-song-preview-" + Guid.NewGuid().ToString("N"));
        }

        internal void Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Workspace);
            SongEditService.ExtractArchiveSafely(archive, Workspace, token, this);
        }

        internal bool ShouldExtract(string path, long length, string zipKey = null)
        {
            var name = Path.GetFileName(path).ToLowerInvariant();
            if ((name == "mod_spr_db.bin" || name.StartsWith("spr_sel_pv", StringComparison.Ordinal) &&
                 name.EndsWith(".farc", StringComparison.Ordinal)) && Path.GetDirectoryName(path)
                    .EndsWith(Path.DirectorySeparatorChar + Path.Combine("rom", "2d"), StringComparison.OrdinalIgnoreCase))
            {
                // Oversized optional art should not prevent audio preview.
                if (length is <= 0 or > 134217728 || (artBytes += length) > 2L * 1024 * 1024 * 1024)
                    return false;
                if (zipKey == null)
                    return true;
                if (!artwork.TryAdd(path, (zipKey, length)))
                    throw new InvalidDataException("压缩包中有重复的选歌图片路径。");
                return false;
            }
            if (name is "config.toml" or "mod_pv_db.txt" or "mod_nc_pv_db.txt" or "nc_db.toml")
            {
                if (length < 0 || length > 64L * 1024 * 1024 || (metadataBytes += length) > 256L * 1024 * 1024)
                    throw new InvalidDataException("曲包配置或数据库过大，已停止预览。");
                return true;
            }
            if (!PreviewAudioFile.Supports(path) || length == 0)
                return false;
            if (length < 0 || length > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("曲包音频大小异常，已停止预览。");
            if (zipKey == null)
                return true;
            if (!audio.TryAdd(path, (zipKey, length)))
                throw new InvalidDataException("压缩包中有重复的音频路径，请核对曲包。");
            return false;
        }

        // ZIPs may contain thousands of unrelated PV archives. Only expose
        // this row's cover, plus its directory's shared index and thumbnails.
        internal void PrepareCover(SongEntry song, SongArtworkKind kind, CancellationToken token)
        {
            if (artwork.Count == 0)
                return;
            var root = Path.Combine(song.ContentRoot, "rom", "2d");
            lock (artLock)
            {
                token.ThrowIfCancellationRequested();
                if (disposed)
                    throw new ObjectDisposedException(nameof(PreviewArchive));
                Extract(Path.Combine(root, "mod_spr_db.bin"));
                if (kind == SongArtworkKind.Thumbnail && !preparedArt.Contains(root))
                {
                    foreach (var path in artwork.Keys.Where(p => Path.GetDirectoryName(p)
                        .Equals(root, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(p).StartsWith("spr_sel_pvtmb", StringComparison.OrdinalIgnoreCase)))
                        Extract(path);
                    preparedArt.Add(root);
                }
                if (kind != SongArtworkKind.Thumbnail)
                    foreach (var raw in SongArtworkService.GetRawIds(song))
                        Extract(Path.Combine(root, $"spr_sel_pv{raw}.farc"));
            }

            void Extract(string path)
            {
                if (!artwork.TryGetValue(path, out var item))
                    return;
                token.ThrowIfCancellationRequested();
                SongEditService.ValidatePathUnderRoot(Workspace, path);
                if (File.Exists(path))
                    return;
                imageZip ??= OpenZip();
                var entry = imageZip.GetEntry(item.Name);
                if (entry == null || entry.Length != item.Length)
                    throw new InvalidDataException("压缩包已变化，请重新打开。");
                Directory.CreateDirectory(root);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var input = entry.Open())
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        Copy(input, output, item.Length, token);
                    File.Move(temp, path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }

        private ZipArchive OpenZip()
        {
            var latest = new FileInfo(archive);
            if (!latest.Exists || latest.Length != original.Length ||
                latest.LastWriteTimeUtc != original.LastWriteTimeUtc || latest.CreationTimeUtc != original.CreationTimeUtc)
                throw new InvalidDataException("压缩包已变化，请重新读取曲目。");
            return ZipFile.OpenRead(archive);
        }

        internal Stream OpenIndexed(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (disposed || !audio.TryGetValue(path, out var item))
                throw new InvalidDataException("试听文件已关闭，请重新打开曲包。");
            using var zip = OpenZip();
            var entry = zip.GetEntry(item.Name);
            if (entry == null || entry.Length != item.Length)
                throw new InvalidDataException("压缩包已发生变化，请重新读取曲目。");

            // Both Vorbis seeking and WAV parsing need a seekable stream.
            // Keep only the current track, even for a multi-gigabyte pack.
            using var input = entry.Open();
            var temp = Path.Combine(Workspace, Guid.NewGuid().ToString("N") + ".preview");
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.DeleteOnClose);
            try
            {
                Copy(input, stream, entry.Length, token);
                stream.Position = 0;
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal static void Copy(Stream input, Stream output, long expected, CancellationToken token)
        {
            var buffer = new byte[65536];
            long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                total += read;
                if (total > expected)
                    throw new InvalidDataException("解压出的内容超过声明大小。");
                output.Write(buffer, 0, read);
            }
            if (total != expected)
                throw new InvalidDataException("压缩包中的文件不完整。");
        }

        public void Dispose()
        {
            lock (artLock)
            {
                if (disposed)
                    return;
                disposed = true;
                imageZip?.Dispose();
            }
            try
            {
                if (Directory.Exists(Workspace))
                    Directory.Delete(Workspace, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Global.logger?.WriteLine($"试听临时目录被占用，请稍后清理 {Workspace}。", LoggerType.Warning);
            }
        }
    }
}
