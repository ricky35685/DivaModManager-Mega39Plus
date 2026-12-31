using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.Batch
{
    internal static class BatchRepairAssets
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private sealed record Gap(int Pv, string Relative, bool Declared);

        internal static Task<BatchResult> RunAsync(LibraryPack pack, SongPackRow row, Func<PackDownloadClient> clients,
            IProgress<string> progress, CancellationToken token, Func<string, Task<bool>> confirmDrive = null) =>
            Task.Run(async () =>
            {
                try
                {
                    return await RepairAsync(pack, row, clients, progress, token, confirmDrive);
                }
                catch (InvalidDataException ex) { return BatchResult.FromValidation(ex); }
                catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is InvalidOperationException)
                {
                    return BatchResult.Fail(UserErrorMessage.From(ex));
                }
            }, token);

        private static async Task<BatchResult> RepairAsync(LibraryPack pack, SongPackRow row, Func<PackDownloadClient> clients,
            IProgress<string> progress, CancellationToken token, Func<string, Task<bool>> confirmDrive)
        {
            token.ThrowIfCancellationRequested();
            if (row?.Preference.Ignored == true)
                return BatchResult.Skip("已忽略此曲包，未检查在线来源。");
            if (pack == null || pack.Songs.Count == 0)
                return BatchResult.Review("未识别到歌曲，需先检查曲包目录和挂载设置。");
            if (!pack.Has(SongConcern.Selection | SongConcern.Artwork))
                return BatchResult.Skip("未发现需补齐的歌曲资源。");

            var mods = Path.GetDirectoryName(pack.Root);
            // Most authors do not ship every kind of picture. Avoid walking
            // the full install just because a thumbnail or background is absent.
            if (!pack.Has(SongConcern.Selection))
            {
                var missing = pack.Songs.Select(s => s.Entry).Where(e =>
                    !e.JacketExists && !e.BackgroundExists && e.ArtworkPaths.Count != 0).ToArray();
                if (missing.Length == 0 || !missing.Any(e => e.CoverExists) &&
                    !Directory.Exists(Path.Combine(Path.GetDirectoryName(mods), ".DivaModManager-Backups")) &&
                    !missing.Select(e => e.ContentRoot).Distinct(Names)
                        .Any(root => File.Exists(Path.Combine(root, "rom", "2d", "mod_spr_db.bin"))))
                    return NoDownload(null);
            }
            var target = RepairTarget.Capture(mods, pack.Root, token);
            var latest = RepairJournal.Latest(target, wholeOnly: true);
            var gaps = FindGaps(pack, token, out var uncertain);
            if (gaps.Count == 0)
                return uncertain != null ? BatchResult.Review(uncertain) : BatchResult.Skip("未发现可安全补齐的文件。");

            var needsSource = gaps.Values.Any(g => g.Declared);
            var backupRoot = Path.Combine(target.Parent, ".DivaModManager-Backups", "SongPacks");
            if (!needsSource && latest?.Record.Whole != true && !Directory.Exists(backupRoot))
                return NoDownload(uncertain);
            target.VerifyLibraryEntry(pack, token);
            var current = LocalSongPack.Read(pack.Root);
            if (current == null || current.ManifestOnly || !LocalSongPack.SameVersion(current.Version, pack.Version))
                return BatchResult.Review("本地版本缺失或已变化，请先核对完整包。");
            if (DriveLink.LooksPartial(current.Name) || DriveLink.LooksPartial(current.Folder))
                return BatchResult.Review("当前目录疑似补丁，请先核对基础曲包。");
            if (SongEditService.HasRepairCode(target.Root))
                return BatchResult.Review("本地曲包含插件、脚本或可执行文件，请手动核对。");

            string issue = null;
            foreach (var backup in Backups(target, latest, backupRoot, token))
            {
                token.ThrowIfCancellationRequested();
                RepairComparison review;
                try
                {
                    RepairTarget.Guard(target.Parent, Path.Combine(backup, "config.toml"));
                    RepairTarget.Guard(target.Parent, Path.Combine(backup, "mod.json"));
                    var saved = LocalSongPack.Read(backup);
                    if (saved == null || !LocalSongPack.SameVersion(current.Version, saved.Version) ||
                        saved.PageId != 0 && row?.Release != null && !row.Release.MatchesId(saved.PageId) ||
                        !gaps.Values.Any(g => HasFile(backup, g.Relative, token)))
                        continue;
                    if (backup == latest?.Backup &&
                        RepairTarget.Fingerprint(backup, token, allContents: true) != latest.Record.Before)
                    {
                        issue = "整包备份的内容已变化，请先核对备份。";
                        continue;
                    }
                    progress?.Report("正在核对同版本本地备份…");
                    review = SongEditService.CompareRepairPack(target, pack, backup, null, progress, token);
                }
                catch (Exception ex) when (ModLoader.IsConfigError(ex))
                {
                    issue = UserErrorMessage.From(ex);
                    continue;
                }
                using (review)
                {
                    issue = Select(review, gaps, token, out var files);
                    if (issue == null)
                        return await ApplyAsync(review, files, "本地备份", progress, token);
                }
            }

            if (!needsSource)
                return NoDownload(uncertain ?? issue);
            var reason = NetworkBlock(row, current, clients);
            if (reason != null)
                return BatchResult.Review(issue ?? reason);
            if (PackLinkMatcher.VerifyIdentity(row, pack.Root, token) is { } changed)
                return BatchResult.Review(changed);
            target.Verify(token);
            using var client = clients();
            var source = await BatchPackSource.ResolveAsync(row, client, token);
            if (source.Link == null)
                return BatchResult.Review(source.Reason ?? "没有可用的同版本完整包。");
            var provider = source.Link.Provider;
            progress?.Report($"正在从 {provider} 下载完整包，只补齐已确认的缺损文件…");
            var declined = false;
            string confirmedName = null;
            async Task<bool> Confirm(string description)
            {
                token.ThrowIfCancellationRequested();
                var display = String.IsNullOrWhiteSpace(description) ? source.Source.FileName : description.Trim();
                confirmedName = BatchPackSource.FileFromWarning(display);
                declined = confirmDrive == null || !source.MatchesDownload(confirmedName, current.Version) ||
                    !await confirmDrive($"{pack.Name}\n{display}");
                return !declined;
            }
            try
            {
                using var archive = await client.DownloadAsync(source.Link, mods, Confirm, new Transfer(progress), token);
                token.ThrowIfCancellationRequested();
                if (!source.MatchesDownload(archive.Name, current.Version) ||
                    confirmedName != null && !Names.Equals(confirmedName, archive.Name))
                    return BatchResult.Review("下载的文件名、版本或完整包标记不符，请手动核对。");
                var remote = new RepairSource(row.Release, source.Source, "已关联同版本", true);
                using var review = SongEditService.CompareRepairPack(target, pack, archive.FilePath, remote, progress, token);
                issue = Select(review, gaps, token, out var files);
                if (issue != null)
                    return BatchResult.Review(issue);
                return await ApplyAsync(review, files, provider, progress, token);
            }
            catch (OperationCanceledException) when (declined && !token.IsCancellationRequested)
            {
                return BatchResult.Review("Google Drive 需要单独确认此文件，已跳过本次下载。");
            }
        }

        private static BatchResult NoDownload(string issue) => issue != null ? BatchResult.Review(issue) :
            BatchResult.Skip("未发现明确缺损的资源。未登记的封面或共享图集不会触发下载。");

        private static string NetworkBlock(SongPackRow row, LocalSongPack current, Func<PackDownloadClient> clients)
        {
            if (row == null || clients == null || row.Release == null || row.Unavailable || row.Skipped)
                return "未找到可自动使用的同版本来源，请在曲包修复中选择完整包。";
            if (row.Preference.Pending != null)
                return "已存在待导入版本，请先核对该版本的来源。";
            if (row.Local != current || current.PageId != 0 && !row.Release.MatchesId(current.PageId) ||
                (current.PageId == 0 || !String.IsNullOrWhiteSpace(row.Preference.LinkedFolder)) &&
                    !Names.Equals(row.Preference.LinkedFolder, current.Folder))
                return "曲包与发布页没有唯一且有效的关联，请先核对来源。";
            if (!LocalSongPack.SameVersion(row.Release.Version, current.Version))
                return "发布页与本地版本不同或未填写版本，不会自动混用文件。";
            return null;
        }

        private sealed class Transfer(IProgress<string> progress) : IProgress<PackTransferProgress>
        {
            public void Report(PackTransferProgress value) => progress?.Report(value.Name + "  ·  " + value.Summary);
        }

        private static async Task<BatchResult> ApplyAsync(RepairComparison review, RepairAsset[] files,
            string label, IProgress<string> progress, CancellationToken token)
        {
            progress?.Report($"正在备份并补齐 {files.Length} 个文件…");
            var result = await new SongEditService().ApplyRepairAsync(review.Target, review.Original,
                new RepairSelection(review, files), token);
            return result.Success
                ? BatchResult.Done($"已从{label}补齐 {files.Length} 个文件，可在曲包修复中撤销。", result.BackupPath)
                : BatchResult.Fail(result.Message, result.BackupPath);
        }

        private static IEnumerable<string> Backups(RepairTarget target, RepairJournal latest, string root, CancellationToken token)
        {
            if (latest?.Record.Whole == true)
                yield return latest.Backup;
            RepairTarget.Guard(target.Parent, root);
            if (!Directory.Exists(root))
                yield break;
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.Name))
            {
                token.ThrowIfCancellationRequested();
                var candidate = Path.Combine(folder.FullName, target.Folder);
                if (!folder.Attributes.HasFlag(FileAttributes.ReparsePoint) && Directory.Exists(candidate))
                    yield return candidate;
            }
        }

        // DSC and movie overrides can legitimately use a nonstandard header.
        // Require both the fresh library finding and the same conservative
        // on-disk test as the interactive repair planner.
        private static Dictionary<string, Gap> FindGaps(LibraryPack pack, CancellationToken token, out string uncertain)
        {
            uncertain = null;
            var result = new Dictionary<string, Gap>(Names);
            var artwork = new SongArtworkService(String.Empty);
            var indexes = new Dictionary<string, IReadOnlyDictionary<string, int>>(Names);
            var owners = Owners(pack, token, artworkOnly: !pack.Has(SongConcern.Selection));
            foreach (var (key, owner) in owners)
            {
                token.ThrowIfCancellationRequested();
                var (song, path) = owner;
                if (song == null)
                {
                    uncertain = "同一资源由多首歌曲共用，请手动核对。";
                    continue;
                }
                var e = song.Entry;
                if (e.IsOrphanResourceEntry || e.IsMetadataFragment || !song.Has(SongConcern.Selection | SongConcern.Artwork))
                    continue;
                if (song.Shadowed || e.HasSongPatches || e.HasIdConflict || e.IsSongPatch || e.HasStockExtension ||
                    e.IsMega39PlusOfficialPvId || e.Format == SongFormat.AdditionalDifficulty)
                {
                    uncertain = "存在补丁、官曲引用或加载冲突，请先核对来源和加载顺序。";
                    continue;
                }
                var exists = File.Exists(path);
                bool declared = true;
                if (Path.GetExtension(path).Equals(".farc", StringComparison.OrdinalIgnoreCase))
                {
                    if (e.JacketExists || e.BackgroundExists ||
                        e.ArtworkPaths.Any(other => !Names.Equals(path, other) && File.Exists(other)))
                        continue;
                    var index = Path.Combine(e.ContentRoot, "rom", "2d", "mod_spr_db.bin");
                    if (!indexes.TryGetValue(index, out var archiveOwners))
                        indexes[index] = archiveOwners = File.Exists(index)
                            ? artwork.SingleArchiveOwners(pack.Root, index, token) : null;
                    if (archiveOwners != null && archiveOwners.GetValueOrDefault(Path.GetFileNameWithoutExtension(path)) != e.PvId)
                    {
                        uncertain = "图片索引没有唯一指向本曲的独立图档，请手动核对。";
                        continue;
                    }
                    if (exists && !artwork.IsDamagedSingleArchive(e, path, token))
                        continue;
                    declared = exists || archiveOwners != null;
                }
                else if (!song.Has(SongConcern.Selection) || exists && !RepairAssets.IsDamaged(path, token))
                    continue;
                result.Add(key, new Gap(e.PvId, Path.GetRelativePath(pack.Root, path), declared));
            }
            return result;
        }

        // The loader supports an MP4/USM fallback. Treat them as the same
        // target when counting owners but preserve the real name on disk.
        private static string Key(string path) =>
            Path.GetExtension(path).Equals(".usm", StringComparison.OrdinalIgnoreCase)
                ? Path.ChangeExtension(path, ".mp4") : path;

        private static bool HasFile(string root, string relative, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(root, relative);
            RepairTarget.Guard(root, path);
            if (File.Exists(path))
                return true;
            if (!Key(relative).EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                return false;
            var fallback = Path.ChangeExtension(path, Names.Equals(Path.GetExtension(path), ".usm") ? ".mp4" : ".usm");
            RepairTarget.Guard(root, fallback);
            return File.Exists(fallback);
        }

        private static Dictionary<string, (LibrarySong Song, string Path)> Owners(LibraryPack pack, CancellationToken token,
            bool artworkOnly = false)
        {
            var owners = new Dictionary<string, (LibrarySong, string)>(Names);
            foreach (var song in pack.Songs)
            {
                token.ThrowIfCancellationRequested();
                foreach (var path in RepairAssets.LocalPaths(song.Entry, artworkOnly))
                {
                    var key = Key(Path.GetRelativePath(pack.Root, path));
                    if (!owners.TryAdd(key, (song, path)))
                        owners[key] = default;
                }
            }
            return owners;
        }

        private static string Select(RepairComparison review, Dictionary<string, Gap> gaps,
            CancellationToken token, out RepairAsset[] files)
        {
            files = Array.Empty<RepairAsset>();
            if (!review.SameVersion)
                return "来源与本地配置版本不同，已保留原文件。";
            if (review.HasCode)
                return "来源含插件、脚本或可执行文件，请手动核对。";
            if (!review.CanReplace)
                return review.Blocked;
            if (review.Added.Length > 0 || review.Removed.Length > 0 || review.Overlaps.Length > 0 ||
                !Names.Equals(review.Original.Name, review.Incoming.Name) ||
                !Names.Equals(review.Original.Author, review.Incoming.Author))
                return "曲包名称、作者或 PV 清单不一致，或与其他启用包共用 PV，请手动核对。";

            var incoming = Owners(review.Incoming, token);
            var local = review.Original.Songs.ToLookup(s => s.Entry.PvId);
            var matchingIndexes = new Dictionary<string, bool>(Names);
            var selected = new List<RepairAsset>();
            foreach (var asset in review.Assets)
            {
                token.ThrowIfCancellationRequested();
                var key = Key(asset.RelativePath);
                if (!gaps.TryGetValue(key, out var gap) || gap.Pv != asset.PvId ||
                    !incoming.TryGetValue(key, out var owner) || owner.Song?.Entry.PvId != asset.PvId ||
                    owner.Song.Entry.IsSongPatch || owner.Song.Entry.HasStockExtension)
                    continue;
                var entries = local[asset.PvId].ToArray();
                if (entries.Length != 1 || !Names.Equals(owner.Song.Entry.SongName, entries[0].Entry.SongName))
                    continue;
                if (asset.RelativePath.EndsWith(".farc", StringComparison.OrdinalIgnoreCase))
                {
                    var index = Path.Combine(Path.GetDirectoryName(asset.SourcePath), "mod_spr_db.bin");
                    var installed = Path.Combine(entries[0].Entry.ContentRoot, "rom", "2d", "mod_spr_db.bin");
                    if (!matchingIndexes.TryGetValue(installed, out var matches))
                        matchingIndexes[installed] = matches = File.Exists(installed)
                            ? File.Exists(index) && RepairTarget.FileHash(installed, token) == RepairTarget.FileHash(index, token)
                            : !File.Exists(index);
                    if (!matches)
                        continue;
                }
                selected.Add(asset);
            }
            if (selected.Count == 0 || selected.Count(a => gaps[Key(a.RelativePath)].Declared) < gaps.Values.Count(g => g.Declared))
                return "来源缺少已确认的文件，或资源由多首歌曲共用，请手动核对。";
            files = selected.ToArray();
            return null;
        }
    }
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal static bool HasRepairCode(string root) => HasExecutableFiles(root);
    }
}
