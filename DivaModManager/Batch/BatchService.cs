using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.Batch
{
    internal sealed class BatchService
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private readonly SongPackSession session;
        private readonly bool packsOnly;
        private readonly Func<PackDownloadClient> clients;
        private readonly Func<string, Task<bool>> confirmDrive;
        private readonly ModTransferCatalog modCatalog;
        private string Mods => session.ModsFolder;

        internal BatchService(SongPackSession session, bool packsOnly,
            Func<PackDownloadClient> clients = null, Func<string, Task<bool>> confirmDrive = null,
            ModTransferCatalog modCatalog = null)
        {
            this.session = session;
            this.packsOnly = packsOnly;
            this.clients = clients ?? (() => new PackDownloadClient());
            this.confirmDrive = confirmDrive;
            this.modCatalog = modCatalog;
        }

        // One scan per pass, independent of how many packs are selected. Use
        // the full load order to detect shared PV IDs, but decode only tracks
        // in the requested directories. Never mark the whole library verified.
        private Task<SongLibrary> ScanAsync(IReadOnlySet<string> selected,
            IProgress<string> progress, CancellationToken token) => Task.Run(() =>
        {
            var previous = SongArtworkService.ArchiveCache.Read(Mods, session.ArtworkCachePath);
            var library = SongCatalogService.ScanLibrary(Mods, token, new SongEditService(),
                progress: progress, archives: previous);
            var tracks = library.Songs.Where(song => selected.Contains(song.Pack.Folder)).ToArray();
            SongFileChecks.VerifyAudio(tracks, token, progress);
            foreach (var pack in library.Packs.Where(p => selected.Contains(p.Folder)))
                pack.Summarize();
            return library;
        }, token);

        internal async Task<IReadOnlyDictionary<string, BatchResult>> ExecuteAsync(
            IEnumerable<string> targets, bool repair, IProgress<string> progress,
            Action<string, BatchResult> notify, CancellationToken token)
        {
            var selected = BatchQueue.Snapshot(targets);
            if (selected.Length == 0)
                return new Dictionary<string, BatchResult>(Names);
            token.ThrowIfCancellationRequested();
            var mods = ModTransferInstaller.ModsPath(Mods);
            BatchGuard.CheckGameStopped(mods);
            var scope = selected.ToHashSet(Names);
            var fresh = await session.ReadBatchAsync(scope, progress, token);
            token.ThrowIfCancellationRequested();
            var rows = session.Rows;
            var byFolder = rows.SelectMany(row => row.Locals.Select(local => (local.Folder, Row: row)))
                .ToLookup(pair => pair.Folder, pair => pair.Row, Names);
            var tracked = rows.Where(r => r.Installed || r.Preference.Ignored)
                .SelectMany(r => new[] { r.Id, r.Release?.MirrorId ?? 0 }).Where(PackPage.IsRemote).ToHashSet();
            var ordinary = selected.Where(f => !byFolder.Contains(f)).ToArray();
            var updates = repair || packsOnly || ordinary.Length == 0 ? null :
                await ModBatchUpdates.PrepareAsync(mods, ordinary, tracked, progress, token, modCatalog, confirmDrive);
            var library = repair ? await ScanAsync(scope, progress, token) : null;
            var packs = library?.Packs.ToDictionary(p => p.Folder, Names);
            var verified = new HashSet<string>(Names);
            var restored = new List<string>();

            async Task<BatchResult> Run(string folder, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var owners = byFolder[folder].ToArray();
                if (owners.Length > 1)
                    return BatchResult.Review("目录关联了多个发布页，请在曲包动态中核对。");
                var row = owners.FirstOrDefault();
                if (row?.Preference.Ignored == true)
                    return BatchResult.Skip("已忽略此曲包。");
                if (rows.Any(r => r.Id != row?.Id && Names.Equals(r.Preference.LinkedFolder, folder)))
                    return BatchResult.Review("目录还保留着其他发布页的关联，请先核对。");
                var online = row?.Release != null && !row.Unavailable && fresh.Contains(row.Id) &&
                    (row.Release.MirrorId == 0 || fresh.Contains(row.Release.MirrorId) ||
                     session.Catalog.Unavailable.Contains(row.Release.MirrorId));
                if (!repair)
                {
                    if (row != null)
                    {
                        if (row.Local != null && row.Id != 0 && !row.Unavailable && !online)
                            return BatchResult.Fail("未能核对最新发布文件，未用旧缓存更新。可稍后重试。");
                        return await BatchPackUpdates.RunAsync(session, row, clients, progress, ct, confirmDrive);
                    }
                    if (updates != null && updates.TryGetValue(folder, out var run))
                        return await run(progress, ct);
                    return BatchResult.Review("未找到对应的已安装曲包，请核对目录或关联。");
                }

                if (!packs.TryGetValue(folder, out var pack))
                {
                    if (packsOnly || row != null)
                        return BatchResult.Review("未读到曲库，请先核对挂载目录或在「修复曲包」中重装。");
                    return await ModBatchRepair.RunAsync(mods, folder, progress, ct);
                }

                await Task.Run(() => BatchGuard.CheckTarget(mods, folder, ct), ct);
                BatchGuard.CheckGameStopped(mods);
                library.VerifiedPack = pack.Root;
                var assets = pack.Songs.Count == 0 ? BatchResult.Skip("") :
                    await BatchRepairAssets.RunAsync(pack, row, online && !row.Skipped ? clients : null, progress, ct, confirmDrive);
                // A missing/corrupt track has no reliable duration in this
                // snapshot. Defer its cue check to the shared verification scan.
                if (assets.Changed && assets.State == BatchState.Succeeded)
                    restored.Add(folder);
                var result = assets.Changed || assets.State == BatchState.Failed ? assets :
                    await RepairLocalAsync(library, pack, assets, progress, ct);
                if (result.Changed)
                    verified.Add(folder);
                return result;
            }

            var results = await BatchQueue.RunAsync(selected, Run, notify, token);
            if (verified.Count > 0)
                await VerifyRepairsAsync(results, verified, restored, notify, progress, token);
            if (results.Values.Any(r => r.Changed))
            {
                progress?.Report("正在刷新安装记录…");
                // A cancellation never rolls back work already committed.
                await session.ScanAsync(CancellationToken.None, trackLocal: false);
            }
            return results;
        }

        private static async Task<BatchResult> RepairLocalAsync(SongLibrary library, LibraryPack pack,
            BatchResult assets, IProgress<string> progress, CancellationToken token)
        {
            BatchResult local;
            try
            {
                token.ThrowIfCancellationRequested();
                local = await BatchLocalRepair.RunAsync(library, pack, progress, token, assets.Changed ? assets.Backup : null);
            }
            catch (OperationCanceledException) when (assets.Changed && token.IsCancellationRequested)
            {
                return assets with { Message = assets.Message + " 已停止后续检查。" };
            }
            catch (Exception ex) when (assets.Changed && ex is not OutOfMemoryException)
            {
                return BatchResult.Fail(assets.Message + " 后续检查未完成。" + UserErrorMessage.From(ex), assets.Backup, true);
            }

            if (assets.Changed || local.Changed)
            {
                var changed = local.Changed ? local : assets;
                var other = local.Changed ? assets : local;
                if (other.State == BatchState.Skipped)
                    return changed;
                return changed with
                {
                    State = other.State is BatchState.Failed or BatchState.NeedsReview ? other.State : changed.State,
                    PriorBackup = other.Changed ? other.Backup : null,
                    Message = changed.Message + " " + other.Message
                };
            }
            if (local.State != BatchState.Skipped)
                return local;
            if (assets.State != BatchState.Skipped)
                return assets;
            if (pack.Count == 0 || pack.Has(SongConcern.Selection | SongConcern.Visibility |
                SongConcern.Artwork | SongConcern.Dependency | SongConcern.Conflict))
                return BatchResult.Review("仍有检查提示，未找到能自动处理的项目。请查看曲包管理中的问题详情。");
            return BatchResult.Skip("检查完成，未发现需要修复的项目。");
        }

        internal async Task<BatchResult> UndoAsync(string folder, BatchResult action, CancellationToken token)
        {
            if (action?.Changed != true || String.IsNullOrWhiteSpace(action.Backup))
                throw new InvalidOperationException("此项没有可撤销的修复。");
            var (target, journal) = await Task.Run(() =>
            {
                var mods = ModTransferInstaller.ModsPath(Mods);
                BatchGuard.CheckGameStopped(mods);
                BatchGuard.CheckTarget(mods, folder, token);
                var current = RepairTarget.Capture(mods, Path.Combine(mods, folder), token);
                var last = RepairJournal.Latest(current);
                if (last == null || last.Record.Whole || !Names.Equals(last.Backup, action.Backup))
                    throw new InvalidDataException("最近一次修复与所选记录不符，请先核对备份。");
                return (current, last);
            }, token);
            var undone = await new SongEditService().UndoRepairAsync(target, journal, token);
            if (!undone.Success)
                throw new IOException(undone.Message);
            var result = action.PriorBackup == null
                ? new BatchResult(BatchState.Reverted, "已撤销本次修复。", journal.DirectoryPath)
                : BatchResult.Done("已撤销最近一步，仍可撤销本批的资源修复。", action.PriorBackup);
            try { await session.ScanAsync(CancellationToken.None, trackLocal: false); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result = result with { Message = result.Message + " 刷新失败。" + UserErrorMessage.From(ex) };
            }
            return result;
        }

        private async Task VerifyRepairsAsync(Dictionary<string, BatchResult> results, HashSet<string> changed,
            List<string> restored, Action<string, BatchResult> notify, IProgress<string> progress, CancellationToken token)
        {
            progress?.Report("正在复查修复后的选歌片段和加载状态…");
            Dictionary<string, LibraryPack> after = null;
            string note = null;
            try
            {
                var library = await ScanAsync(changed, progress, token);
                after = library.Packs.ToDictionary(p => p.Folder, Names);
                var adjusted = new HashSet<string>(Names);
                foreach (var folder in restored)
                {
                    token.ThrowIfCancellationRequested();
                    if (!after.TryGetValue(folder, out var pack))
                        continue;
                    library.VerifiedPack = pack.Root;
                    var action = await RepairLocalAsync(library, pack, results[folder], progress, token);
                    results[folder] = action;
                    if (action.PriorBackup != null)
                        adjusted.Add(folder);
                }
                // Only packs modified a second time need a fresh audio pass.
                if (adjusted.Count > 0)
                {
                    var final = await ScanAsync(adjusted, progress, token);
                    foreach (var folder in adjusted)
                        after.Remove(folder);
                    foreach (var pack in final.Packs.Where(p => adjusted.Contains(p.Folder)))
                        after[pack.Folder] = pack;
                }
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                note = "已取消复查，先前的修改与备份已保留。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                note = "复查失败。" + UserErrorMessage.From(error);
            }
            foreach (var folder in changed)
            {
                var result = results[folder];
                var pack = after?.GetValueOrDefault(folder);
                var summary = note ?? (pack == null ? "复查时未读到此曲包，请查看备份。" :
                    $"复查 {pack.Count} 首  ·  选歌风险 {pack.Songs.Count(s => s.Has(SongConcern.Selection))}" +
                    $"  ·  图片提示 {pack.Songs.Count(s => s.Has(SongConcern.Artwork))}" +
                    $"  ·  未显示提示 {pack.Songs.Count(s => s.Has(SongConcern.Visibility))}");
                var state = (note != null || pack == null) && result.State == BatchState.Succeeded
                    ? BatchState.NeedsReview : result.State;
                results[folder] = result with { State = state, Message = result.Message + "\n" + summary };
                notify?.Invoke(folder, results[folder]);
            }
        }
    }
}
