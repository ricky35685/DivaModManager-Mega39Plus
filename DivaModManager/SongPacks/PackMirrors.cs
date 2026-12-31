using System;
using System.Collections.Generic;
using System.Linq;

namespace DivaModManager.SongPacks
{
    // Build a view of cross-posts without rewriting the two source catalogs or
    // moving any saved preference/history to a different key.
    internal static class PackMirrors
    {
        internal static Dictionary<int, SongPackRelease> Combine(PackCatalog catalog, PackPreferences preferences,
            IReadOnlyList<LocalSongPack> locals)
        {
            var releases = new Dictionary<int, SongPackRelease>(catalog.Releases);
            var links = new HashSet<(int Banana, int Diva)>();
            foreach (var page in catalog.Releases.Values)
            {
                if (page.Id > 0)
                {
                    foreach (var source in page.Sources)
                        if (source.IsDiva && PackPage.TryParse(source.Url, out var key))
                            links.Add((page.Id, key));
                }
                else if (page.LinkedGameBananaId > 0)
                    links.Add((page.LinkedGameBananaId, page.Id));
            }
            var candidates = links.Where(link => catalog.Releases.TryGetValue(link.Banana, out var banana) &&
                catalog.Releases.TryGetValue(link.Diva, out var diva) && Related(banana, diva)).ToArray();
            var byBanana = candidates.ToLookup(link => link.Banana);
            var byDiva = candidates.ToLookup(link => link.Diva);
            foreach (var (bananaId, divaId) in candidates)
            {
                if (byBanana[bananaId].Count() != 1 || byDiva[divaId].Count() != 1)
                    continue;
                var savedBanana = preferences.Items.ContainsKey(bananaId);
                var savedDiva = preferences.Items.ContainsKey(divaId);
                // Never discard independent choices or install receipts from two existing rows.
                if (savedBanana && savedDiva)
                    continue;
                var banana = catalog.Releases[bananaId];
                var diva = catalog.Releases[divaId];
                var preferDiva = savedDiva || !savedBanana && locals.Any(local => local.PageId == divaId);
                var primary = preferDiva ? diva : banana;
                var other = preferDiva ? banana : diva;
                var useBanana = !catalog.Unavailable.Contains(bananaId);
                var useDiva = !catalog.Unavailable.Contains(divaId);
                var available = useBanana ? banana : diva;
                // Same-day mirrors usually share the GB version. A later DMA
                // upload without a version must keep its own date as the label.
                var newerDiva = useDiva && (!useBanana || diva.Updated > banana.Updated &&
                    SongPackRelease.FormatDate(diva.Updated) != SongPackRelease.FormatDate(banana.Updated));
                var latest = newerDiva ? diva : available;
                // Prefer DMA's own file record (including size) over a bare copy of the same URL.
                var sources = (useDiva ? diva.Sources : Array.Empty<PackSource>())
                    .Select(source => source with { SourceUpdated = diva.Updated, SourceVersion = diva.Version })
                    .Concat((useBanana ? banana.Sources : Array.Empty<PackSource>())
                        .Select(source => source with { SourceUpdated = banana.Updated, SourceVersion = banana.Version }))
                    .Where(source => !source.IsDiva || source.OnSite || !PackPage.TryParse(source.Url, out var id) || id != divaId)
                    .DistinctBy(source => source.Url)
                    .OrderByDescending(source => source.IsDrive).ThenByDescending(source => source.IsDiva).ToArray();
                releases[primary.Id] = available with
                {
                    Id = primary.Id,
                    MirrorId = other.Id,
                    OriginalStamp = primary.Stamp,
                    MirrorIsNewer = !catalog.Unavailable.Contains(other.Id) &&
                        (other.DivaChanged || other.Updated > primary.Updated &&
                            SongPackRelease.FormatDate(other.Updated) != SongPackRelease.FormatDate(primary.Updated)),
                    CombinedStamp = $"GB\n{banana.Stamp}\nDMA\n{diva.Stamp}",
                    BananaUpdated = banana.HasUpdate,
                    MirrorDivaTime = useDiva ? diva.Updated : 0,
                    DivaChanged = diva.DivaChanged,
                    Published = banana.Published,
                    Version = latest.Version,
                    Updated = useBanana && useDiva ? Math.Max(banana.Updated, diva.Updated) : available.Updated,
                    Sources = sources
                };
                releases.Remove(other.Id);
            }
            return releases;
        }

        private static bool Related(SongPackRelease banana, SongPackRelease diva)
        {
            static string Key(string text) =>
                new string((text ?? "").Where(Char.IsLetterOrDigit).Select(Char.ToUpperInvariant).ToArray());
            var title = Key(banana.Title);
            var author = Key(banana.Author);
            var sameName = title.Length > 0 && title == Key(diva.Title);
            var sameAuthor = author.Length > 0 && author != "未知作者" && author == Key(diva.Author);
            return sameName || sameAuthor && banana.Sources.Any(source =>
                source.IsDiva && PackPage.TryParse(source.Url, out var page) && page == diva.Id);
        }
    }
}
