using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DivaModManager.SongPacks
{
    internal sealed record PackLinkSuggestion(LocalSongPack Local, SongPackRelease Release,
        bool ExactName, bool SameAuthor, bool SimilarName, bool Unique = false,
        int Overlap = 0, int LocalCount = 0, bool ByPvOnly = false)
    {
        internal PackLinkProof Proof { get; init; }
        internal bool PickedByUser { get; init; }
        internal bool CanAutoLink => Unique && Proof?.Rule != null;
        internal bool Recommended => Unique && Proof?.Conflict == null && ExactName && SameAuthor &&
            (LocalCount == 0 || Overlap * 2 >= LocalCount);
        internal bool Disjoint => LocalCount > 0 && Overlap == 0;
        internal string Reason => PickedByUser ? "手动指定" : Proof?.Conflict ?? (Disjoint ? "PV 未重合" : !Unique ? "多个候选" :
            CanAutoLink ? Proof.Rule : ByPvOnly ? "按 PV 核对" :
            Recommended ? "名称和作者一致" :
            ExactName ? "名称一致" : SimilarName ? "名称相近" : "目录名一致");
        internal string Evidence => Proof?.Summary ?? (PickedByUser ? "请核对来源" :
            LocalCount == 0 ? "" : $"PV 重合 {Overlap} / {LocalCount}");

        internal static PackLinkSuggestion Manual(LocalSongPack local, SongPackRelease release) =>
            new(local, release, false, false, false) { PickedByUser = true };
    }

    // A title alone never establishes identity. Only the explicit matching
    // command supplies the full song/author evidence required for automatic links.
    internal static partial class PackLinkMatcher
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
            return key is "未知作者" or "未知" or "UNKNOWN" or "UNKNOWNAUTHOR" or "NONE" or "NA" or
                "ANONYMOUS" or "AUTHOR" or "NOAUTHOR" or "VARIOUS" or "VARIOUSARTISTS" ? "" : key;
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
            PackPvIndex index = null, IReadOnlyDictionary<string, int[]> localIds = null,
            LinkData data = null, CancellationToken token = default)
        {
            int[] Registered(SongPackRelease release)
            {
                var key = release.Id < 0 ? release.Id : release.MirrorId;
                var registered = key < 0 ? index?.ByPost.GetValueOrDefault(key) : null;
                var gb = release.Id > 0 ? release.Id : release.MirrorId;
                var hints = data != null && gb > 0 ? index?.BananaHints?.GetValueOrDefault(gb) : null;
                if (registered != null && hints != null)
                    return registered.Union(hints).ToArray();
                return registered ?? hints ?? Array.Empty<int>();
            }
            token.ThrowIfCancellationRequested();
            var occupied = rows.Where(r => !String.IsNullOrWhiteSpace(r.Preference.LinkedFolder))
                .Select(r => r.Preference.LinkedFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = rows.Where(r => PackPage.IsRemote(r.Id) && !r.Installed && !r.Unavailable &&
                !r.Preference.Ignored && r.Release != null && String.IsNullOrWhiteSpace(r.Preference.LinkedFolder))
                .Select(r => new { Row = r, r.Release, Title = TitleKey(r.Title), Form = Comparable(r.Title),
                    Author = AuthorKey(r.Author), Registered = Registered(r.Release) }).ToArray();
            var byTitle = candidates.ToLookup(c => c.Title);
            var byForm = candidates.ToLookup(c => c.Form);
            var byPv = candidates.SelectMany(c => c.Registered.Select(id => (id, item: c))).ToLookup(p => p.id, p => p.item);
            var byAlias = data == null ? null : candidates.SelectMany(c => data.Aliases(c.Release)
                .Select(alias => (alias, item: c))).ToLookup(p => p.alias, p => p.item);
            var matches = new List<PackLinkSuggestion>();
            foreach (var row in rows.Where(r => r.Id == 0 && r.Local?.PageId == 0 && !occupied.Contains(r.Local.Folder)))
            {
                token.ThrowIfCancellationRequested();
                var local = row.Local;
                var title = TitleKey(local.Name);
                var folder = TitleKey(local.Folder);
                var author = AuthorKey(local.Author);
                var similar = new[] { Comparable(local.Name), Comparable(local.Folder) }
                    .Where(k => k.Length > 0).Distinct().SelectMany(k => byForm[k]);
                var named = byTitle[title].Concat(byTitle[folder]).Where(c => c.Title.Length > 0).Concat(similar);
                if (byAlias != null)
                {
                    named = named.Concat(byAlias[title]).Concat(byAlias[folder]);
                    // Some installers kept the artist in the folder and the
                    // song in config.toml. Treat that as a manual lead only.
                    if (title.Length >= 3 && folder.Length >= 3 && folder != title)
                        named = named.Concat(byTitle[folder + title]).Concat(byTitle[title + folder]);
                }
                var byName = named.DistinctBy(c => c.Release.Id).ToArray();
                var ids = localIds?.GetValueOrDefault(local.Folder) ?? Array.Empty<int>();
                foreach (var item in byName.Concat(ids.SelectMany(id => byPv[id])).DistinctBy(r => r.Release.Id))
                {
                    var sameAuthor = author.Length > 0 && author == item.Author;
                    var overlap = ids.Intersect(item.Registered).Count();
                    var pvOnly = !byName.Contains(item);
                    // A shared chart in a collection is not a match for a single-song folder.
                    if (pvOnly && (overlap * 2 < ids.Length || overlap * 3 < item.Registered.Length ||
                        overlap == 1 && (ids.Length != 1 || item.Registered.Length != 1)))
                        continue;
                    var match = new PackLinkSuggestion(local, item.Release, title.Length > 0 && item.Title == title, sameAuthor,
                        item.Title != title && item.Title != folder, Overlap: overlap,
                        LocalCount: item.Registered.Length > 0 ? ids.Length : 0, ByPvOnly: pvOnly);
                    matches.Add(data == null ? match : match with { Proof = data.Evaluate(match, item.Row, item.Registered) });
                }
            }
            var byLocal = matches.ToLookup(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase);
            var byPage = matches.ToLookup(m => m.Release.Id);
            return matches.Select(m => m with
            {
                Unique = byLocal[m.Local.Folder].Count() == 1 && byPage[m.Release.Id].Count() == 1
            }).OrderByDescending(m => m.Recommended)
                .ThenBy(m => m.Local.Folder, StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(m => m.Proof?.SameSongs ?? 0).ThenByDescending(m => m.SameAuthor).ThenByDescending(m => m.Release.Id > 0)
                .ThenByDescending(m => m.Release.Updated).ToArray();
        }
    }
}
