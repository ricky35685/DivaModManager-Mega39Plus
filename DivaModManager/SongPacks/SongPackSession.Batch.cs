using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed partial class SongPackSession
    {
        internal string ArtworkCachePath => store.ArtworkPath;
        internal bool TrackingEnabled => store.IsEnabled;

        // Only an explicit request to synchronize the full directory can
        // advance the discovery watermark while reviewing unlinked packages.
        internal Task SyncLinkCatalogAsync(IProgress<string> progress, CancellationToken token) =>
            Refreshing ? refresh.WaitAsync(token) : StartRefresh(full: true, scan: true, trackLocal: false, progress, token);

        internal async Task<PackLinkSuggestion[]> BatchLinksAsync(IReadOnlySet<string> folders, CancellationToken token)
        {
            if (folders.Count == 0)
                return Array.Empty<PackLinkSuggestion>();
            await ScanAsync(token, trackLocal: false);
            // Match against the whole library first: a hidden duplicate title
            // must still count towards the ambiguity of a suggestion.
            var all = await SuggestLinksAsync(token);
            return all.Where(m => folders.Contains(m.Local.Folder)).ToArray();
        }

        // This is an explicit, scoped check, not a discovery pass. A cached URL
        // is useful for browsing but is never proof that it is safe to install.
        internal async Task<IReadOnlySet<int>> ReadBatchAsync(IReadOnlySet<string> folders,
            IProgress<string> progress, CancellationToken token)
        {
            while (Refreshing)
            {
                progress?.Report("正在等待曲包目录刷新…");
                try { await refresh.WaitAsync(token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
            fullScan = false;
            refreshCancellation?.Dispose();
            refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var current = ReadBatchCoreAsync(folders, progress, refreshCancellation.Token);
            refresh = current;
            return await current;
        }

        private async Task<IReadOnlySet<int>> ReadBatchCoreAsync(IReadOnlySet<string> folders,
            IProgress<string> progress, CancellationToken token)
        {
            Warning = null;
            progress?.Report("正在核对本地曲包与发布页关联…");
            await ScanAsync(token, trackLocal: false);
            var ids = Rows.Where(row => row.Local != null && folders.Contains(row.Local.Folder) &&
                    !row.Preference.Ignored && PackPage.IsRemote(row.Id))
                .SelectMany(row => new[] { row.Id, row.Release?.MirrorId ?? 0 })
                .Where(PackPage.IsRemote).Distinct().ToArray();
            if (ids.Length == 0)
                return new HashSet<int>();

            var started = DateTimeOffset.UtcNow;
            var gameBanana = client.FetchTrackedAsync(ids.Where(id => id > 0).ToArray(), progress, token, continueAfterError: true);
            var archive = ReadDivaBatchAsync(ids.Where(id => id < 0).ToArray(), progress, token);
            await Task.WhenAll(gameBanana, archive);
            token.ThrowIfCancellationRequested();
            var gb = await gameBanana;
            var dma = await archive;
            var next = Catalog.Merge(gb, started).MergeDiva(dma, started);
            // A targeted lookup must not cause other new DMA posts to be
            // considered old during the next complete directory sync.
            next = next with { LastDivaId = Catalog.LastDivaId };
            await Task.Run(() => store.Save(next), token);
            Catalog = next;
            Warning = String.Join(" ", new[] { gb.Error, dma.Error }.Where(s => !String.IsNullOrWhiteSpace(s)));
            Rebuild(trackLocal: false);
            return gb.Releases.Concat(dma.Releases).Select(r => r.Id).ToHashSet();
        }

        private async Task<PackSyncResult> ReadDivaBatchAsync(int[] ids, IProgress<string> progress, CancellationToken token)
        {
            var releases = new List<SongPackRelease>();
            var missing = new List<int>();
            var error = "";
            if (ids.Length > 8)
            {
                var feed = await diva.SyncAsync(Catalog, ids, progress, token);
                var targets = ids.ToHashSet();
                return new PackSyncResult(feed.Releases.Where(r => targets.Contains(r.Id)).ToArray(),
                    feed.Missing.Where(targets.Contains).ToArray(), feed.Error, false);
            }
            for (var i = 0; i < ids.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"正在核对 Diva 云盘版本  ·  {i + 1} / {ids.Length}");
                try
                {
                    var post = await diva.LookupAsync(ids[i], token);
                    if (post == null)
                        missing.Add(ids[i]);
                    else
                        releases.Add(post);
                }
                catch (Exception ex) when (SongPackClient.IsRemoteError(ex, token))
                {
                    error = "部分 Diva 云盘发布页未能刷新，已保留上次记录。";
                }
            }
            return new PackSyncResult(releases, missing, error, false);
        }
    }
}
