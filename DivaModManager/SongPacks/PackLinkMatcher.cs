using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    internal sealed record PackLinkSuggestion(LocalSongPack Local, SongPackRelease Release,
        bool ExactName, bool SameAuthor, bool SimilarName, bool Unique = false,
        int Overlap = 0, int LocalCount = 0, bool ByPvOnly = false)
    {
        internal bool Recommended => Unique && ExactName && SameAuthor &&
            (LocalCount == 0 || Overlap * 2 >= LocalCount);
        internal bool Disjoint => LocalCount > 0 && Overlap == 0;
        internal string Reason => Disjoint ? "PV 未重合" : ByPvOnly ? "按 PV 核对" : !Unique ? "多个候选" :
            Recommended ? "名称和作者一致" :
            ExactName ? "名称一致" : SimilarName ? "名称相近" : "目录名一致";
        internal string Evidence => LocalCount == 0 ? "" : $"PV 重合 {Overlap} / {LocalCount}";
    }

    // Suggestions are for manual review only. A title never becomes an
    // identity, an install receipt or a link until the user confirms it.
    internal static class PackLinkMatcher
    {
        private static readonly Regex VersionSuffix = new(
            @"(?:^|[\s(\[\-])v(?:er(?:sion)?\.?)?\s*\d+(?:\.\d+){0,3}[\]\)]?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        private static string Key(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 512)
                return "";
            return new string(value.Normalize(NormalizationForm.FormKC).Where(Char.IsLetterOrDigit)
                .Select(Char.ToUpperInvariant).ToArray());
        }

        private static string TitleKey(string text)
        {
            var key = Key(text);
            return key is "SONGPACK" or "CUSTOMSONG" or "SONG" or "MOD" or "UNTITLED" or "COMFYEXPORTEDMOD" ||
                key.Length < 2 || key.All(Char.IsDigit) ? "" : key;
        }

        private static string AuthorKey(string text)
        {
            var key = Key(text);
            return key is "未知作者" or "UNKNOWN" or "UNKNOWNAUTHOR" or "NONE" or "NA" ? "" : key;
        }

        // Keep edition and part numbers. Strip only a labelled release suffix,
        // and account for common spelling differences in the package titles.
        private static string Comparable(string title)
        {
            if (String.IsNullOrWhiteSpace(title) || title.Length > 512)
                return "";
            var key = TitleKey(VersionSuffix.Replace(title.Normalize(NormalizationForm.FormKC), ""));
            if (key.StartsWith("EDENPROJECT", StringComparison.Ordinal) && key.EndsWith("PACK", StringComparison.Ordinal))
                key = "EDEN" + key["EDENPROJECT".Length..];
            if (key.EndsWith("SONGPACK", StringComparison.Ordinal))
                key = key[..^"SONGPACK".Length] + "PACK";
            return key.Length >= 5 && key != "EDENPACK" ? key : "";
        }

        internal static IReadOnlyList<PackLinkSuggestion> Find(IReadOnlyList<SongPackRow> rows,
            PackPvIndex index = null, IReadOnlyDictionary<string, int[]> localIds = null)
        {
            int[] Registered(SongPackRelease release)
            {
                var key = release.Id < 0 ? release.Id : release.MirrorId;
                return key < 0 && index != null && index.ByPost.TryGetValue(key, out var ids) ? ids : Array.Empty<int>();
            }
            var occupied = rows.Where(r => !String.IsNullOrWhiteSpace(r.Preference.LinkedFolder))
                .Select(r => r.Preference.LinkedFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = rows.Where(r => PackPage.IsRemote(r.Id) && !r.Installed && !r.Unavailable &&
                !r.Preference.Ignored && r.Release != null && String.IsNullOrWhiteSpace(r.Preference.LinkedFolder))
                .Select(r => new { r.Release, Title = TitleKey(r.Title), Form = Comparable(r.Title),
                    Author = AuthorKey(r.Author), Registered = Registered(r.Release) }).ToArray();
            var byTitle = candidates.ToLookup(c => c.Title);
            var byForm = candidates.ToLookup(c => c.Form);
            var byPv = candidates.SelectMany(c => c.Registered.Select(id => (id, item: c))).ToLookup(p => p.id, p => p.item);
            var matches = new List<PackLinkSuggestion>();
            foreach (var row in rows.Where(r => r.Id == 0 && r.Local?.PageId == 0 && !occupied.Contains(r.Local.Folder)))
            {
                var local = row.Local;
                var title = TitleKey(local.Name);
                var folder = TitleKey(local.Folder);
                var author = AuthorKey(local.Author);
                var similar = new[] { Comparable(local.Name), Comparable(local.Folder) }
                    .Where(k => k.Length > 0).Distinct().SelectMany(k => byForm[k]);
                var byName = byTitle[title].Concat(byTitle[folder]).Where(c => c.Title.Length > 0)
                    .Concat(similar).DistinctBy(c => c.Release.Id).ToArray();
                var ids = localIds?.GetValueOrDefault(local.Folder) ?? Array.Empty<int>();
                foreach (var item in byName.Concat(ids.SelectMany(id => byPv[id])).DistinctBy(r => r.Release.Id))
                {
                    var sameAuthor = author.Length > 0 && author == item.Author;
                    var overlap = ids.Intersect(item.Registered).Count();
                    var pvOnly = !byName.Contains(item);
                    // Avoid inferring a pack from one shared chart in a larger
                    // collection. Even a perfect PV match needs manual review.
                    if (pvOnly && (overlap * 2 < ids.Length || overlap * 3 < item.Registered.Length ||
                        overlap == 1 && (ids.Length != 1 || item.Registered.Length != 1)))
                        continue;
                    matches.Add(new PackLinkSuggestion(local, item.Release, title.Length > 0 && item.Title == title, sameAuthor,
                        item.Title != title && item.Title != folder, Overlap: overlap,
                        LocalCount: item.Registered.Length > 0 ? ids.Length : 0, ByPvOnly: pvOnly));
                }
            }
            var byLocal = matches.ToLookup(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase);
            var byPage = matches.ToLookup(m => m.Release.Id);
            return matches.Select(m => m with
            {
                Unique = byLocal[m.Local.Folder].Count() == 1 && byPage[m.Release.Id].Count() == 1
            }).OrderByDescending(m => m.Recommended)
                .ThenBy(m => m.Local.Folder, StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(m => m.SameAuthor).ThenByDescending(m => m.Release.Id > 0)
                .ThenByDescending(m => m.Release.Updated).ToArray();
        }
    }
}
