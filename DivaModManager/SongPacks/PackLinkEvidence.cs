using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using DivaModManager.Batch;

namespace DivaModManager.SongPacks
{
    // An incremental feed, a direct lookup and a partial refresh are not a complete
    // set of competing releases. Retain the actual IDs returned by a complete pass.
    internal sealed record LinkCatalogSnapshot(DateTimeOffset Fetched, int[] Pages)
    {
        internal static LinkCatalogSnapshot Create(DateTimeOffset started, PackSyncResult banana, PackSyncResult diva)
        {
            if (!banana.DiscoveryComplete || !diva.DiscoveryComplete || banana.SkippedPublicMetadata || diva.SkippedPublicMetadata ||
                !String.IsNullOrEmpty(banana.Error) ||
                !String.IsNullOrEmpty(diva.Error) || banana.Releases.Count == 0 || diva.Releases.Count == 0)
                return null;
            return new(started, banana.Releases.Concat(diva.Releases).Select(r => r.Id).Distinct().Order().ToArray());
        }

        internal bool Current(DateTimeOffset now) => Fetched <= now && now - Fetched < TimeSpan.FromHours(12) &&
            Pages is { Length: > 1 } && Pages.Any(p => p > 0) && Pages.Any(p => p < 0);
    }

    internal sealed record PackLinkProof(string Rule, string Conflict, string Summary, string Detail,
        int SameSongs, int Registered, string TrackStamp, bool OtherSourceOnly, int MatchedDivaId = 0);

    // A reference in a public registry can survive the removal of a post. It
    // may explain the result, but it is never a release or a download source.
    internal sealed record PackLinkGap(string Reason, string Summary, string Detail, int Reference = 0);

    internal static partial class PackLinkMatcher
    {
        private static readonly Regex ArchiveSuffix = new(@"(?:_[0-9a-f]{5})?\.(?:7z|zip|rar)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        private static readonly Regex PartSuffix = new(@"(?:pack|part|vol\.?|volume|#|第)[\s_#-]*(\d{1,4}[a-z]?)(?:nd|rd|th|st|部|弹)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal static bool SamePublisherAndTitle(SongPackRelease gb, SongPackRelease dm)
        {
            var title = TitleKey(gb.Title);
            var author = AuthorKey(gb.Author);
            return title.Length >= 4 && title == TitleKey(dm.Title) && author.Length >= 2 &&
                (author == AuthorKey(dm.Author) || dm.Credits?.Any(n => AuthorKey(n) == author) == true);
        }

        internal static bool MatchingUpload(SongPackRelease gb, SongPackRelease dm)
        {
            // Never use rounded sizes, mirrors' labels, placeholder ZIPs,
            // screenshots or a shared Drive directory to identify an upload.
            static PackSource[] Archives(SongPackRelease page) => page.Sources.Where(s => s.OnSite ||
                !s.IsDiva || !PackPage.TryParse(s.Url, out _)).Take(2).ToArray();
            static bool Full(PackSource source) => source.OnSite && source.Size >= 1024 * 1024 &&
                source.FileName is { Length: <= 512 } && ArchiveSuffix.IsMatch(source.FileName) &&
                BatchPackSource.EligibleFile(source.FileName);
            var left = Archives(gb);
            var right = Archives(dm);
            if (left.Length != 1 || right.Length != 1 || !Full(left[0]) || !Full(right[0]) || left[0].Size != right[0].Size ||
                !Path.GetExtension(left[0].FileName).Equals(Path.GetExtension(right[0].FileName), StringComparison.OrdinalIgnoreCase))
                return false;
            var key = TitleKey(ArchiveSuffix.Replace(left[0].FileName, ""));
            return key.Length >= 4 && key == TitleKey(ArchiveSuffix.Replace(right[0].FileName, ""));
        }

        private static IEnumerable<string> AuthorNames(string authors)
        {
            if (String.IsNullOrWhiteSpace(authors) || authors.Length > 512)
                yield break;
            yield return AuthorKey(authors);
            foreach (var name in authors.Normalize(NormalizationForm.FormKC)
                .Split(new[] { "、", ",", "/", " & ", " and ", "(", ")" }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var value = name.StartsWith("Made by ", StringComparison.OrdinalIgnoreCase) ? name[8..] : name;
                var key = AuthorKey(value);
                if (key.Length >= 3)
                    yield return key;
                // Some authors include a translated name before their account.
                var split = value.LastIndexOf(' ');
                if (split > 0 && value[..split].Any(c => c >= '\u3040') && value[(split + 1)..].All(Char.IsAsciiLetterOrDigit) &&
                    AuthorKey(value[(split + 1)..]) is { Length: >= 5 } handle)
                    yield return handle;
            }
        }

        private static IEnumerable<string> Credits(SongPackRelease page)
        {
            foreach (var name in AuthorNames(page.Author))
                if (name.Length > 0)
                    yield return name;
            var studio = AuthorKey(page.Studio);
            if (studio.Length >= 3)
            {
                yield return studio;
                yield return studio + "TEAM";
            }
            foreach (var name in (page.Credits ?? []).Select(AuthorKey).Where(k => k.Length >= 3))
                yield return name;
        }

        // A link in a DMA description may point to the original song's author.
        // Require an explicit download source or corroboration on both pages.
        internal static bool TrustedPair(SongPackRelease gb, SongPackRelease dm) =>
            gb.Sources.Any(s => !s.InDescription && s.IsDiva && PackPage.TryParse(s.Url, out var id) && id == dm.Id) ||
            (Credits(gb).Intersect(Credits(dm)).Any() && TitleKey(gb.Title).Length >= 3 &&
                TitleKey(gb.Title) == TitleKey(dm.Title));

        private static string Part(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 512)
                return "";
            var clean = VersionSuffix.Replace(text.Normalize(NormalizationForm.FormKC), "").Trim();
            return PartSuffix.Match(clean).Groups[1].Value.ToUpperInvariant();
        }

        private static IEnumerable<string> SongKeys(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 512)
                yield break;
            yield return Key(name);
            // Chinese translations often appear after the original name. Keep
            // slashes inside a title like "D/N/A" or "w/o U".
            foreach (var piece in name.Split(new[] { " / ", " | ", "｜" }, StringSplitOptions.TrimEntries))
                if (piece != name)
                    yield return Key(piece);
        }

        private static string TrackStamp(Dictionary<int, string[]> songs)
        {
            var stamp = new StringBuilder();
            foreach (var (pv, names) in songs.OrderBy(p => p.Key))
            {
                var keys = names.SelectMany(SongKeys).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal);
                stamp.Append(pv).Append('=').AppendJoin('|', keys).Append('\n');
            }
            return stamp.ToString();
        }

        // A hand-replaced folder can keep the same name and PV IDs. Do not use
        // an old automatic match as authority for an unattended replacement.
        // Keep a digest only. Renaming a directory within the manager is safe.
        internal static string Identity(LocalSongPack local, SongPackRelease page, string tracks) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                local.Name, local.Author, local.Version, local.PageId, tracks,
                page.Id, Title = StripVersion(page.Title), Publisher = page.Author, page.MirrorId,
                MirrorTitle = StripVersion(page.MirrorTitle), page.MirrorAuthor
            })));

        private static string StripVersion(string value) => value?.Length is > 0 and <= 512
            ? VersionSuffix.Replace(value, "").Trim() : value;

        internal static string VerifyIdentity(SongPackRow row, string path, CancellationToken token)
        {
            if (row.Preference.AutoLinkReason == null)
                return null;
            token.ThrowIfCancellationRequested();
            if (row.Local != null && row.Release != null && row.Local == LocalSongPack.Read(path) &&
                row.Preference.AutoLinkIdentity == Identity(row.Local, row.Release,
                    TrackStamp(SongCatalogService.ReadPackTrackNames(path, token))))
                return null;
            return "本地曲包或发布页信息与自动关联时不同，请在曲包动态中核对来源后重新关联。";
        }

        private static IEnumerable<string> TitleParts(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 512)
                yield break;
            var normalized = name.Normalize(NormalizationForm.FormKC);
            var title = TitleKey(normalized);
            if (title.Length >= 13 && title.EndsWith("SONGPACK", StringComparison.Ordinal))
                yield return title[..^"SONGPACK".Length];
            foreach (var piece in normalized.Split(new[] { "|", " / ", " - ", "(", ")" }, StringSplitOptions.TrimEntries))
            {
                var key = TitleKey(piece);
                if (key.Length >= 3 && key is not ("PACK" or "CUSTOM" or "EDIT" or "CHART" or "REMIX" or "EXTREME"))
                    yield return key;
            }
        }

        private static IEnumerable<string> ArchiveKeys(SongPackRelease release)
        {
            foreach (var file in release.Sources.Select(s => s.FileName))
            {
                if (String.IsNullOrWhiteSpace(file) || file.Length > 512 || !ArchiveSuffix.IsMatch(file))
                    continue;
                var key = TitleKey(VersionSuffix.Replace(ArchiveSuffix.Replace(file, ""), ""));
                if (key.Length >= 4 && key is not ("DOWNLOAD" or "FULL" or "MAIN" or "UPDATE" or "PATCH" or "FILES"))
                    yield return key;
            }
        }

        // Only constructed for a user-requested association pass. Repair lookups
        // keep the more limited rules and never persist a link as a side effect.
        internal sealed class LinkData
        {
            private readonly PackCatalog catalog;
            private readonly PackPvIndex index;
            private readonly HashSet<int> verified;
            private readonly HashSet<string> unlinked;
            private readonly HashSet<string> duplicateLocalNames;
            private readonly HashSet<string> withheldNames;
            private readonly PackPreferences preferences;
            private readonly Dictionary<string, Dictionary<int, string[]>> tracks = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, int[]> ids = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<int, List<int>> pagesByPv = new();

            internal LinkData(PackCatalog catalog, PackPvIndex index, IReadOnlyList<SongPackRow> rows, bool allowAutomatic,
                PackPreferences preferences = null)
            {
                this.catalog = catalog;
                this.index = index;
                this.preferences = preferences ?? new PackPreferences();
                verified = allowAutomatic && catalog.CompleteLinks != null ? catalog.CompleteLinks.Pages.ToHashSet() : new();
                unlinked = this.preferences.Items.Values.Select(p => p.UnlinkedFolder)
                    .Concat(rows.Select(r => r.Preference.UnlinkedFolder)).Where(f => !String.IsNullOrEmpty(f))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                duplicateLocalNames = rows.SelectMany(r => r.Locals).GroupBy(l => TitleKey(l.Name))
                    .Where(g => g.Key.Length > 0 && g.Count() > 1).Select(g => g.Key).ToHashSet();
                withheldNames = rows.Where(r => r.Release != null && (r.Installed || r.Unavailable || r.Preference.Ignored ||
                    !String.IsNullOrEmpty(r.Preference.LinkedFolder)))
                    .SelectMany(r => Aliases(r.Release).Append(TitleKey(r.Title))).Where(k => k.Length > 0).ToHashSet();
                if (index != null)
                {
                    foreach (var pair in index.ByPost.Concat(index.BananaHints ?? new()))
                    {
                        foreach (var pv in pair.Value)
                        {
                            if (!pagesByPv.TryGetValue(pv, out var posts))
                                pagesByPv.Add(pv, posts = new List<int>());
                            posts.Add(pair.Key);
                        }
                    }
                }
            }

            internal IEnumerable<string> Aliases(SongPackRelease release)
            {
                var aliases = TitleParts(release.Title).Concat(ArchiveKeys(release));
                if (release.MirrorId != 0 && catalog.Releases.TryGetValue(release.MirrorId, out var mirror))
                    aliases = aliases.Concat(TitleParts(mirror.Title));
                return aliases.Distinct(StringComparer.Ordinal);
            }

            internal void Add(string folder, Dictionary<int, string[]> songs)
            {
                tracks[folder] = songs;
                ids[folder] = songs.Keys.Order().ToArray();
            }

            internal IReadOnlyList<PackLinkSuggestion> Match(IReadOnlyList<SongPackRow> rows, CancellationToken token)
            {
                var found = Find(rows, index, ids, this, token);
                var byPage = found.ToLookup(m => m.Release.Id);
                var results = new List<PackLinkSuggestion>();
                foreach (var group in found.GroupBy(m => m.Local.Folder, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    var pair = group.ToArray();
                    if (pair.Length == 2 && pair.All(m => byPage[m.Release.Id].Count() == 1) &&
                        TryPair(pair.FirstOrDefault(m => m.Release.Id > 0), pair.FirstOrDefault(m => m.Release.Id < 0)) is { } joined)
                        results.Add(joined);
                    else
                        results.AddRange(pair);
                }
                return results;
            }

            // Some cross-posts lack a link to each other. Require an independent
            // PV + song title match on DMA, a unique matching archive and the
            // same publisher/title on both sites. Keep all ambiguous rows.
            private PackLinkSuggestion TryPair(PackLinkSuggestion banana, PackLinkSuggestion diva)
            {
                if (banana == null || diva == null || banana.Release.MirrorId != 0 || diva.Release.MirrorId != 0 ||
                    diva.Proof.Rule == null || diva.Proof.SameSongs == 0 || !verified.Contains(banana.Release.Id) ||
                    banana.Proof.Conflict != null && !banana.Proof.OtherSourceOnly ||
                    preferences.Items.ContainsKey(banana.Release.Id) || preferences.Items.ContainsKey(diva.Release.Id) ||
                    !SamePublisherAndTitle(banana.Release, diva.Release) || !MatchingUpload(banana.Release, diva.Release))
                    return null;
                var joined = PackMirrors.Join(catalog, banana.Release, diva.Release, false);
                return diva with
                {
                    Release = joined, Unique = true,
                    Proof = diva.Proof with
                    {
                        Rule = "双站和曲目一致", MatchedDivaId = diva.Release.Id,
                        Detail = diva.Proof.Detail + " 两站作者、标题、压缩包名和文件字节数一致。"
                    }
                };
            }

            private bool SameSong(int page, int pv, HashSet<string> titles) =>
                index?.Titles != null && index.Titles.TryGetValue(page, out var songs) &&
                songs.TryGetValue(pv, out var names) && names.SelectMany(SongKeys).Any(titles.Contains);

            internal PackLinkGap ExplainGap(LocalSongPack local)
            {
                if (!tracks.TryGetValue(local.Folder, out var songs))
                    return new("读取受限", "请检查本地文件", "无法读取曲目数据库，暂时只能按目录名和曲包名查找。");
                if (songs.Count == 0)
                    return new("缺少曲目", "可手动指定", "未读到同时声明曲名和音频路径的非官方曲目。");
                if (index == null)
                    return new("登记表不可用", "可稍后重试", "未找到同名发布页，联网获取登记表后可以再次匹配。");

                var leads = songs.Keys.Where(pagesByPv.ContainsKey).SelectMany(pv =>
                    pagesByPv[pv].Select(id => (id, pv))).GroupBy(x => x.id)
                    .Select(g => new { Id = g.Key, Pvs = g.Select(t => t.pv).Distinct().ToArray() })
                    .OrderByDescending(g => g.Pvs.Length).ToArray();
                if (leads.Length == 0)
                    return new("暂无登记", $"本地 {songs.Count} 首", "未找到同名的可用发布页，登记表也没有这些曲目的编号。");
                var best = leads[0];
                if (best.Pvs.Length * 2 < songs.Count || leads.Length > 1 && leads[1].Pvs.Length == best.Pvs.Length)
                    return new("线索有限", $"本地 {songs.Count} 首", "部分编号有登记，无法将这个目录对应到一个发布页。");

                var same = best.Pvs.Count(pv => SameSong(best.Id, pv, songs[pv].SelectMany(SongKeys)
                    .Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal)));
                var label = PackPage.Label(best.Id);
                var reason = !catalog.Releases.ContainsKey(best.Id) || catalog.Unavailable.Contains(best.Id)
                    ? "未收录发布页" : "无可选发布页";
                var detail = $"登记表指向 {label}，有 {best.Pvs.Length} 个编号重合，其中 {same} 个曲名也相符。" +
                    "登记号仅供核对。发布页可能已失效、已被占用或不在公开曲包目录中。";
                return new(reason, $"PV {best.Pvs.Length}/{songs.Count} · 同曲 {same}", detail, best.Id);
            }

            internal PackLinkProof Evaluate(PackLinkSuggestion match, SongPackRow row, int[] registered)
            {
                var local = match.Local;
                var page = match.Release;
                var name = TitleKey(local.Name);
                var folder = TitleKey(local.Folder);
                var title = TitleKey(page.Title);
                var folderMatch = folder.Length > 0 && title == folder;
                var archive = ArchiveKeys(page).Any(key => key == folder || key == name);
                var authors = AuthorNames(local.Author).Where(k => k.Length > 0).ToHashSet();
                var credits = Credits(page).ToHashSet();
                if (page.MirrorId != 0 && catalog.Releases.TryGetValue(page.MirrorId, out var mirror))
                    credits.UnionWith(Credits(mirror));
                var alsoCredited = authors.Overlaps(credits);
                var conflictingAuthor = authors.Count != 0 && credits.Count != 0 && !alsoCredited;
                var similar = Comparable(page.Title);
                var form = similar.Length > 0 && (similar == Comparable(local.Name) || similar == Comparable(local.Folder));
                var translated = match.SameAuthor && name.Length >= 3 && archive &&
                    page.Title.Split('|', '｜').Any(t => TitleKey(t) == name) &&
                    page.Title.Any(c => c is >= '\u3040' and <= '\u9fff') && page.Title.Any(Char.IsAsciiLetter);
                var nameOrFile = match.ExactName || folderMatch || form || archive;
                var count = ids.GetValueOrDefault(local.Folder)?.Length ?? 0;
                var same = 0;
                var other = 0;
                var observed = 0;
                var examples = new List<string>(3);
                string difference = null;
                if (tracks.TryGetValue(local.Folder, out var songs))
                {
                    foreach (var pv in ids[local.Folder])
                    {
                        var localTitle = ShortTitle(songs[pv].FirstOrDefault());
                        var keys = songs[pv].SelectMany(SongKeys).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
                        if (!pagesByPv.TryGetValue(pv, out var owners))
                            continue;
                        var named = owners.FirstOrDefault(p => page.MatchesId(p) &&
                            index.Titles?.GetValueOrDefault(p)?.GetValueOrDefault(pv)?.Length > 0);
                        if (named != 0)
                            observed++;
                        if (owners.Any(p => page.MatchesId(p) && SameSong(p, pv, keys)))
                        {
                            same++;
                            if (examples.Count < 3)
                                examples.Add($"PV {pv}　{localTitle}");
                        }
                        else
                        {
                            if (named != 0)
                                difference ??= $"PV {pv} 曲名不同　本地《{localTitle}》，登记《{ShortTitle(index.Titles[named][pv][0])}》。";
                            if (owners.Any(p => !page.MatchesId(p) && SameSong(p, pv, keys)))
                                other++;
                        }
                    }
                }

                var summary = registered.Length > 0 && count > 0 ? $"PV {match.Overlap}/{count} · 同曲 {same}" :
                    archive ? "压缩包名一致" : count == 0 ? "未读到非官曲" : $"本地 {count} 首 · 无登记";
                var detail = $"本地收录 {count} 首非官曲，发布页对应 {registered.Length} 个登记编号。" +
                    $"其中 {match.Overlap} 个编号相同，{same} 个编号和曲名都相符。";
                if (archive)
                    detail += " 下载文件名与本地曲包一致。";
                if (alsoCredited && !match.SameAuthor)
                    detail += " 本地作者与发布页作者、制作组或主要署名一致。";
                if (conflictingAuthor)
                    detail += " 本地作者与发布页署名不同，请核对是否为改谱或其他版本。";
                if (other > 0)
                    detail += $" 另有 {other} 首与其他页面的编号和曲名相符。";
                if (difference != null)
                    detail += "\n" + difference;
                if (examples.Count > 0)
                    detail += "\n相符曲目举例\n" + String.Join("\n", examples);

                var parts = new[] { Part(local.Folder), Part(local.Name), Part(page.Title) }
                    .Where(p => p.Length > 0).Distinct().ToArray();
                var conflict = unlinked.Contains(local.Folder) ? "已手动解除" :
                    local.ManifestOnly || songs == null || count == 0 ? "本地信息不足" :
                    parts.Length > 1 ? "分包编号不同" :
                    duplicateLocalNames.Contains(name) ? "同名本地包" :
                    withheldNames.Contains(title) || withheldNames.Contains(name) || withheldNames.Contains(folder) ? "同名发布页" :
                    conflictingAuthor ? "作者待核对" :
                    row.Preference.Pending != null || row.Preference.History.Length != 0 ||
                    !String.IsNullOrEmpty(row.Preference.CustomUrl) ? "已有其他记录" :
                    match.Disjoint ? "PV 未重合" :
                    observed > 0 && same == 0 ? "曲名不一致" :
                    registered.Length > 0 && (count == 0 || match.Overlap * 5 < count * 4 ||
                        match.Overlap * 2 < registered.Length) ? "曲目范围不同" : null;

                // Never infer identity from a PV number, a filename or a fuzzy
                // title alone. Only a unique edge in the whole library can win.
                var otherSourceOnly = conflict == null && other > 0;
                if (otherSourceOnly)
                    conflict = "其他来源重合";
                string rule = null;
                if (conflict == null && verified.Contains(page.Id) && (page.MirrorId == 0 || verified.Contains(page.MirrorId)))
                {
                    var fullSet = same >= 3 && same * 5 >= count * 4 && same * 2 >= registered.Length;
                    var exactAuthor = match.SameAuthor && AuthorKey(local.Author).Length >= 2 && name.Length >= 3 &&
                        name is not ("TEST" or "CUSTOM" or "NEWPACK" or "PACK" or "UNKNOWN" or
                            "EXAMPLE" or "SAMPLE" or "NEWSONGPACK" or "CUSTOMSONGPACK" or "DEFAULT" or "SONGS");
                    if (exactAuthor && (match.ExactName || translated || form && archive) &&
                        (observed == 0 || same * 5 >= observed * 4))
                        rule = "名称和作者一致";
                    else if (fullSet && (nameOrFile || match.SameAuthor && !match.ByPvOnly))
                        rule = "曲包和曲目一致";
                    else if (count >= 5 && same == count && same == registered.Length && page.HasDiva)
                        rule = "整包曲目一致";
                    else if (same == count && count is 1 or 2 && count == registered.Length &&
                        ((match.SameAuthor || alsoCredited && archive) && (nameOrFile || !match.ByPvOnly) ||
                            (match.ExactName || folderMatch) && (archive || String.IsNullOrWhiteSpace(local.Author)) ||
                            archive && String.IsNullOrWhiteSpace(local.Author) && page.HasDiva &&
                                index.Titles.TryGetValue(page.Id < 0 ? page.Id : page.MirrorId, out var entries) &&
                                entries.Values.SelectMany(names => names).Any(n => TitleKey(n) == folder)))
                        rule = "曲名和编号一致";
                }
                return new PackLinkProof(rule, conflict, summary, detail, same, registered.Length,
                    songs == null ? "" : TrackStamp(songs), otherSourceOnly);
            }

            private static string ShortTitle(string name)
            {
                if (String.IsNullOrWhiteSpace(name))
                    return "未填曲名";
                var clean = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (clean.Length <= 45)
                    return clean;
                var end = Char.IsHighSurrogate(clean[44]) ? 44 : 45;
                return clean[..end] + "…";
            }
        }
    }
}
