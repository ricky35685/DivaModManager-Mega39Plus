using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed record PackLinkReview(PackLinkSuggestion[] Automatic, PackLinkSuggestion[] Candidates,
        LocalSongPack[] Missing, string Notice)
    {
        internal int ToReview => Candidates.DistinctBy(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase).Count();
        internal int Total => Automatic.Length + ToReview + Missing.Length;
        internal Dictionary<string, PackLinkGap> Gaps { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed partial class SongPackSession
    {
        private bool matching;

        private bool CompleteForLinks => Catalog.CompleteLinks is { } full && full.Current(DateTimeOffset.UtcNow) &&
            full.Pages.All(Catalog.Releases.ContainsKey);

        private bool CanMatchAutomatically => CompleteForLinks && pvIndex?.HasTitles == true &&
            pvIndex.Fetched <= DateTimeOffset.UtcNow && DateTimeOffset.UtcNow - pvIndex.Fetched < TimeSpan.FromHours(24);

        // Only the explicit matching command writes automatic links. Opening a
        // window, background refresh, repair inspection and update never opt in.
        internal async Task<PackLinkReview> MatchAndLinkAsync(IReadOnlySet<string> folders,
            IProgress<string> progress, CancellationToken token)
        {
            if (matching)
                throw new InvalidOperationException("发布页匹配正在进行，请等待本次完成。");
            matching = true;
            try
            {
                var plan = await PrepareLinksAsync(folders, progress, token);
                token.ThrowIfCancellationRequested();
                if (plan.Automatic.Length > 0)
                {
                    progress?.Report($"正在复查 {plan.Automatic.Length} 个匹配项，准备保存关联…");
                    await SaveMatchesAsync(plan.Automatic, true, token);
                }
                return plan;
            }
            finally { matching = false; }
        }

        internal async Task<PackLinkReview> PrepareLinksAsync(IReadOnlySet<string> folders,
            IProgress<string> progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var scope = folders?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Included(SongPackRow row) => row.Id == 0 && row.Local?.PageId == 0 &&
                (scope == null || scope.Contains(row.Local.Folder));
            while (Refreshing)
            {
                progress?.Report("正在等待本次刷新完成…");
                try { await refresh.WaitAsync(token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            progress?.Report("正在读取本地曲包目录…");
            await ScanAsync(token, trackLocal: false);
            if (!Rows.Any(Included))
                return new([], [], [], "所选目录已有关联或已移除。");

            if (!CompleteForLinks)
            {
                progress?.Report("正在同步 GameBanana 和 Diva 云盘的完整曲包目录…");
                await StartRefresh(true, false, false, progress, token, forLinks: true);
            }
            token.ThrowIfCancellationRequested();
            var issue = await UpdatePvIndexAsync(progress, token, needTitles: true);
            token.ThrowIfCancellationRequested();
            var automatic = CanMatchAutomatically && issue == null;
            var notice = !CompleteForLinks ? "两站目录未能完整同步，仅列出候选，未自动关联。" :
                !automatic ? "曲目登记表未能更新，仅列出候选，未自动关联。" :
                "已比对两站发布页和曲目登记表。曲目编号与曲名在本机核对，未上传本地清单。";

            progress?.Report("正在核对曲包名、作者、分包编号和中外文曲名…");
            var rows = Rows;
            var catalog = Catalog;
            var prefs = Preferences;
            var index = pvIndex;
            var (matches, data) = await Task.Run(() => AnalyzeLinks(rows, catalog, prefs, index, automatic, token), token);
            token.ThrowIfCancellationRequested();
            if (rows != Rows || prefs != Preferences || catalog != Catalog || index != pvIndex)
                throw new InvalidOperationException("匹配期间曲包目录已变化，请重新匹配。");

            // Always resolve duplicates across the entire library before applying the scope.
            var targets = rows.Where(Included).Select(r => r.Local).ToArray();
            var inScope = targets.Select(l => l.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selected = matches.Where(m => inScope.Contains(m.Local.Folder)).ToArray();
            var found = selected.Select(m => m.Local.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = targets.Where(l => !found.Contains(l.Folder)).ToArray();
            return new(selected.Where(m => m.CanAutoLink).ToArray(), selected.Where(m => !m.CanAutoLink).ToArray(), missing, notice)
            {
                Gaps = missing.ToDictionary(l => l.Folder, data.ExplainGap, StringComparer.OrdinalIgnoreCase)
            };
        }

        private (IReadOnlyList<PackLinkSuggestion> Matches, PackLinkMatcher.LinkData Data) AnalyzeLinks(
            IReadOnlyList<SongPackRow> rows, PackCatalog catalog, PackPreferences preferences, PackPvIndex index,
            bool automatic, CancellationToken token)
        {
            var data = new PackLinkMatcher.LinkData(catalog, index, rows, automatic, preferences);
            foreach (var row in rows.Where(r => r.Id == 0 && r.Local != null))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    data.Add(row.Local.Folder, SongCatalogService.ReadPackTrackNames(Path.Combine(ModsFolder, row.Local.Folder), token));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    // An unreadable pack can still be offered for manual review.
                }
            }
            return (data.Match(rows, token), data);
        }

        internal Task LinkManyAsync(IReadOnlyList<PackLinkSuggestion> chosen, CancellationToken token) =>
            SaveMatchesAsync(chosen, false, token);

        internal static bool AvailableForLink(SongPackRow row) => row?.Release != null && !row.Installed &&
            !row.Unavailable && !row.Preference.Ignored && String.IsNullOrWhiteSpace(row.Preference.LinkedFolder);

        private async Task SaveMatchesAsync(IReadOnlyList<PackLinkSuggestion> chosen, bool automatic, CancellationToken token)
        {
            if (chosen == null || chosen.Count == 0)
                return;
            var selected = chosen.ToArray();
            if (selected.Any(m => m?.Local == null || m.Release == null || !PackPage.IsRemote(m.Release.Id)) ||
                selected.DistinctBy(m => m.Release.Id).Count() != selected.Length ||
                selected.DistinctBy(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
                throw new InvalidOperationException("同一目录或发布页只能选择一次，请重新核对。");

            // Re-read local files and the complete graph immediately before the
            // single atomic tracking.json replacement, including for manual review.
            var snapshot = Preferences;
            var catalog = Catalog;
            var index = pvIndex;
            var existed = store.IsEnabled;
            var trusted = CanMatchAutomatically;
            var rich = selected.Any(m => m.Proof != null);
            var scanned = await Task.Run(() => LocalSongPack.Scan(ModsFolder, token), token);
            var rows = SongPackLibrary.Build(catalog, snapshot, scanned);
            var available = await Task.Run(() =>
            {
                var matches = rich ? AnalyzeLinks(rows, catalog, snapshot, index, trusted, token).Matches : MatchLocal(rows, token);
                return matches.ToDictionary(m => (m.Local, m.Release.Id));
            }, token);
            token.ThrowIfCancellationRequested();
            if (snapshot != Preferences || catalog != Catalog || index != pvIndex || automatic && (!trusted || !CanMatchAutomatically))
                throw new InvalidOperationException("关联记录或目录已变化，请重新匹配。");

            var selectedPages = new HashSet<int>();
            var prepared = new Dictionary<int, PackLinkSuggestion>();
            foreach (var match in selected)
            {
                var id = match.Release.Id;
                available.TryGetValue((match.Local, id), out var current);
                if (match.PickedByUser && !automatic)
                {
                    var target = rows.SingleOrDefault(r => r.Id == id);
                    if (!AvailableForLink(target) || !rows.Any(r => r.Id == 0 && r.Local == match.Local) ||
                        rows.Any(r => String.Equals(r.Preference.LinkedFolder, match.Local.Folder, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("手动选择的发布页或目录已不可用，请重新核对。");
                    current = PackLinkSuggestion.Manual(match.Local, target.Release);
                }
                if (current == null || automatic && (!match.CanAutoLink || !current.CanAutoLink) ||
                    current.Release.MirrorId != match.Release.MirrorId || current.Release.Stamp != match.Release.Stamp ||
                    current.Release.Title != match.Release.Title || current.Release.Author != match.Release.Author ||
                    current.Recommended != match.Recommended || current.ByPvOnly != match.ByPvOnly ||
                    current.Unique != match.Unique || current.Proof != match.Proof ||
                    current.LocalCount != match.LocalCount || current.Overlap != match.Overlap ||
                    !selectedPages.Add(id) || current.Release.MirrorId != 0 && !selectedPages.Add(current.Release.MirrorId))
                    throw new InvalidOperationException("目录、曲目或发布页已变化。本次未保存任何关联，请重新匹配。");
                prepared.Add(id, current);
            }

            var next = snapshot.Change(prepared.Keys, (id, previous) =>
            {
                var current = prepared[id];
                return previous with
                {
                    LinkedFolder = current.Local.Folder, Seen = true, UnlinkedFolder = null,
                    AutoLinkReason = automatic ? $"{current.Reason}  ·  {current.Evidence}" : null,
                    AutoLinkIdentity = automatic ? PackLinkMatcher.Identity(current.Local, current.Release, current.Proof.TrackStamp) : null,
                    MatchedDivaId = automatic ? current.Proof.MatchedDivaId : 0,
                    ObservedAt = previous.ObservedAt ?? PackRevision.From(current.Release)
                };
            });
            // Confirm the post-merge identities before committing either side of a cross-post.
            var linked = SongPackLibrary.Build(catalog, next, scanned).Where(r => r.Id != 0).ToDictionary(r => r.Id);
            foreach (var (id, match) in prepared)
                if (!linked.TryGetValue(id, out var row) || row.Local != match.Local ||
                    row.Release?.MirrorId != match.Release.MirrorId || row.Release.Stamp != match.Release.Stamp)
                    throw new InvalidOperationException("有发布页与其他曲包重复，请重新核对关联。");
            token.ThrowIfCancellationRequested();
            store.SaveLinks(snapshot, next, existed);
            locals = scanned;
            Preferences = next;
            Rebuild();
        }
    }
}
