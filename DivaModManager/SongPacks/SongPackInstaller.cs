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
        string Folder, int Total, int Added, int Removed, string BackupPath, bool HasPlugin);

    // The UI confirms a specific revision after validation. Null cancels before any change to Mods.
    internal sealed record PackImportRequest(SongPackRelease Release, LocalSongPack Target,
        Func<PackInspection, PackRevision> Confirm);
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal Task<SongEditResult> ImportTrackedPackAsync(
            string source, string modsFolder, PackImportRequest request, CancellationToken token = default)
        {
            if (request?.Release == null || request.Release.Id <= 0 || request.Confirm == null)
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
            if (LocalSongPack.Read(path) != target || target.PageId > 0 && target.PageId != request.Release.Id)
                throw new InvalidDataException("本地曲包已变化，或属于另一个发布页。请刷新后重新核对。");
            return path;
        }

        private static SongEditResult InstallTrackedPackage(PackImportRequest request, string staging,
            string destination, IReadOnlyList<SongEntry> oldSongs, IReadOnlyList<SongEntry> newSongs,
            CancellationToken token)
        {
            var modsFolder = Path.GetDirectoryName(destination);
            var release = request.Release;
            var replacing = request.Target != null;
            var oldIds = oldSongs.Select(song => song.PvId).ToHashSet();
            var newIds = newSongs.Select(song => song.PvId).ToHashSet();
            if (replacing && !oldIds.Overlaps(newIds))
                throw new InvalidDataException("新旧曲包没有共同的 PV ID。为避免覆盖其他曲包，请核对发布页及完整包。");
            if (LocalSongPack.Scan(modsFolder, token).Any(pack => pack.PageId == release.Id &&
                !pack.Folder.Equals(request.Target?.Folder, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("发现同一发布页的其他本地目录，请刷新并核对，避免重复安装。");
            if (LocalSongPack.Read(staging) is { PageId: > 0 } incoming && incoming.PageId != release.Id)
                throw new InvalidDataException("压缩包内的 GameBanana 发布页与选中的曲包不同。");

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
                config["enabled"] = !oldConfig.TryGetValue("enabled", out var active) || (bool)active;
                File.WriteAllText(configPath, Toml.FromModel(config));
                var backupFolder = Path.Combine(Path.GetDirectoryName(modsFolder), ".DivaModManager-Backups", "SongPacks",
                    DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
                ValidateDirectoryChain(Path.GetDirectoryName(modsFolder), backupFolder);
                if (IsUnderRoot(modsFolder, backupFolder))
                    throw new InvalidDataException("曲包备份必须位于 Mods 目录之外。");
                backup = Path.Combine(backupFolder, folder);
            }

            var inspection = new PackInspection(LocalSongPack.Value(config, "name") ?? folder,
                LocalSongPack.Value(config, "author"), LocalSongPack.Value(config, "version"), folder,
                newIds.Count, newIds.Except(oldIds).Count(), oldIds.Except(newIds).Count(), backup,
                config.ContainsKey("dll") || Directory.EnumerateFiles(staging, "*.dll", SearchOption.AllDirectories).Any());
            token.ThrowIfCancellationRequested();
            var revision = request.Confirm(inspection);
            if (revision == null)
                throw new OperationCanceledException(token);
            token.ThrowIfCancellationRequested();
            WritePackMetadata(staging, replacing ? destination : null, release, revision);

            if (replacing)
                ValidatePackTarget(modsFolder, request);
            return CommitPack(staging, destination, backup, token);
        }

        internal static SongEditResult CommitPack(string staging, string destination, string backup, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var replacing = backup != null;
            if (replacing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                token.ThrowIfCancellationRequested();
                Directory.Move(destination, backup);
            }
            // Once the old folder has moved, complete the swap or restore it, even after cancellation.
            try
            {
                Directory.Move(staging, destination);
            }
            catch (Exception moveFailure) when (replacing)
            {
                try
                {
                    Directory.Move(backup, destination);
                }
                catch (Exception rollbackFailure)
                {
                    return SongEditResult.Failed($"更新未完成，旧曲包保存在 {backup}。请关闭占用目录的程序后手动恢复。" +
                        $"\n{UserErrorMessage.From(rollbackFailure)}", backup);
                }
                return SongEditResult.Failed($"替换失败，已恢复旧曲包。{UserErrorMessage.From(moveFailure)}");
            }
            var folder = Path.GetFileName(destination);
            return SongEditResult.Succeeded(replacing ? $"已更新 {folder}" : $"已安装 {folder}", backup, destination);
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
            metadata.Remove("id"); // DMA post IDs are unrelated to GameBanana Mod IDs.
            metadata.Remove("skippedupdate");
            metadata["homepage"] = release.Page;
            metadata["submitter"] = release.Author;
            metadata["cat"] = "Custom Song";
            metadata["description"] = release.Description;
            metadata["lastupdate"] = revision.Updated > 0
                ? DateTimeOffset.FromUnixTimeSeconds(revision.Updated).UtcDateTime : null;
            File.WriteAllText(Path.Combine(staging, "mod.json"),
                metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
