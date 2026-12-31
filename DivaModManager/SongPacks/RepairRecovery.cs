using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.SongPacks
{
    internal sealed record InterruptedRepair(string Mods, string DirectoryPath, RepairRecord Record, bool Undo)
    {
        internal string Label => $"{Record.Folder}  ·  {(Undo ? "撤销" : "")}{Record.Operation}  ·  {Record.Time.ToLocalTime():yyyy-MM-dd HH:mm}";
    }

    internal sealed partial class RepairJournal
    {
        private const string Pending = "pending.json";
        private const string UndoPending = "undo-pending.json";

        private static void RemoveNewEmptyFolders(string root, RepairRecord record)
        {
            foreach (var relative in (record.Created ?? Array.Empty<string>()).OrderByDescending(d => d?.Length))
            {
                try
                {
                    if (String.IsNullOrWhiteSpace(relative) ||
                        !record.Files.Any(f => f.RelativePath.StartsWith(relative + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var directory = Path.Combine(root, relative);
                    RepairTarget.Guard(root, directory);
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, recursive: false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
            }
        }

        // Read markers independently of the song list. An interrupted folder
        // swap can temporarily leave the installed directory absent entirely.
        internal static IReadOnlyList<InterruptedRepair> Interrupted(string mods, CancellationToken token)
        {
            mods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mods));
            var list = new List<InterruptedRepair>();
            if (String.IsNullOrEmpty(Path.GetDirectoryName(mods)))
                return list;
            var root = BasePath(new RepairTarget(mods, "", ""));
            if (!Directory.Exists(root))
                return list;
            foreach (var item in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.Name))
            {
                token.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                foreach (var undo in new[] { false, true })
                {
                    var marker = Path.Combine(item.FullName, undo ? UndoPending : Pending);
                    var file = new FileInfo(marker);
                    if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 8 * 1024 * 1024)
                        continue;
                    try
                    {
                        var value = JsonSerializer.Deserialize<RepairRecord>(File.ReadAllBytes(marker));
                        if (value?.Files == null || String.IsNullOrWhiteSpace(value.Folder) ||
                            value.Folder is "." or ".." || value.Folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                            !String.Equals(value.Library, Path.GetFileName(mods), StringComparison.OrdinalIgnoreCase))
                            continue;
                        list.Add(new InterruptedRepair(mods, item.FullName, value, undo));
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
                }
            }
            return list;
        }

        private static void EnsureComplete(RepairTarget target)
        {
            if (Interrupted(target.Mods, default).Any(p =>
                String.Equals(p.Record.Folder, target.Folder, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("此曲包有未完成的修复，请先在曲包管理下方选择「中断恢复」。");
        }

        // The only sources are the known original files, moved aside before
        // the interruption. Never copy arbitrary files from a backup folder.
        internal static string Recover(InterruptedRepair request, CancellationToken token)
        {
            var current = Interrupted(request.Mods, token).FirstOrDefault(p => p.DirectoryPath == request.DirectoryPath);
            if (current == null || current.Undo != request.Undo ||
                JsonSerializer.Serialize(current.Record) != JsonSerializer.Serialize(request.Record))
                throw new InvalidDataException("中断记录已变化，请刷新。");
            var record = current.Record;
            var root = Path.Combine(current.Mods, record.Folder);
            RepairTarget.Guard(current.Mods, root);
            var journal = current.DirectoryPath;
            var undo = current.Undo;
            var saved = Path.Combine(journal, undo ? "after" : "before");
            var displaced = Path.Combine(journal, undo ? "before" : "interrupted");
            RepairTarget.Guard(journal, saved);
            RepairTarget.Guard(journal, displaced);
            var actions = new List<(string From, string To)>();
            const string changed = "文件或备份状态与中断记录不符，已停止恢复。请打开备份核对。";
            if (record.Whole)
                Plan(root, saved, displaced, record.Before, record.After);
            else
            {
                if (record.Files.Length == 0 || record.Files.Any(f => f == null || f.NewHash == null))
                    throw new InvalidDataException(changed);
                var ignore = record.Files.Select(f => f.RelativePath).Concat(record.Created ?? Array.Empty<string>())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (record.Unchanged != RepairTarget.Fingerprint(root, token, ignore: ignore))
                    throw new InvalidDataException(changed);
                var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in record.Files)
                {
                    if (!unique.Add(f.RelativePath))
                        throw new InvalidDataException(changed);
                    Plan(Resolve(root, f.RelativePath), Resolve(saved, f.RelativePath), Resolve(displaced, f.RelativePath),
                        f.OldHash, f.NewHash);
                }
            }
            token.ThrowIfCancellationRequested();
            // All moves are reversible and non-overwriting. If a file becomes
            // locked mid-recovery, the marker remains and retry resumes safely.
            foreach (var move in actions)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(move.To));
                if (record.Whole)
                    SongEditService.MovePackageDirectory(move.From, move.To);
                else
                    File.Move(move.From, move.To);
            }
            if (!undo && !record.Whole)
                RemoveNewEmptyFolders(root, record);
            File.Move(Path.Combine(journal, undo ? UndoPending : Pending),
                Path.Combine(journal, undo ? Receipt : "aborted.json"));
            return root;

            void Plan(string installed, string old, string other, string before, string after)
            {
                var wanted = undo ? after : before;
                var incoming = undo ? before : after;
                bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
                string Read(string path) => record.Whole ?
                    RepairTarget.Fingerprint(path, token, allContents: true) : RepairTarget.FileHash(path, token);
                if (Exists(old))
                {
                    if (Read(old) != wanted)
                        throw new InvalidDataException(changed);
                }
                else if (wanted != null)
                {
                    if (!Exists(installed) || Read(installed) != wanted)
                        throw new InvalidDataException(changed);
                    return;
                }
                if (Exists(installed))
                {
                    if (Read(installed) != incoming || Exists(other))
                        throw new InvalidDataException(changed);
                    actions.Add((installed, other));
                }
                if (wanted != null)
                    actions.Add((old, installed));
            }
        }
    }
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal Task<SongEditResult> RecoverRepairAsync(InterruptedRepair request, CancellationToken token) =>
            RunLockedAsync(() =>
            {
                CheckGameStopped(new RepairTarget(request.Mods, "", ""));
                var root = RepairJournal.Recover(request, token);
                return SongEditResult.Succeeded("已恢复到中断操作之前，备份和替换下来的文件已保留。",
                    request.DirectoryPath, root);
            }, token);
    }
}
