using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    // Shared by the startup check and the window. Only metadata is refreshed in the background.
    internal sealed partial class SongPackSession
    {
        private readonly SongPackClient client;
        private readonly DivaPackClient diva;
        private readonly SongPackStore store;
        private IReadOnlyList<LocalSongPack> locals = Array.Empty<LocalSongPack>();
        private Task refresh;
        private bool fullScan;
        private CancellationTokenSource refreshCancellation;
        private PackPvIndex pvIndex;
        internal string PvNote { get; private set; }

        internal SongPackSession(string modsFolder, SongPackStore store, SongPackClient client = null, DivaPackClient diva = null)
        {
            ModsFolder = modsFolder;
            this.store = store;
            this.client = client ?? new SongPackClient();
            this.diva = diva ?? new DivaPackClient();
            Preferences = store.ReadPreferences();
            Catalog = store.ReadCatalog();
            Rebuild();
        }

        internal string ModsFolder { get; }
        internal PackPreferences Preferences { get; private set; }
        internal PackCatalog Catalog { get; private set; }
        internal IReadOnlyList<SongPackRow> Rows { get; private set; }
        internal string Progress { get; private set; }
        internal string Warning { get; private set; }
        internal bool Refreshing => refresh != null && !refresh.IsCompleted;
        internal event Action Changed;
        internal event Action ProgressChanged;

        internal void Enable()
        {
            if (!store.IsEnabled)
                store.Save(Preferences);
        }

        internal async Task ScanAsync(CancellationToken token, bool trackLocal = true)
        {
            var scanned = await Task.Run(() => LocalSongPack.Scan(ModsFolder, token), token);
            token.ThrowIfCancellationRequested();
            locals = scanned;
            Rebuild(trackLocal);
        }

        internal void Change(int id, Func<PackPreference, PackPreference> update) => Change(new[] { id }, update);

        internal void Change(IEnumerable<int> ids, Func<PackPreference, PackPreference> update) =>
            Change(ids, (_, previous) => update(previous));

        // Following multiple releases must capture each page's own revision
        // while publishing a single, completely saved preference snapshot.
        internal void Change(IEnumerable<int> ids, Func<int, PackPreference, PackPreference> update)
        {
            var next = Preferences.Change(ids, update);
            store.Save(next);
            Preferences = next;
            Rebuild();
        }

        internal void Link(int id, LocalSongPack local)
        {
            if (!PackPage.IsRemote(id) || !Catalog.Releases.ContainsKey(id) ||
                (local != null && (local.PageId != 0 || !Rows.Any(r => r.Id == 0 && r.Local == local))))
                throw new InvalidOperationException("该目录已经关联发布页，请先核对。");
            if (local != null && Rows.Any(r => r.Id == id && r.Installed))
                throw new InvalidOperationException("这个发布页已有本地目录，请先解除关联。");
            Change(id, preference => preference with
            {
                LinkedFolder = local?.Folder, Seen = true,
                ObservedAt = local == null ? null : PackRevision.From(Rows.First(row => row.Id == id).Release)
            });
        }

        internal async Task<IReadOnlyList<RepairSource>> FindRepairsAsync(LibraryPack target, bool online,
            IProgress<string> progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!online)
            {
                // A local preview must not signal Changed, mark releases seen,
                // enable tracking, or wait for an unrelated network request.
                progress?.Report("正在读取本地曲包和发布页缓存…");
                var catalog = Catalog;
                var preferences = Preferences;
                var cached = pvIndex;
                return await Task.Run(() =>
                {
                    var scanned = LocalSongPack.Scan(ModsFolder, token);
                    var localRows = SongPackLibrary.Build(catalog, preferences, scanned);
                    return RepairSources.Find(target, localRows, cached ?? store.ReadPvIndex(), token);
                }, token);
            }

            await RefreshForRepairAsync(progress, token);
            token.ThrowIfCancellationRequested();
            var owner = Rows.FirstOrDefault(r => String.Equals(r.Local?.Folder, target.Folder, StringComparison.OrdinalIgnoreCase));
            if (owner != null && !owner.Unavailable && !owner.Preference.Ignored &&
                target.Songs.Any(s => !s.Entry.IsMega39PlusOfficialPvId && !s.Entry.IsOrphanResourceEntry && !s.Entry.IsSongPatch) &&
                (owner.Release?.HasDiva == true || owner.Id == 0 &&
                    Rows.Any(r => r.Release?.HasDiva == true && !r.Installed && !r.Unavailable && !r.Preference.Ignored)))
            {
                var issue = await UpdatePvIndexAsync(progress, token);
                if (issue != null)
                    Warning = (Warning + " " + issue).Trim();
            }
            token.ThrowIfCancellationRequested();
            progress?.Report("正在匹配曲包和完整下载来源…");
            var rows = Rows;
            var index = pvIndex;
            var results = await Task.Run(() => RepairSources.Find(target, rows, index, token), token);
            token.ThrowIfCancellationRequested();
            if (!String.IsNullOrWhiteSpace(Warning))
                progress?.Report(Warning);
            return results;
        }

        private async Task RefreshForRepairAsync(IProgress<string> progress, CancellationToken token)
        {
            // Wait only on this caller's token. An incremental startup refresh
            // may omit older posts so it cannot replace the requested full scan.
            while (Refreshing)
            {
                progress?.Report("正在等待曲包目录刷新…");
                var running = refresh;
                try { await running.WaitAsync(token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
                if (running == refresh && fullScan)
                    return;
            }
            token.ThrowIfCancellationRequested();
            progress?.Report("正在读取本地曲包并刷新 GameBanana 和 Diva 云盘…");
            await StartRefresh(full: true, scan: true, trackLocal: false, progress, token);
        }

        private async Task<string> UpdatePvIndexAsync(IProgress<string> progress, CancellationToken token)
        {
            pvIndex ??= await Task.Run(store.ReadPvIndex, token);
            var now = DateTimeOffset.UtcNow;
            if (pvIndex != null && pvIndex.Fetched <= now && now - pvIndex.Fetched < TimeSpan.FromHours(24))
                return null;
            progress?.Report("正在刷新 Diva 云盘 PV 登记表…");
            try
            {
                var updated = await diva.ReadPvIndexAsync(token);
                token.ThrowIfCancellationRequested();
                pvIndex = updated;
                await Task.Run(() => store.Save(updated), token);
                return null;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                // The optional table must not suppress title-based matches.
                return pvIndex == null ? "PV 登记表获取失败，已按名称和目录匹配。" :
                    $"PV 登记表未能更新缓存，已使用 {pvIndex.Fetched.ToLocalTime():yyyy-MM-dd} 的记录。";
            }
        }

        internal async Task<IReadOnlyList<PackLinkSuggestion>> SuggestLinksAsync(CancellationToken token)
        {
            var rows = Rows;
            if (rows.Any(r => r.Release?.HasDiva == true && !r.Installed))
                await UpdatePvIndexAsync(null, token);
            token.ThrowIfCancellationRequested();
            PvNote = pvIndex == null ? "没有可用的 PV 登记表，按名称和目录匹配。" :
                $"Diva 云盘 PV 登记表  {pvIndex.Fetched.ToLocalTime():yyyy-MM-dd}。重合数按本地非官曲统计，同编号可能对应不同歌曲。";
            return await Task.Run(() => MatchLocal(rows, token), token);
        }

        private IReadOnlyList<PackLinkSuggestion> MatchLocal(IReadOnlyList<SongPackRow> rows, CancellationToken token)
        {
            var ids = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            if (pvIndex != null)
            {
                foreach (var local in rows.Where(r => r.Id == 0 && r.Local != null).Select(r => r.Local))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        ids[local.Folder] = SongCatalogService.ReadPackPvIds(Path.Combine(ModsFolder, local.Folder), token);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                    {
                        // An unreadable database still permits name matching.
                    }
                }
            }
            return PackLinkMatcher.Find(rows, pvIndex, ids);
        }

        internal async Task LinkManyAsync(IReadOnlyList<PackLinkSuggestion> chosen, CancellationToken token)
        {
            if (chosen == null || chosen.Count == 0)
                return;
            var selected = chosen.ToArray();
            if (selected.DistinctBy(m => m.Release.Id).Count() != selected.Length ||
                selected.DistinctBy(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
                throw new InvalidOperationException("同一目录或发布页只能选择一次，请重新核对。");

            // Re-scan immediately before saving. Another install, ignore or
            // metadata refresh while the review window was open invalidates
            // the whole selection. No mod.json or config.toml is rewritten.
            var scanned = await Task.Run(() => LocalSongPack.Scan(ModsFolder, token), token);
            token.ThrowIfCancellationRequested();
            var snapshot = Preferences;
            var catalog = Catalog;
            var available = await Task.Run(() => MatchLocal(SongPackLibrary.Build(catalog, snapshot, scanned), token)
                .ToDictionary(m => (m.Local, m.Release.Id)), token);
            if (snapshot != Preferences || catalog != Catalog)
                throw new InvalidOperationException("关联记录已经变化，请重新核对。");
            var next = Preferences with { Items = new Dictionary<int, PackPreference>(Preferences.Items) };
            foreach (var m in selected)
            {
                var id = m.Release.Id;
                if (!available.TryGetValue((m.Local, id), out var current) ||
                    current.Release.MirrorId != m.Release.MirrorId || current.Release.Stamp != m.Release.Stamp ||
                    current.Release.Title != m.Release.Title || current.Release.Author != m.Release.Author ||
                    current.Recommended != m.Recommended || current.ByPvOnly != m.ByPvOnly ||
                    current.LocalCount != m.LocalCount || current.Overlap != m.Overlap)
                    throw new InvalidOperationException("目录或发布页已变化。本次未保存任何关联，请刷新后重新核对。");
                next.Items[id] = Preferences.Get(id) with
                {
                    LinkedFolder = m.Local.Folder, Seen = true, ObservedAt = PackRevision.From(current.Release)
                };
            }
            token.ThrowIfCancellationRequested();
            store.Save(next);
            locals = scanned;
            Preferences = next;
            Rebuild();
        }

        internal void RenameFolder(string before, string after)
        {
            if (String.IsNullOrWhiteSpace(after) || String.Equals(before, after, StringComparison.Ordinal))
                return;
            var matches = Preferences.Items.Where(pair =>
                String.Equals(pair.Value.LinkedFolder, before, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray();
            if (matches.Length == 0)
                return;
            locals = locals.Select(local => local.Folder.Equals(before, StringComparison.OrdinalIgnoreCase)
                ? local with { Folder = after } : local).ToArray();
            Change(matches, p => p with
            {
                LinkedFolder = after,
                History = p.History.Select((entry, index) => index == 0 &&
                    String.Equals(entry.Folder, before, StringComparison.OrdinalIgnoreCase)
                        ? entry with { Folder = after } : entry).ToArray()
            });
        }

        internal Task RefreshAsync(bool full = false, bool scan = true) =>
            Refreshing ? refresh : StartRefresh(full, scan, trackLocal: true, null, CancellationToken.None);

        private Task StartRefresh(bool full, bool scan, bool trackLocal, IProgress<string> progress, CancellationToken token)
        {
            refreshCancellation?.Dispose();
            refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            fullScan = full && scan;
            refresh = RefreshCoreAsync(full, scan, trackLocal, progress, refreshCancellation.Token);
            return refresh;
        }

        internal void CancelRefresh() => refreshCancellation?.Cancel();

        private async Task RefreshCoreAsync(bool full, bool scan, bool trackLocal, IProgress<string> progress,
            CancellationToken token)
        {
            var started = DateTimeOffset.UtcNow;
            Warning = null;
            try
            {
                if (scan)
                    await ScanAsync(token, trackLocal);
                var since = Catalog.LastRefresh?.AddDays(-1).ToUnixTimeSeconds() ?? Preferences.DiscoverFrom;
                progress ??= new Progress<string>(message =>
                {
                    if (!token.IsCancellationRequested && Refreshing && refreshCancellation.Token == token)
                    {
                        Progress = message;
                        ProgressChanged?.Invoke();
                    }
                });
                var tracked = SongPackLibrary.TrackedIds(Rows).ToArray();
                var bananaTask = client.SyncAsync(tracked, Catalog.Releases, since, full, progress, token);
                var divaTask = diva.SyncAsync(Catalog, tracked, progress, token);
                await Task.WhenAll(bananaTask, divaTask);
                var bananaResult = await bananaTask;
                var divaResult = await divaTask;
                var next = Catalog.Merge(bananaResult, started).MergeDiva(divaResult, started);
                await Task.Run(() => store.Save(next), token);
                Catalog = next;
                Warning = String.Join(" ", new[] { bananaResult.Error, divaResult.Error }
                    .Where(error => !String.IsNullOrWhiteSpace(error)));
                Rebuild(trackLocal);
            }
            finally
            {
                Progress = null;
                ProgressChanged?.Invoke();
            }
        }

        internal async Task LookupAsync(int id, CancellationToken token)
        {
            if (Refreshing)
                await refresh.WaitAsync(token);
            var release = id < 0 ? await diva.LookupAsync(id, token) : await client.LookupAsync(id, token);
            if (release == null)
                throw new InvalidDataException("未找到公开的 MEGA39+ 曲包，请核对 GameBanana 或 Diva 云盘地址。");
            var result = new PackSyncResult(new[] { release }, Array.Empty<int>(), null, false);
            var next = id < 0 ? Catalog.MergeDiva(result, DateTimeOffset.UtcNow) : Catalog.Merge(result, DateTimeOffset.UtcNow);
            await Task.Run(() => store.Save(next), token);
            Catalog = next;
            Rebuild();
        }

        private void Rebuild(bool trackLocal = false)
        {
            Rows = SongPackLibrary.Build(Catalog, Preferences, locals);
            if (trackLocal)
            {
                // Manual installs often have no version or update time. Remember what we saw
                // so a subsequent post is detectable, without claiming that it was installed.
                var added = Rows.Where(row => row.Local != null && row.Release != null && row.Receipt == null &&
                    row.Preference.ObservedAt == null && !row.Unavailable && !row.Preference.Ignored).ToArray();
                if (added.Length > 0)
                {
                    var next = Preferences with { Items = new Dictionary<int, PackPreference>(Preferences.Items) };
                    foreach (var row in added)
                        next.Items[row.Id] = row.Preference with { ObservedAt = PackRevision.From(row.Release), Seen = true };
                    store.Save(next);
                    Preferences = next;
                    Rows = SongPackLibrary.Build(Catalog, Preferences, locals);
                }
            }
            Changed?.Invoke();
        }
    }
}
