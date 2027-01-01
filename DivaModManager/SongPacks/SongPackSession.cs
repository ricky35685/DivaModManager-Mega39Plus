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
        private DateTimeOffset retryPreviewIndex;
        private readonly Dictionary<int, SongPackRelease> previewPosts = new();
        internal TrackSheetClient TrackSheets { get; init; } = new();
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
            var target = Rows.FirstOrDefault(row => row.Id == id);
            if (!PackPage.IsRemote(id) || target == null ||
                local == null && String.IsNullOrWhiteSpace(target.Preference.LinkedFolder))
                throw new InvalidOperationException("找不到对应的关联记录，请刷新后重试。");
            if (local != null && (local.PageId != 0 || !Rows.Any(r => r.Id == 0 && r.Local == local) ||
                Preferences.Items.Values.Any(p => String.Equals(p.LinkedFolder, local.Folder, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("该目录已经关联发布页，请先核对。");
            if (local != null && !AvailableForLink(target))
                throw new InvalidOperationException("此发布页不可用、已忽略或已关联其他目录，请先核对。");
            Change(id, preference => preference with
            {
                LinkedFolder = local?.Folder, Seen = true,
                AutoLinkReason = null, AutoLinkIdentity = null, MatchedDivaId = 0,
                UnlinkedFolder = local == null ? preference.LinkedFolder ?? preference.UnlinkedFolder : null,
                ObservedAt = local == null ? null : PackRevision.From(target.Release)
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

        internal async Task<PackPlaylist> PublicPlaylistAsync(SongPackRow row, CancellationToken token)
        {
            var release = row.Release ?? throw new InvalidOperationException("当前曲包没有可用的发布页。");
            var installed = row.Local is { ManifestOnly: false } local ? Path.Combine(ModsFolder, local.Folder) : null;
            var mirror = Catalog.Releases.GetValueOrDefault(release.MirrorId);
            // Repeated clicks should still work from a cached index or the
            // public post if the optional PV directory is temporarily offline.
            if (DateTimeOffset.UtcNow >= retryPreviewIndex)
            {
                var issue = await UpdatePvIndexAsync(null, token, needTitles: true);
                if (issue != null)
                    retryPreviewIndex = DateTimeOffset.UtcNow.AddMinutes(2);
            }
            var index = pvIndex;
            var songs = await Task.Run(() => PublishedSong.From(release, index, mirror), token);
            var sheet = release.TrackSheet ?? mirror?.TrackSheet ?? TrackSheetClient.Find(release.Description)
                ?? TrackSheetClient.Find(mirror?.Description);
            // Older GB caches stored only the short description. Try the public
            // post body once for incomplete listings. Never open download links.
            var banana = release.Id > 0 ? Catalog.Releases.GetValueOrDefault(release.Id) ?? release : mirror;
            if (banana is { Id: > 0, TrackNotes: null } && !row.Unavailable && sheet == null &&
                (songs.Count == 0 || songs.Count == 1 && PublishedSong.IsCollection(banana.Title) ||
                 banana.Description?.EndsWith('…') == true))
            {
                try
                {
                    if (!previewPosts.TryGetValue(banana.Id, out var updated) || updated.Updated < banana.Updated)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(8));
                        updated = await client.LookupAsync(banana.Id, deadline.Token);
                        token.ThrowIfCancellationRequested();
                        if (updated?.Id == banana.Id)
                            previewPosts[banana.Id] = updated;
                    }
                    if (updated?.Id == banana.Id)
                    {
                        var other = release.Id == banana.Id ? mirror : release;
                        var page = updated with { MirrorId = other?.Id ?? release.MirrorId };
                        sheet = updated.TrackSheet;
                        var expanded = await Task.Run(() => PublishedSong.From(page, index, other), token);
                        if (expanded.Count > songs.Count || expanded.Count == songs.Count &&
                            expanded.Count(s => s.Pv > 0) > songs.Count(s => s.Pv > 0))
                        {
                            songs = expanded;
                            release = page;
                            mirror = other;
                        }
                    }
                }
                catch (Exception ex) when (SongPackClient.IsRemoteError(ex, token))
                {
                    if (songs.Count == 0)
                        throw new InvalidDataException("未能读取发布页曲名，请稍后重试。未下载曲包。");
                }
            }
            if (sheet != null && !row.Unavailable && songs.All(s => s.Pv == 0))
            {
                try
                {
                    var rows = await TrackSheets.ReadAsync(sheet, token);
                    if (rows.Length > 0)
                    {
                        var expanded = await Task.Run(() => PublishedSong.From(release, index, mirror, rows), token);
                        var names = expanded.Where(s => s.Pv > 0).SelectMany(s => s.Names).Select(PublishedSong.Key).ToHashSet();
                        if (songs.All(s => s.Names.Any(n => names.Contains(PublishedSong.Key(n)))))
                            songs = expanded;
                    }
                }
                catch (Exception ex) when (SongPackClient.IsRemoteError(ex, token))
                {
                    if (songs.Count == 0)
                        throw new InvalidDataException("暂时无法读取作者的公开曲目表，请稍后重试。未下载曲包。");
                }
            }
            return await Task.Run(() => PackPlaylist.FromPublication(row.Release, songs, installed, token), token);
        }

        // Build the song-level search view from the current local scan and
        // cached two-site catalogue. Refreshing the optional Diva PV index is
        // explicit so typing in the search box never starts network traffic on
        // its own. Callers can request a refresh from their existing sync flow.
        internal async Task<IReadOnlyList<SongSearchResult>> SearchSongsAsync(
            SongLibrary local, bool refreshRemote, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (refreshRemote)
                await UpdatePvIndexAsync(null, token, needTitles: true);
            var rows = Rows;
            var index = pvIndex;
            return await Task.Run(() => SongSearchIndex.Build(local, rows, index), token);
        }

        internal async Task<IReadOnlyList<SongSearchResult>> SearchSongsAsync(bool refreshRemote,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await ScanAsync(token, trackLocal: false).ConfigureAwait(true);
            if (refreshRemote)
                await UpdatePvIndexAsync(null, token, needTitles: true).ConfigureAwait(true);
            var entries = await Task.Run(() => SongCatalogService.ScanModsWithoutArtwork(ModsFolder, token), token)
                .ConfigureAwait(true);
            var rows = Rows;
            var index = pvIndex;
            return await Task.Run(() => SongSearchIndex.Build(entries, rows, index), token)
                .ConfigureAwait(true);
        }
        private async Task<string> UpdatePvIndexAsync(IProgress<string> progress, CancellationToken token, bool needTitles = false)
        {
            pvIndex ??= await Task.Run(store.ReadPvIndex, token);
            var now = DateTimeOffset.UtcNow;
            if (pvIndex != null && (!needTitles || pvIndex.HasTitles) &&
                pvIndex.Fetched <= now && now - pvIndex.Fetched < TimeSpan.FromHours(24))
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

        internal void RenameFolder(string before, string after)
        {
            if (String.IsNullOrWhiteSpace(before) || String.IsNullOrWhiteSpace(after) ||
                String.Equals(before, after, StringComparison.Ordinal))
                return;
            bool Renamed(string folder) => String.Equals(folder, before, StringComparison.OrdinalIgnoreCase);
            var matches = Preferences.Items.Where(pair =>
                Renamed(pair.Value.LinkedFolder) || Renamed(pair.Value.UnlinkedFolder)).Select(p => p.Key).ToArray();
            if (matches.Length == 0)
                return;
            locals = locals.Select(local => local.Folder.Equals(before, StringComparison.OrdinalIgnoreCase)
                ? local with { Folder = after } : local).ToArray();
            Change(matches, p => p with
            {
                LinkedFolder = Renamed(p.LinkedFolder) ? after : p.LinkedFolder,
                UnlinkedFolder = Renamed(p.UnlinkedFolder) ? after : p.UnlinkedFolder,
                History = p.History.Select((entry, index) => index == 0 && Renamed(entry.Folder)
                        ? entry with { Folder = after } : entry).ToArray()
            });
        }

        internal Task RefreshAsync(bool full = false, bool scan = true) =>
            Refreshing ? refresh : StartRefresh(full, scan, trackLocal: true, null, CancellationToken.None);

        private Task StartRefresh(bool full, bool scan, bool trackLocal, IProgress<string> progress, CancellationToken token,
            bool forLinks = false)
        {
            refreshCancellation?.Dispose();
            refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            fullScan = full && scan;
            refresh = RefreshCoreAsync(full, scan, trackLocal, progress, refreshCancellation.Token, forLinks);
            return refresh;
        }

        internal void CancelRefresh() => refreshCancellation?.Cancel();

        private async Task RefreshCoreAsync(bool full, bool scan, bool trackLocal, IProgress<string> progress,
            CancellationToken token, bool forLinks)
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
                if (full)
                    next = next with { CompleteLinks = LinkCatalogSnapshot.Create(started, bananaResult, divaResult) };
                if (forLinks)
                    next = next with
                    {
                        LastRefresh = Catalog.LastRefresh, LastDivaRefresh = Catalog.LastDivaRefresh, LastDivaId = Catalog.LastDivaId
                    };
                token.ThrowIfCancellationRequested();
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
