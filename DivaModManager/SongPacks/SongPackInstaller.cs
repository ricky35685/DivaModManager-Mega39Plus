using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager.SongPacks
{
    internal sealed record PackInspection(string Name, string Author, string ConfigVersion,
        string Folder, int Total, int Added, int Removed, string BackupPath, bool HasPlugin, int PageId = 0,
        bool HasDeclaredName = true, string ReviewNotes = null)
    {
        // The user already chose "download and install". Only ask again if we
        // cannot safely identify this exact release, or the change needs review.
        internal string ReviewReason(SongPackRow row, PackSource source = null)
        {
            if (HasPlugin || Removed > 0 || !String.IsNullOrEmpty(ReviewNotes))
                return "安装前请核对以下变更。";
            if (DriveLink.LooksPartial(Name))
                return "包名疑似补丁，请确认这是可独立安装的完整包。";
            if (source?.OlderThan(row.Release) == true)
                return "另一站点的更新日期更晚。请确认这个文件对应哪个版本。";
            if (row.DateOnlyReminder)
                return "仅旧版元数据日期较早，无法确认版本落后。请核对是否需要重装。";
            // DMA generally publishes a dated file rather than an explicit version.
            var datedPost = source is { IsDiva: true, OnSite: true } && row.Release.HasDiva &&
                String.IsNullOrWhiteSpace(row.Release.Version);
            if (!datedPost && !LocalSongPack.SameVersion(ConfigVersion, row.Release.Version))
                return "包内版本与作者发布的版本不一致或缺失，请核对实际版本。";
            if (row.Preference.Pending is PendingPack pending && !row.Release.MatchesStamp(pending.Revision.Stamp))
                return "你之前还下载过其他版本，请核对本次记录。";
            if (row.Installed && (!row.UpdateAvailable || SongPackRow.CompareVersions(row.Local?.Version, ConfigVersion) > 0))
                return "可能会重装或降级现有曲包，请核对版本。";
            if (!row.MatchesPage(PageId) && (!HasDeclaredName || !SameName(Name, row.Local?.Name ?? row.Title)))
                return "包内名称与所选曲包不同，请核对安装目标。";
            return null;
        }

        private static bool SameName(string left, string right)
        {
            static string Normalize(string text) => new string((text ?? "").Where(Char.IsLetterOrDigit).ToArray());
            var a = Normalize(left);
            var b = Normalize(right);
            return a.Length > 0 && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Resolve the revision after validation. Null cancels before any change to Mods.
    internal sealed record PackImportRequest(SongPackRelease Release, LocalSongPack Target,
        Func<PackInspection, PackRevision> Confirm)
    {
        internal Action<CancellationToken> VerifyBeforeCommit { get; init; }
        // When set, the isolated staging copy is reduced to this PV before
        // validation and installation. The original archive and old install
        // remain untouched.
        internal int? SinglePvId { get; init; }
    }
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal Task<SongEditResult> ImportTrackedPackAsync(
            string source, string modsFolder, PackImportRequest request, CancellationToken token = default)
        {
            if (request?.Release == null || !PackPage.IsRemote(request.Release.Id) || request.Confirm == null)
                throw new ArgumentException("请先选择要安装的曲包。", nameof(request));
            return RunLockedAsync(() => ImportSongPackage(source, modsFolder, token, request), token);
        }

        private static string ValidatePackTarget(string modsFolder, PackImportRequest request)
        {
            var target = request.Target;
            if (String.IsNullOrWhiteSpace(target.Folder) ||
                !String.Equals(Path.GetFileName(target.Folder), target.Folder, StringComparison.Ordinal))
                throw new InvalidDataException("曲包目录名无效。");
            var path = Path.GetFullPath(Path.Combine(modsFolder, target.Folder));
            if (!PathEquals(Path.GetDirectoryName(path), modsFolder) || !Directory.Exists(path))
                throw new InvalidDataException("关联的曲包目录已移走，请刷新后重新关联。");
            ValidateDirectoryChain(modsFolder, path);
            ValidatePathUnderRoot(path, Path.Combine(path, "config.toml"));
            ValidatePathUnderRoot(path, Path.Combine(path, "mod.json"));
            if (LocalSongPack.Read(path) != target || target.PageId != 0 && !request.Release.MatchesId(target.PageId))
                throw new InvalidDataException("本地曲包已变化，或属于另一个发布页。请刷新后重新核对。");
            return path;
        }

        private static SongEditResult InstallTrackedPackage(PackImportRequest request, string staging,
            string destination, IReadOnlyList<SongEntry> oldSongs, IReadOnlyList<SongEntry> newSongs,
            int[] existingConflicts, CancellationToken token)
        {
            var modsFolder = Path.GetDirectoryName(destination);
            var release = request.Release;
            var replacing = request.Target != null;
            var oldIds = oldSongs.Select(song => song.PvId).ToHashSet();
            var newIds = newSongs.Select(song => song.PvId).ToHashSet();
            var recovering = request.Target?.ManifestOnly == true && oldIds.Count == 0 &&
                request.Target.PageId != 0 && release.MatchesId(request.Target.PageId);
            if (replacing && !recovering && !oldIds.Overlaps(newIds))
                throw new InvalidDataException("新旧曲包没有共同的 PV 编号。为避免覆盖其他曲包，请核对发布页及完整包。");
            if (LocalSongPack.Scan(modsFolder, token).Any(pack => release.MatchesId(pack.PageId) &&
                !pack.Folder.Equals(request.Target?.Folder, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("发现同一发布页的其他本地目录，请刷新并核对，避免重复安装。");
            var incoming = LocalSongPack.Read(staging);
            if (incoming is { PageId: not 0 } && !release.MatchesId(incoming.PageId))
                throw new InvalidDataException("压缩包内的发布页与选中的曲包不同。");

            var folder = Path.GetFileName(destination);
            var configPath = Path.Combine(staging, "config.toml");
            var config = Toml.ToModel(File.ReadAllText(configPath));
            if (config.TryGetValue("enabled", out var enabled) && enabled is not bool)
                throw new InvalidDataException("曲包 config.toml 的 enabled 必须为布尔值。");
            string backup = null;
            if (replacing)
            {
                if (!Toml.TryToModel(File.ReadAllText(Path.Combine(destination, "config.toml")), out TomlTable oldConfig, out _) ||
                    oldConfig.TryGetValue("enabled", out var oldEnabled) && oldEnabled is not bool)
                    throw new InvalidDataException("旧曲包的 config.toml 无法读取，请先核对原配置。");
                new ModConfiguration(configPath).SetEnabled(!oldConfig.TryGetValue("enabled", out var active) || (bool)active)?.Apply();
                var backupFolder = Path.Combine(Path.GetDirectoryName(modsFolder), ".DivaModManager-Backups", "SongPacks",
                    DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
                ValidateDirectoryChain(Path.GetDirectoryName(modsFolder), backupFolder);
                if (IsUnderRoot(modsFolder, backupFolder))
                    throw new InvalidDataException("曲包备份必须位于模组目录之外。");
                backup = Path.Combine(backupFolder, folder);
            }

            var name = LocalSongPack.Value(config, "name");
            var checks = new List<string>();
            if (recovering)
                checks.Add("原目录仅剩安装记录，无法比对旧曲目。请核对原发布页和完整包，确认后备份旧配置并重新安装。");
            if (existingConflicts.Length > 0)
                checks.Add("更新后仍与其他已启用的曲包共用 PV " + String.Join("、", existingConflicts.Take(6)) +
                    (existingConflicts.Length > 6 ? $" 等 {existingConflicts.Length} 个编号" : "") + "。请核对加载顺序。");
            var media = CheckIncomingMedia(staging, newSongs, token);
            if (media.Length > 0)
                checks.Add(media);
            var inspection = new PackInspection(name ?? folder,
                LocalSongPack.Value(config, "author"), LocalSongPack.Value(config, "version"), folder,
                newIds.Count, newIds.Except(oldIds).Count(), oldIds.Except(newIds).Count(), backup,
                config.Keys.Any(key => key.Equals("dll", StringComparison.OrdinalIgnoreCase)) ||
                Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any(ModTransferInstaller.IsProgram),
                incoming?.PageId ?? 0, name != null, String.Join("\n", checks));
            token.ThrowIfCancellationRequested();
            var revision = request.Confirm(inspection);
            if (revision == null)
                throw new OperationCanceledException(token);
            token.ThrowIfCancellationRequested();
            WritePackMetadata(staging, replacing ? destination : null, release, revision);

            if (replacing)
                ValidatePackTarget(modsFolder, request);
            request.VerifyBeforeCommit?.Invoke(token);
            return CommitPack(staging, destination, backup, token);
        }

        private static string CheckIncomingMedia(string root, IReadOnlyList<SongEntry> entries, CancellationToken token)
        {
            // Work exclusively on the already-extracted, isolated copy.
            // Never use the old version to satisfy a missing/corrupt file.
            var pack = new LibraryPack(root, "", "", "", false, 0);
            var checks = new SongFileChecks();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var song = new LibrarySong(entry, pack) { Audio = PreviewAudioFile.FromSongs(new[] { entry }) };
                checks.Inspect(song);
                pack.Songs.Add(song);
            }
            SongFileChecks.VerifyAudio(pack.Songs, token, null);
            var issues = pack.Songs.SelectMany(song => song.Findings.Select(f => (song.Entry.PvId, Finding: f)))
                .Where(x => x.Finding.Kind.HasFlag(SongConcern.Selection))
                .OrderByDescending(x => x.Finding.AudioFailure).ToArray();
            if (issues.Length == 0)
                return "";
            var notes = issues.Take(3).Select(x =>
                $"PV {x.PvId}　{x.Finding.Title}　{Path.GetFileName(x.Finding.Path)}");
            return $"安装前检查发现 {issues.Length} 项选歌风险，建议先核对原包。\n" + String.Join("\n", notes);
        }

        internal static SongEditResult CommitPack(string staging, string destination, string backup, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var replacing = backup != null;
            if (replacing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                token.ThrowIfCancellationRequested();
                MovePackageDirectory(destination, backup, token);
            }
            // Once the old folder has moved, complete the swap or restore it, even after cancellation.
            try
            {
                MovePackageDirectory(staging, destination, replacing ? CancellationToken.None : token);
            }
            catch (Exception moveFailure) when (replacing)
            {
                try
                {
                    MovePackageDirectory(backup, destination);
                }
                catch (Exception rollbackFailure)
                {
                    return SongEditResult.Failed($"更新未完成，旧曲包保存在 {backup}。请关闭占用目录的程序后手动恢复。" +
                        $"\n{UserErrorMessage.From(rollbackFailure)}", backup);
                }
                return SongEditResult.Failed($"替换失败，已恢复旧曲包。{UserErrorMessage.From(moveFailure)}");
            }
            var folder = Path.GetFileName(destination);
            return SongEditResult.Succeeded(replacing ? $"已更新 {folder}" : $"已安装 {folder}" + ModLoader.RegisterInstall(destination),
                backup, destination);
        }

        private static void WritePackMetadata(string staging, string previous, SongPackRelease release, PackRevision revision)
        {
            var metadata = new JsonObject();
            var oldPath = previous == null ? null : Path.Combine(previous, "mod.json");
            if (File.Exists(oldPath))
            {
                try
                {
                    metadata = JsonNode.Parse(File.ReadAllText(oldPath)) as JsonObject ?? new JsonObject();
                }
                catch (JsonException)
                {
                    // Invalid metadata stays intact in the backup.
                }
            }
            if (release.Id < 0)
                metadata["id"] = -release.Id;
            else
                metadata.Remove("id");
            metadata.Remove("skippedupdate");
            metadata["homepage"] = release.Page;
            metadata["submitter"] = release.Author;
            metadata["cat"] = release.Id < 0 ? "Song" : "Custom Song";
            metadata["description"] = release.Description;
            metadata["lastupdate"] = revision.Updated > 0
                ? DateTimeOffset.FromUnixTimeSeconds(revision.Updated).UtcDateTime : null;
            File.WriteAllText(Path.Combine(staging, "mod.json"),
                metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
