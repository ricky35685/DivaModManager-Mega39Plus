using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DivaModManager.SongPacks
{
    // Capture the state on opening the repair window. Only discovered paths
    // below the current mod are eligible. Check again after user review and
    // after the potentially long download / validation / staging steps.
    internal sealed record RepairTarget(string Mods, string Root, string Stamp)
    {
        internal string Folder => Path.GetFileName(Root);
        internal string Parent => Path.GetDirectoryName(Mods);

        internal static RepairTarget Capture(string mods, string root, CancellationToken token)
        {
            mods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mods));
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (String.IsNullOrWhiteSpace(Path.GetDirectoryName(mods)) ||
                !String.Equals(mods, Path.GetDirectoryName(root), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择模组目录下的单个曲包文件夹。");
            Guard(mods, root);
            return new RepairTarget(mods, root, Fingerprint(root, token));
        }

        internal void Verify(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Capture(Mods, Root, token) != this)
                throw new InvalidDataException("曲包在检查后有变化，请关闭修复窗口并刷新曲库。");
        }

        internal static void Guard(string root, string path)
        {
            SongEditService.ValidatePathUnderRoot(root, path);
            // Also reject dangling links, for which File.Exists is false.
            for (var file = new FileInfo(Path.GetFullPath(path)); file != null;)
            {
                if (file.LinkTarget != null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("修复路径包含链接或联接点，已停止操作。");
                if (String.Equals(file.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                    StringComparison.OrdinalIgnoreCase))
                    break;
                file = file.Directory == null ? null : new FileInfo(file.Directory.FullName);
            }
        }

        // A pack can be updated between the library scan and the moment the
        // user opens the repair dialog. Re-read the selected databases only.
        internal void VerifyLibraryEntry(LibraryPack pack, CancellationToken token)
        {
            static string[] Identity(IEnumerable<SongEntry> songs) => songs
                .Where(e => !e.IsOrphanResourceEntry && !e.IsMetadataFragment)
                .Select(e => String.Join("|", e.PvId, e.DatabasePath, e.DatabaseHash,
                    e.NewClassicsDatabasePath, e.NewClassicsDatabaseHash))
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
            var scanned = SongCatalogService.ScanModForEditing(Root, token);
            if (!Identity(pack.Songs.Select(s => s.Entry)).SequenceEqual(Identity(scanned.Entries), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("歌曲数据库与曲库中的记录已不同，请先刷新再修复。");
        }

        internal static string Fingerprint(string root, CancellationToken token, bool allContents = false,
            HashSet<string> ignore = null)
        {
            Guard(root, root);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                foreach (var f in directory.EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    if (f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("曲包中存在链接，无法安全修复。");
                    var name = Path.GetRelativePath(root, f.FullName);
                    if (f is DirectoryInfo sub)
                    {
                        pending.Push(sub);
                        if (ignore?.Contains(name) != true)
                            digest.AppendData(Encoding.UTF8.GetBytes("D " + name + "\n"));
                        continue;
                    }
                    if (ignore?.Contains(name) == true)
                        continue;
                    var file = (FileInfo)f;
                    var hash = allContents || file.Name.ToLowerInvariant() is "config.toml" or "mod.json" or
                        "mod_pv_db.txt" or "mod_nc_pv_db.txt" or "nc_db.toml" or "mod_spr_db.bin" or
                        "mod_spr_db.txt" ? FileHash(file.FullName, token) : "";
                    digest.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
                        $"F {name}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{hash}\n")));
                }
            }
            return Convert.ToHexString(digest.GetHashAndReset());
        }

        internal static string FileHash(string path, CancellationToken token)
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, n);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    internal sealed record RepairFile(string RelativePath, string OldHash, string NewHash);

    internal sealed record RepairRecord(string Folder, string Operation, DateTimeOffset Time,
        RepairFile[] Files, string Before = null, string After = null, string Library = null,
        string[] Created = null, string OriginalStamp = null, string Unchanged = null)
    {
        internal bool Whole => Before != null;
    }

    // Each transaction has its own directory outside Mods and on the same
    // volume. Undo uses the same swap in reverse, retaining the replaced files.
    internal sealed partial class RepairJournal
    {
        private const string Receipt = "repair.json";
        private readonly RepairTarget target;
        internal string DirectoryPath { get; }
        internal string Backup => Path.Combine(DirectoryPath, "before");
        internal RepairRecord Record { get; private set; }
        internal string Summary => $"{Record.Time.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {Record.Operation}" +
            (Record.Whole ? "  ·  整包" : $"  ·  {Record.Files.Length} 个文件");

        private RepairJournal(RepairTarget target, string directory, RepairRecord record)
        {
            this.target = target;
            DirectoryPath = directory;
            Record = record;
        }

        private static string BasePath(RepairTarget target)
        {
            var path = Path.Combine(target.Parent, ".DivaModManager-Backups", "Repairs");
            RepairTarget.Guard(target.Parent, path);
            if (path.StartsWith(target.Mods + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("修复备份必须位于模组目录以外。");
            return path;
        }

        private static string NewPath(RepairTarget target) =>
            Path.Combine(BasePath(target), DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) +
                "-" + Guid.NewGuid().ToString("N")[..10]);

        internal static RepairJournal Latest(RepairTarget target, bool wholeOnly = false)
        {
            var root = BasePath(target);
            if (!Directory.Exists(root))
                return null;
            EnsureComplete(target);
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal))
            {
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var file = new FileInfo(Path.Combine(folder.FullName, Receipt));
                if (!file.Exists || file.Length > 8 * 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                try
                {
                    var receipt = JsonSerializer.Deserialize<RepairRecord>(File.ReadAllBytes(file.FullName));
                    if (receipt?.Folder == target.Folder && receipt.Files != null && (!wholeOnly || receipt.Whole) &&
                        String.Equals(receipt.Library, Path.GetFileName(target.Mods), StringComparison.OrdinalIgnoreCase) &&
                        (receipt.Whole && receipt.After != null || !receipt.Whole && receipt.Files.Length > 0))
                        return new RepairJournal(target, folder.FullName, receipt);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
            }
            return null;
        }

        internal static RepairJournal ReplacePack(RepairTarget target, string directory, CancellationToken token)
        {
            var record = new RepairRecord(target.Folder, "重装曲包", DateTimeOffset.UtcNow, Array.Empty<RepairFile>(),
                RepairTarget.Fingerprint(target.Root, token, allContents: true),
                RepairTarget.Fingerprint(directory, token, allContents: true), Path.GetFileName(target.Mods),
                OriginalStamp: target.Stamp);
            var journal = new RepairJournal(target, NewPath(target), record);
            target.Verify(token);
            journal.Swap(directory, undo: false);
            return journal;
        }

        internal static RepairJournal ReplaceFiles(RepairTarget target, string operation,
            IReadOnlyList<ModConfiguration.Change> edits, IReadOnlyList<RepairAsset> assets, string sourceRoot,
            CancellationToken token)
        {
            var path = NewPath(target);
            var prepared = Path.Combine(path, "prepared");
            var files = new List<RepairFile>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            target.Verify(token);
            try
            {
                string Stage(string relative)
                {
                    token.ThrowIfCancellationRequested();
                    if (!unique.Add(relative))
                        throw new InvalidDataException("重复修复同一文件。");
                    var temp = Resolve(prepared, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(temp));
                    return temp;
                }

                foreach (var edit in edits)
                {
                    var relative = Path.GetRelativePath(target.Root, edit.Path);
                    var dest = Resolve(target.Root, relative);
                    if (!File.ReadAllBytes(dest).AsSpan().SequenceEqual(edit.Before))
                        throw new InvalidDataException("配置或数据库已变化，请重新检查。");
                    var temp = Stage(relative);
                    File.WriteAllBytes(temp, edit.After);
                    files.Add(new RepairFile(relative, Convert.ToHexString(SHA256.HashData(edit.Before)),
                        Convert.ToHexString(SHA256.HashData(edit.After))));
                }
                foreach (var asset in assets)
                {
                    var relative = asset.RelativePath;
                    var dest = Resolve(target.Root, relative);
                    RepairTarget.Guard(sourceRoot, asset.SourcePath);
                    var temp = Stage(relative);
                    using (var input = File.OpenRead(asset.SourcePath))
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        PreviewArchive.Copy(input, output, input.Length, token);
                    files.Add(new RepairFile(relative,
                        File.Exists(dest) ? RepairTarget.FileHash(dest, token) : null, RepairTarget.FileHash(temp, token)));
                }

                if (files.Count == 0)
                    throw new InvalidOperationException("没有选中需要修复的文件。");
                var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    var dir = Path.GetDirectoryName(Resolve(target.Root, file.RelativePath));
                    while (!Directory.Exists(dir) && !String.IsNullOrEmpty(dir) &&
                        !String.Equals(target.Root, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        created.Add(Path.GetRelativePath(target.Root, dir));
                        dir = Path.GetDirectoryName(dir);
                    }
                }
                var ignored = files.Select(f => f.RelativePath).Concat(created).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var journal = new RepairJournal(target, path,
                    new RepairRecord(target.Folder, operation, DateTimeOffset.UtcNow, files.ToArray(),
                        Library: Path.GetFileName(target.Mods), Created: created.OrderByDescending(p => p.Length).ToArray(),
                        OriginalStamp: target.Stamp, Unchanged: RepairTarget.Fingerprint(target.Root, token, ignore: ignored)));
                target.Verify(token);
                journal.CheckFiles(prepared, false, token);
                token.ThrowIfCancellationRequested();
                journal.Swap(prepared, undo: false);
                return journal;
            }
            finally
            {
                // Only disposable staging data. Original files are always kept
                // separately, including in the event of a failed rollback.
                try { if (Directory.Exists(prepared)) Directory.Delete(prepared, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private void Begin()
        {
            EnsureComplete(target);
            RepairTarget.Guard(target.Parent, DirectoryPath);
            Directory.CreateDirectory(DirectoryPath);
            // A missing-file-only fix also needs a stable, openable backup
            // location. Whole-folder swaps create it by moving the old pack.
            if (!Record.Whole)
                Directory.CreateDirectory(Backup);
            SavePending();
        }

        private void SavePending()
        {
            var temp = Path.Combine(DirectoryPath, "writing.json");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, Record);
                stream.Flush(true);
            }
            File.Move(temp, Path.Combine(DirectoryPath, Pending), true);
        }

        private static string Resolve(string root, string relative)
        {
            if (String.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
                relative.Split('/', '\\').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("无效的修复文件路径。");
            var path = Path.GetFullPath(Path.Combine(root, relative));
            var name = Path.GetFileName(path).ToLowerInvariant();
            if (name is not ("mod_pv_db.txt" or "mod_nc_pv_db.txt") &&
                !relative.Equals("config.toml", StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(name) is not (".ogg" or ".oga" or ".wav" or ".mp4" or ".usm" or ".dsc" or ".farc"))
                throw new InvalidDataException($"该文件不能单独修复。{name}");
            RepairTarget.Guard(root, path);
            return path;
        }

        private void CheckFiles(string incoming, bool undo, CancellationToken token)
        {
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in Record.Files)
            {
                token.ThrowIfCancellationRequested();
                if (change == null || !unique.Add(change.RelativePath) || String.IsNullOrEmpty(change.NewHash))
                    throw new InvalidDataException("修复记录不完整。");
                Check(target.Root, undo ? change.NewHash : change.OldHash);
                Check(incoming, undo ? change.OldHash : change.NewHash);
                void Check(string root, string hash)
                {
                    var path = Resolve(root, change.RelativePath);
                    if (hash == null ? File.Exists(path) || Directory.Exists(path) :
                        !File.Exists(path) || RepairTarget.FileHash(path, token) != hash)
                        throw new InvalidDataException($"文件有变化，未执行替换。{change.RelativePath}");
                }
            }
        }

        internal void Undo(CancellationToken token)
        {
            target.Verify(token);
            RepairTarget.Guard(target.Parent, Backup);
            var current = Latest(target);
            if (current?.DirectoryPath != DirectoryPath ||
                JsonSerializer.Serialize(current.Record) != JsonSerializer.Serialize(Record))
                throw new InvalidDataException("修复记录已变化，请重新打开修复窗口。");
            if (Record.Whole)
            {
                if (RepairTarget.Fingerprint(target.Root, token, allContents: true) != Record.After ||
                    RepairTarget.Fingerprint(Backup, token, allContents: true) != Record.Before)
                    throw new InvalidDataException("修复后曲包或备份已有改动，为避免覆盖，请先手动核对。");
            }
            else
            {
                if (target.Stamp != Record.After)
                    throw new InvalidDataException("修复后曲包已有改动，不能用原记录撤销当前版本。请先查看备份。");
                CheckFiles(Backup, true, token);
            }
            token.ThrowIfCancellationRequested();
            Swap(Backup, undo: true);
        }

        // Don't observe cancellation after the first rename. Finish the
        // transaction or restore the previous paths before returning.
        private void Swap(string incoming, bool undo)
        {
            var outgoing = undo ? Path.Combine(DirectoryPath, "after") : Backup;
            RepairTarget.Guard(target.Parent, outgoing);
            var marker = Path.Combine(DirectoryPath, undo ? UndoPending : Pending);
            if (undo)
                File.Move(Path.Combine(DirectoryPath, Receipt), marker);
            else
                Begin();
            var moves = new Stack<(string From, string To)>();
            var created = new Stack<string>();
            try
            {
                if (Record.Whole)
                {
                    Move(target.Root, outgoing);
                    Move(incoming, target.Root);
                }
                else
                {
                    foreach (var file in Record.Files)
                    {
                        var current = Resolve(target.Root, file.RelativePath);
                        if (undo || file.OldHash != null)
                            Move(current, Resolve(outgoing, file.RelativePath));
                        if (!undo || file.OldHash != null)
                            Move(Resolve(incoming, file.RelativePath), current);
                    }
                }
                if (!Record.Whole && !undo)
                {
                    Record = Record with { After = RepairTarget.Fingerprint(target.Root, CancellationToken.None) };
                    SavePending();
                }
                File.Move(marker, Path.Combine(DirectoryPath, undo ? "undone.json" : Receipt));
            }
            catch (Exception ex)
            {
                var failed = false;
                while (moves.TryPop(out var move))
                {
                    try { Rename(move.To, move.From); }
                    catch { failed = true; }
                }
                foreach (var dir in created)
                {
                    try { Directory.Delete(dir, false); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (!failed)
                {
                    try { File.Move(marker, Path.Combine(DirectoryPath, undo ? Receipt : "aborted.json")); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
                }
                if (failed)
                    throw new IOException($"回滚未完成。请保留曲包目录并核对备份 {DirectoryPath}", ex);
                throw new IOException($"修复未完成，已回滚本次改动。{UserErrorMessage.From(ex)}", ex);
            }
            if (undo)
                RemoveNewEmptyFolders(target.Root, Record);

            void Move(string from, string to)
            {
                var parent = Path.GetDirectoryName(to);
                if (!Directory.Exists(parent))
                {
                    var missing = new Stack<string>();
                    for (var dir = parent; !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                    {
                        if (String.IsNullOrEmpty(dir))
                            throw new IOException("找不到曲包所在磁盘。");
                        missing.Push(dir);
                    }
                    Directory.CreateDirectory(parent);
                    foreach (var dir in missing)
                        created.Push(dir);
                }
                Rename(from, to);
                moves.Push((from, to));
            }
            void Rename(string from, string to)
            {
                if (Record.Whole)
                    SongEditService.MovePackageDirectory(from, to);
                else
                    File.Move(from, to);
            }
        }
    }
}
