using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivaModManager.SongPacks
{
    // Applies the "download one song" operation after a complete archive has
    // been downloaded and extracted into an isolated staging directory. The
    // original archive is never modified. Package metadata and database files
    // remain available to the normal importer, while files belonging only to
    // other songs are removed from the staging copy.
    internal static class SongSingleDownloadFilter
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        internal sealed record Result(int PvId, int RemovedFiles, int KeptFiles, int RemovedDatabaseRecords);

        internal static Result Apply(string packageRoot, int pvId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(packageRoot) || pvId <= 0)
                throw new ArgumentException("请先选择有效的歌曲。", nameof(pvId));
            token.ThrowIfCancellationRequested();
            var input = Path.GetFullPath(packageRoot);
            var roots = SongEditService.FindPackageRoots(input, token);
            if (roots.Count == 0)
                throw new InvalidDataException("没有找到曲包配置与歌曲数据库，无法提取单曲。");

            // A multi-pack download can contain several independent config.toml
            // roots. Keep only the root that declares the selected PV, since a
            // single-song install must not leave unrelated packs in the folder.
            var selectedRoots = new List<(string Root, SongEntry Song)>();
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                var scan = SongCatalogService.ScanPackForPreview(root, token, directOnly: true);
                var matches = scan.Entries.Where(entry => !entry.IsMetadataFragment &&
                    !entry.IsOrphanResourceEntry && entry.PvId == pvId).ToArray();
                if (matches.Length > 1)
                    throw new InvalidDataException($"PV {pvId} 在曲包中出现了多个声明，无法安全提取单曲。");
                if (matches.Length == 1)
                    selectedRoots.Add((root, matches[0]));
            }
            if (selectedRoots.Count == 0)
                throw new InvalidDataException($"压缩包中没有找到 PV {pvId}，无法提取单曲。");
            if (selectedRoots.Count > 1)
                throw new InvalidDataException($"PV {pvId} 同时出现在多个子曲包中，请先选择具体曲包。");

            var selected = selectedRoots[0];
            var keep = new HashSet<string>(Names);
            AddKeep(keep, selected.Root, "config.toml");
            AddKeep(keep, selected.Root, "mod.json");
            foreach (var path in selected.Song.ReferencedAssetPaths ?? Array.Empty<string>())
            {
                token.ThrowIfCancellationRequested();
                if (!String.IsNullOrWhiteSpace(path) && IsUnder(selected.Root, path))
                    keep.Add(Path.GetFullPath(path));
            }

            // Keep every database file in the selected content roots. Database
            // pruning is deliberately left to the importer, which validates
            // and rewrites records atomically. Removing a database here could
            // otherwise leave an unreadable partial file after cancellation.
            var databaseFiles = new List<string>();
            foreach (var file in EnumerateFiles(selected.Root, token))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(selected.Root, file);
                var name = Path.GetFileName(file);
                if (name.Equals("config.toml", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("mod.json", StringComparison.OrdinalIgnoreCase) ||
                    IsDatabaseFile(relative))
                    keep.Add(file);
                if (IsSongDatabaseFile(relative))
                    databaseFiles.Add(file);
            }

            var removedDatabaseRecords = 0;
            foreach (var database in databaseFiles)
            {
                token.ThrowIfCancellationRequested();
                var original = File.ReadAllText(database);
                var name = Path.GetFileName(database);
                string updated;
                int recordCount;
                if (name.Equals("nc_db.toml", StringComparison.OrdinalIgnoreCase))
                    updated = SongEditService.KeepOnlyNewClassicsSong(original, pvId, out recordCount);
                else
                    updated = SongEditService.KeepOnlyPvRecord(original, pvId, out recordCount);
                if (!String.Equals(original, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(database, updated);
                    removedDatabaseRecords += recordCount;
                }
            }

            // Delete files from the selected root's content directories. Files
            // outside rom/ are metadata supplied by the author and are kept so
            // that licences and installation notes survive the operation.
            var removed = 0;
            var kept = 0;
            foreach (var file in EnumerateFiles(selected.Root, token).ToArray())
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(selected.Root, file);
                if (!IsUnderRom(relative) || keep.Contains(file))
                {
                    kept++;
                    continue;
                }
                File.Delete(file);
                removed++;
            }

            // Remove empty directories below the package root. Never follow a
            // reparse point and never remove the package root itself.
            foreach (var directory in Directory.EnumerateDirectories(selected.Root, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }

            // A multi-pack archive is reduced to the selected package root.
            foreach (var root in roots.Where(root => !PathEquals(root, selected.Root)).ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (IsUnder(input, root) && Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                    removed++;
                }
            }
            return new Result(pvId, removed, kept, removedDatabaseRecords);
        }

        private static IEnumerable<string> EnumerateFiles(string root, CancellationToken token)
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                token.ThrowIfCancellationRequested();
                yield return Path.GetFullPath(file);
            }
        }

        private static bool IsDatabaseFile(string relative)
        {
            var name = Path.GetFileName(relative);
            return name.Equals("mod_pv_db.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("mod_nc_pv_db.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nc_db.toml", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("mod_spr_db.bin", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSongDatabaseFile(string relative)
        {
            var name = Path.GetFileName(relative);
            return name.Equals("mod_pv_db.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("mod_nc_pv_db.txt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nc_db.toml", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnderRom(string relative)
        {
            var normalized = relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            return normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.Equals("rom", StringComparison.OrdinalIgnoreCase));
        }

        private static void AddKeep(ISet<string> keep, string root, string name) =>
            keep.Add(Path.GetFullPath(Path.Combine(root, name)));

        private static bool IsUnder(string root, string path)
        {
            if (!Path.IsPathFullyQualified(path))
                return false;
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(path);
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathEquals(string left, string right) =>
            String.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
    }
}
