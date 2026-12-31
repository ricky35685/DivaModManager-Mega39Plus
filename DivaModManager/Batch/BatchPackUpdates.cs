using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.Batch
{
    internal static class BatchPackUpdates
    {
        internal static BatchResult Check(SongPackRow row)
        {
            if (row == null || !row.Installed)
                return BatchResult.Skip("没有本地安装记录，不会在更新时新增曲包。");
            if (row.Preference.Ignored || row.Skipped)
                return BatchResult.Skip(row.Preference.Ignored ? "已忽略此曲包。" : "已跳过本次发布。");
            if (row.Local == null)
                return BatchResult.Review("同一发布页关联了多个目录，请先核对要更新的目录。");
            if (!PackPage.IsRemote(row.Id))
                return BatchResult.Review("尚未关联发布页，可用「自动匹配」核对候选。") with { CanLink = row.Id == 0 };
            if (row.Unavailable || row.Release == null)
                return BatchResult.Review("发布页不可用，请在曲包动态中核对来源。");
            if (row.Local.ManifestOnly)
                return BatchResult.Review("目录仅剩安装记录，请在「修复曲包」中核对完整包后重装。");
            if (row.Preference.Pending != null)
                return BatchResult.Review("已有待导入的版本，请先在曲包动态中核对。");
            if (row.NewerVersion && SongPackRow.CompareVersions(row.Local.Version, row.Release.Version) is >= 0)
                return BatchResult.Review("本地配置版本不低于发布版本，请先核对安装记录。");
            if (!row.UpdateAvailable)
                return row.NeedsReview
                    ? BatchResult.Review("无法确认本地版本，请先记录实际安装的版本。")
                    : BatchResult.Skip($"当前为 {row.VersionText}，未发现新版。");

            // A later post can be just a change to the author's description.
            // DMA posts without versions need an actual change of file as
            // well as a trustworthy receipt, never just a newer legacy date.
            if (row.NewerVersion || HasNewDivaFile(row))
                return null;
            return BatchResult.Review(row.DateOnlyReminder
                ? "只有旧记录的日期较早，请先核对已装版本。"
                : "公告或文件有变化，但无法确认版本更高，请核对作者说明。");
        }

        private static bool HasNewDivaFile(SongPackRow row)
        {
            var release = row.Release;
            var receipt = row.Receipt?.Revision;
            if (!release.HasDiva || !String.IsNullOrWhiteSpace(release.Version) ||
                receipt?.Stamp == null || receipt.Updated <= 0 || receipt.Updated >= release.DivaTime)
                return false;
            var previous = receipt.Stamp.Split('\n').Where(s => s.StartsWith("https://divamodarchive.com/", StringComparison.Ordinal)).ToHashSet();
            return previous.Count > 0 && release.Sources.Any(s => s.IsDiva && s.OnSite &&
                !previous.Contains($"{s.Url}|{s.FileName}|{s.Size}"));
        }

        private static string Review(PackInspection inspection, SongPackRow row, PackSource source)
        {
            if (inspection.HasPlugin)
                return "完整包含插件或脚本，请手动检查来源。";
            if (inspection.Removed > 0)
                return $"更新将移除 {inspection.Removed} 首歌，请在曲包动态中查看差异。";
            if (!String.IsNullOrWhiteSpace(inspection.ReviewNotes))
                return inspection.ReviewNotes;
            var reason = inspection.ReviewReason(row, source);
            if (reason != null)
                return reason;
            if (SongPackRow.CompareVersions(row.Local.Version, inspection.ConfigVersion) is >= 0)
                return "完整包版本不高于本地配置版本，请先核对。";
            if (!row.NewerVersion && (!source.IsDiva || !source.OnSite))
                return "无法确认这是较新的完整包，请核对 Diva 云盘中的版本。";
            return null;
        }

        internal static async Task<BatchResult> RunAsync(SongPackSession session, SongPackRow row,
            Func<PackDownloadClient> clients, IProgress<string> progress, CancellationToken token,
            Func<string, Task<bool>> confirmDrive = null)
        {
            token.ThrowIfCancellationRequested();
            if (Check(row) is { } skip)
                return skip;
            var mods = session.ModsFolder;
            var path = Path.Combine(mods, row.Local.Folder);
            progress?.Report($"正在核对完整包  ·  {row.VersionText}  →  {row.RemoteText}");
            var target = await Task.Run(() =>
            {
                BatchGuard.CheckTarget(mods, row.Local.Folder, token);
                var before = RepairTarget.Capture(mods, path, token);
                if (LocalSongPack.Read(path) != row.Local)
                    throw new IOException("安装目录在检查后有变化，请刷新后重试。");
                return SongEditService.HasRepairCode(path) ? null : before;
            }, token);
            if (target == null)
                return BatchResult.Review("本地曲包含插件或脚本，请手动核对后再更新。");
            if (row.Preference.AutoLinkReason != null &&
                await Task.Run(() => PackLinkMatcher.VerifyIdentity(row, path, token), token) is { } changed)
                return BatchResult.Review(changed);
            using var client = clients();
            var source = await BatchPackSource.ResolveAsync(row, client, token);
            if (source.Link == null)
                return BatchResult.Review(source.Reason);
            if (!row.NewerVersion && !source.Link.IsDiva)
                return BatchResult.Review("没有可核对文件变化的 Diva 云盘原文件。");
            progress?.Report($"正在连接 {source.Link.Provider}…");
            string confirmedName = null;
            bool declined = false;
            async Task<bool> Confirm(string description)
            {
                token.ThrowIfCancellationRequested();
                var display = String.IsNullOrWhiteSpace(description) ? source.Source.FileName : description;
                confirmedName = BatchPackSource.FileFromWarning(display);
                declined = confirmDrive == null || !source.MatchesDownload(confirmedName, row.Release.Version) ||
                    !await confirmDrive($"{row.Title}\n{display}");
                return !declined;
            }

            PackArchive download;
            var transfer = new InlineProgress<PackTransferProgress>(p =>
                progress?.Report($"{source.Link.Provider}  ·  {p.Summary}"));
            try { download = await client.DownloadAsync(source.Link, mods, Confirm, transfer, token); }
            catch (OperationCanceledException) when (declined && !token.IsCancellationRequested)
            {
                return BatchResult.Review("未确认 Google Drive 的大文件扫描提示，已保留原曲包。");
            }

            using (download)
            {
                token.ThrowIfCancellationRequested();
                if (!source.MatchesDownload(download.Name, row.Release.Version) ||
                    confirmedName != null && !String.Equals(confirmedName, download.Name, StringComparison.OrdinalIgnoreCase))
                    return BatchResult.Review("实际下载的文件名或版本不符，请手动核对完整包。");
                progress?.Report("正在解压，核对版本、PV 编号、谱面和音频…");
                var revision = PackRevision.From(row.Release);
                string reason = null;
                PackInspection approved = null;
                var request = new PackImportRequest(row.Release, row.Local, inspection =>
                {
                    token.ThrowIfCancellationRequested();
                    reason = Review(inspection, row, source.Source);
                    if (reason != null)
                        return null;
                    approved = inspection;
                    return revision;
                })
                {
                    VerifyBeforeCommit = ct =>
                    {
                        target.Verify(ct);
                        BatchGuard.CheckTarget(mods, row.Local.Folder, ct);
                        BatchGuard.CheckGameStopped(mods);
                        progress?.Report("正在备份原目录并应用更新…");
                    }
                };
                SongEditResult installed;
                try
                {
                    installed = await new SongEditService().ImportTrackedPackAsync(download.FilePath, mods, request, token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && reason != null)
                {
                    return BatchResult.Review(reason);
                }

                if (!installed.Success)
                    return BatchResult.Fail(installed.Message, installed.BackupPath, changed: installed.BackupPath != null);

                // Once the swap has completed, finish its receipt even if the
                // next entry in the queue is already cancelled.
                try
                {
                    var entry = new InstalledPack(approved.Folder, approved.ConfigVersion, revision,
                        $"{source.Link.Provider}  ·  {download.Name}", DateTimeOffset.UtcNow, installed.BackupPath);
                    session.Change(row.Id, p => p.Record(entry));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return BatchResult.Fail("曲包已更新，版本记录未能保存，请手动核对。" + UserErrorMessage.From(ex),
                        installed.BackupPath, changed: true);
                }
                return BatchResult.Done($"{row.VersionText}  →  {row.RemoteText}  ·  {approved.Total} 首，新增 {approved.Added} 首  ·  {source.Link.Provider}",
                    installed.BackupPath);
            }
        }
    }

    // Producers can report from worker threads. Only the window dispatches to
    // the UI, so a late transfer callback cannot replace the next row's status.
    internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
