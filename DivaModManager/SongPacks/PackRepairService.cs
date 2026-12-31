using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairSelection(RepairComparison Review = null, RepairAsset[] Assets = null,
        RepairCue[] Cues = null, RepairMount[] Mounts = null, bool Whole = false)
    {
        internal string Action => Whole ? "整包重装" : Assets?.Length > 0 ? "补齐文件" :
            Cues?.Length > 0 ? "调整选歌时间" : "挂载曲库";
    }
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal Task<SongEditResult> ApplyRepairAsync(RepairTarget target, LibraryPack pack, RepairSelection choice,
            CancellationToken token) => RunLockedAsync(() =>
        {
            CheckGameStopped(target);
            target.Verify(token);
            if (!PathEquals(pack.Root, target.Root) || choice == null)
                throw new InvalidDataException("修复目标与当前曲包不一致。");
            target.VerifyLibraryEntry(pack, token);
            var changes = new List<ModConfiguration.Change>();
            var assets = choice.Assets ?? Array.Empty<RepairAsset>();
            var review = choice.Review;
            RepairJournal journal;
            if (choice.Whole || assets.Length > 0)
            {
                if (review == null || review.Target != target || review.Original != pack ||
                    choice.Cues?.Length > 0 || choice.Mounts?.Length > 0 || choice.Whole && assets.Length > 0)
                    throw new InvalidDataException("请选择一种修复方式。");
                review.Verify(token);
            }
            else if (choice.Cues?.Length > 0)
            {
                if (choice.Mounts?.Length > 0)
                    throw new InvalidDataException("请先挂载曲库并复查，再调整选歌时间。");
                changes.AddRange(RepairCues.Prepare(pack, choice.Cues, token));
            }
            else if (choice.Mounts?.Length > 0)
            {
                var change = RepairMounts.Prepare(pack, choice.Mounts, token);
                if (change == null)
                    throw new InvalidDataException("没有需要更新的目录。");
                changes.Add(change);
            }
            else
                throw new InvalidOperationException("请先勾选修复项目。");

            if (choice.Whole)
            {
                if (!review.CanReplace)
                    throw new InvalidDataException(review.Blocked);
                var staging = review.Incoming.Root;
                var songs = ValidateSongPackage(staging, token);
                CheckRepairConflicts(review, songs, token, first: false);
                var oldConfig = new ModConfiguration(Path.Combine(target.Root, "config.toml"));
                new ModConfiguration(Path.Combine(staging, "config.toml")).SetEnabled(oldConfig.Enabled)?.Apply();
                if (review.Remote != null)
                    WritePackMetadata(staging, target.Root, review.Remote.Release, RepairTracking.ConfirmedRevision(review));
                else
                {
                    var previous = Path.Combine(target.Root, "mod.json");
                    if (File.Exists(previous))
                        File.Copy(previous, Path.Combine(staging, "mod.json"), true);
                }
                CheckGameStopped(target);
                journal = RepairJournal.ReplacePack(target, staging, token);
            }
            else
            {
                if (assets.Length > 0)
                {
                    var allowed = review.Assets.ToHashSet();
                    if (assets.Any(asset => !allowed.Remove(asset)))
                        throw new InvalidDataException("选择的文件不属于本次可修复列表。");
                    // Revalidate eligible files immediately before committing.
                    var fresh = RepairAssets.Compare(pack, review.Incoming, token).ToHashSet();
                    if (assets.Any(asset => !fresh.Contains(asset)))
                        throw new InvalidDataException("文件状态已变化，请重新比较来源。");
                }
                CheckGameStopped(target);
                journal = RepairJournal.ReplaceFiles(target, choice.Action, changes, assets, review?.Incoming.Root, token);
            }

            return SongEditResult.Succeeded($"已{choice.Action}，可在修复窗口查看备份或撤销。", journal.Backup, target.Root);
        }, token);

        internal Task<SongEditResult> UndoRepairAsync(RepairTarget target, RepairJournal journal,
            CancellationToken token) => RunLockedAsync(() =>
        {
            CheckGameStopped(target);
            target.Verify(token);
            if (journal == null || RepairJournal.Latest(target)?.DirectoryPath != journal.DirectoryPath)
                throw new InvalidDataException("所选修复记录与当前曲包不一致。");
            journal.Undo(token);
            return SongEditResult.Succeeded("已撤销修复。", journal.DirectoryPath, target.Root);
        }, token);

        private static void CheckGameStopped(RepairTarget target)
        {
            if (!File.Exists(Path.Combine(target.Parent, "DivaMegaMix.exe")))
                return;
            var games = Process.GetProcessesByName("DivaMegaMix");
            try
            {
                if (games.Length > 0)
                    throw new IOException("请先退出游戏，再执行曲包修复。");
            }
            finally
            {
                foreach (var process in games)
                    process.Dispose();
            }
        }
    }
}
