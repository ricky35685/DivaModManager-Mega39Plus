using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    // Song names here are public catalogue metadata. A pack's publisher is
    // usually a charter, not the composer. Never use it as an artist or query.
    internal sealed record PublishedSong(int Pv, string[] Names, string Artist, string Source)
    {
        private const int MaxName = 160;
        private static Regex Pattern(string pattern) => new(pattern,
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));

        private static readonly Regex Heading = Pattern(
            @"^[◆•#*▶\-\s]*(?:v[\d.]+\s+|arcade |console )?(?:(?:the |here is (?:the )?)?(?:song|track|chart)s?\s*(?:list|included)|songs|tracks|曲目(?:列表|清单)?|收录曲目|歌曲列表|収録曲)(?: and charters)?\s*[:：]?\s*[*]*$");
        private static readonly Regex PvLine = Pattern(
            @"^\s*(?:[-*•]\s*)?[\[(]?PV[_ #:-]*(?<pv>[0-9]{1,9})[\])]?\s*(?:[-—:：➛→|.]+\s*|\s+)(?<name>.+)$");
        private static readonly Regex Named = Pattern(
            @"^(?:[-*•]\s*)?(?:(?:new |added )?(?:song|track)(?: name| title)?|曲名|新增歌曲|新曲|新增曲目)\s*[:：]\s*(?<name>.+)$");
        private static readonly Regex Numbered = Pattern(@"^(?:[0-9]{1,3}[\.、:)\-]\s*|[-*•・♡]\s+)(?<name>.+)$");
        private static readonly Regex PlainRow = Pattern(@"^(?<name>.+?)\s+[-–]\s+(?:easy|normal|hard|ex(?:treme)?)(?: and extreme)?$");
        private static readonly Regex TableRow = Pattern(@"^(?<pv>[0-9]{3,8})(?<name>.+?)(?:EXEX|EX|HD):\s*\d+(?:\.\d+)?(?:\s*\|.+)?$");
        private static readonly Regex TableCells = Pattern(@"<tr\b[^>]*>\s*<td\b[^>]*>\s*(?:<b>)?(\d{1,9})(?:</b>)?\s*</td>\s*<td\b[^>]*>([^<]{1,160})</td>.*?</tr>");
        private static readonly Regex Bullet = Pattern(@"<li\b[^>]*>");
        private static readonly Regex Translation = Pattern(@"^([^()（）]+?)\s*[(（]([^()（）]+)[)）]$");
        private static readonly Regex Renamed = Pattern(
            @"(?m)^\s*[-*]?\s*(?:renamed|改名)\s*[""“](?<old>[^""”\r\n]{1,160})[""”]\s*(?:to|为)\s*[""“](?<new>[^""”\r\n]{1,160})[""”]");
        private static readonly Regex Annotation = Pattern(
            @"(?:\s+//\s*(?:Normal|Hard|Extreme|Easy|\d)|\s*->\s*✩|:\s*\**(?:star rating|charted by)|\s*\((?:\d+\s+covers?|HD \+ EX|EX NC|[★☆]\d)[^)]*\)|\s+-\s+\d{1,2}(?:\.\d+)?\s*$|\s+EX(?:EX)?\s*[★☆]\d).*$");
        private static readonly Regex SongCredit = Pattern(@"^(?<name>.+?)(?::\s*song\s+by\s+|(?<=[)\]）])[-\s]*by\s*)(?<artist>.+)$");
        private static readonly Regex Port = Pattern(@"\s+(?:port from .+|custom song|(?:arcade |nc )?charts?|[-–]nc chart-|[-–] edit 3dpv|[(]project heartbeat .+?[)])$");
        private static readonly Regex Rating = Pattern(
            @"(?:\s+|[-─]+|(?=[\[(]))[\[(]?(?:(?:EX(?:EX)?(?:TREME)?|HARD|NORMAL|EASY|EXT)\b[\s,*/★☆0-9.+\-A-Z]*|EX(?:EX)?\d+(?:\.\d+)?\*?|(?:[★☆]\s*[0-9.]+|[0-9.]+\s*[★☆]))[\])]?$");
        private static readonly Regex Bundle = Pattern(
            @"\b(?:(?:song|chart|pv|mod|dlc|music|expansion|mini)[\s_-]*)?(?:pack[s0-9]*|collection|compilation|bundle|project|songs|tracks|charts|difficulties|patch|fix|update|rework|series|replacement|port[s]?|vol\.?\s*[0-9]+)\b|曲包|合集|整合包|詰め合わせ");
        private static readonly Regex Credit = Pattern(
            @"(?im)^\s*(?:music(?:\s*(?:and|&)\s*lyrics)?|artist|composer|作曲|作詞[・/、]作曲|原曲作者)\s*[:：]\s*([^\r\n]{1,100})\s*$");
        private static readonly Regex NonSong = Pattern(
            @"(?:https?[:：]|www\.|[\\<>]|(?:^|\s)(?:download|google drive|requirements?|installation|changes|dependencies|credits|changelog|song list|click here|readme|difficulty|added lyrics|bug fixes|coming soon|TBA|TBD|unknown|unused|reserved|removed|unreleased)\b|作者列出的依赖|未命名|下载地址|^PV[_ #:-]*\d+$)");
        private static readonly Regex Spaces = Pattern(@"\s+");
        private static readonly Regex Featuring = Pattern(@"(?:[\s,]+|[\[(（]\s*)(?:featuring\s+|feat[.．]\s*|feat\s+|ft\.\s*).+$");

        internal string Name => Names[0];
        // An unlabelled dash in a single-song post may separate the artist
        // and title in either order. Explicit credits never need guessing.
        internal bool UnorderedCredit { get; init; }

        internal static string Key(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 512)
                return "";
            var value = text.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
            return new string(value.Where(Char.IsLetterOrDigit).ToArray());
        }

        internal static string WithoutVocal(string value) => Featuring.Replace(value, "").Trim();

        private static bool Valid(string text) => text is { Length: > 0 and <= MaxName } &&
            !text.Any(Char.IsControl) && !NonSong.IsMatch(text) && Key(text).Length > 0;

        private static string Clean(string name) => Spaces.Replace(name ?? "", " ").Trim().Trim('*', '"', '“', '”', '「', '」').Trim();

        internal static bool IsCollection(string title) => !String.IsNullOrEmpty(title) &&
            title.Length <= 256 && Bundle.IsMatch(Port.Replace(title, ""));

        private static IEnumerable<string> Titles(string full)
        {
            foreach (var piece in full.Split(new[] { " | ", "｜", " / ", "/ ", " /", " – " }, StringSplitOptions.TrimEntries))
            {
                var pair = piece.Split(": ", 2);
                if (pair.Length == 2 && HasKana(pair[0]) != HasKana(pair[1]))
                {
                    yield return pair[0];
                    yield return pair[1];
                    continue;
                }
                var translation = Translation.Match(piece);
                if (translation.Success && HasKana(translation.Groups[1].Value) != HasKana(translation.Groups[2].Value) &&
                    !translation.Groups[2].Value.Contains("ver.", StringComparison.OrdinalIgnoreCase) &&
                    !translation.Groups[2].Value.Contains("mix", StringComparison.OrdinalIgnoreCase))
                {
                    yield return translation.Groups[1].Value;
                    yield return translation.Groups[2].Value;
                }
                else
                    yield return piece;
            }
        }

        internal static string TrackListText(string body, string description)
        {
            if (String.IsNullOrWhiteSpace(body) || body.Length > 256000)
                return null;
            try
            {
                // GB often supplies a one-line summary separately from a numbered list.
                var marked = Bullet.Replace(TableCells.Replace(body, "\nPV_$1 - $2\n"), "\n• ");
                var text = PackSource.PlainText(marked, 24000);
                if (marked == body && text.Length <= 2400 && (String.IsNullOrWhiteSpace(description) || text == description))
                    return null;
                return text.Split('\n').Any(s => s.Length <= 400 &&
                    (Heading.IsMatch(s) || Named.IsMatch(s) || PvLine.IsMatch(s))) ? text : null;
            }
            catch (RegexMatchTimeoutException)
            {
                // A malformed optional track list must not break feed refresh.
                return null;
            }
        }

        internal static IReadOnlyList<PublishedSong> From(SongPackRelease page, PackPvIndex index,
            SongPackRelease mirror = null, IReadOnlyList<TrackSheetClient.Row> sheet = null)
        {
            var result = new List<PublishedSong>();
            var byPv = new Dictionary<int, int>();
            var byName = new Dictionary<string, int>(StringComparer.Ordinal);
            void Add(int pv, IEnumerable<string> labels, string artist, string source)
            {
                // The second DMA column is often the original Japanese title.
                var names = labels.Where(n => n is { Length: > 0 and <= 512 })
                    .SelectMany(Titles)
                    .Select(Clean).Where(Valid).DistinctBy(Key).OrderByDescending(HasKana).Take(6).ToArray();
                if (names.Length == 0 || result.Count >= 1000)
                    return;
                artist = WithoutVocal(Clean(artist)).TrimEnd(',', ' ');
                if (!Valid(artist) || artist.Length > 76)
                    artist = "";
                // Changelogs often spell out a qualifier for a song already
                // present in a PV table, e.g. "Signal (studio remix)".
                if (pv == 0 && names.Length == 1 && Translation.Match(names[0]) is { Success: true } qualifier)
                {
                    var suffix = qualifier.Groups[2].Value;
                    var stem = qualifier.Groups[1].Value.Trim();
                    if (suffix.EndsWith(" remix", StringComparison.OrdinalIgnoreCase))
                        stem += " Remix";
                    if (byName.TryGetValue(Key(stem), out var position) && result[position].Pv != 0 &&
                        !byName.ContainsKey(Key(names[0])))
                        names = new[] { stem, names[0] };
                }
                var pos = pv > 0 && byPv.TryGetValue(pv, out var existing) ? existing :
                    names.Select(n => byName.GetValueOrDefault(Key(n), -1)).FirstOrDefault(i =>
                        i >= 0 && (pv == 0 || result[i].Pv == 0), -1);
                if (pos >= 0)
                {
                    var previous = result[pos];
                    if (!previous.Names.Select(Key).Intersect(names.Select(Key)).Any())
                        return; // Don't attach a conflicting hint to a registered PV.
                    names = previous.Names.Concat(names).DistinctBy(Key).OrderByDescending(HasKana).Take(6).ToArray();
                    result[pos] = previous with
                    {
                        Pv = Math.Max(pv, previous.Pv), Names = names,
                        Artist = previous.Artist.Length == 0 ? artist : previous.Artist
                    };
                }
                else
                {
                    pos = result.Count;
                    result.Add(new PublishedSong(pv, names, artist, source));
                }
                foreach (var name in names)
                    byName.TryAdd(Key(name), pos);
                if (pv > 0)
                    byPv[pv] = pos;
            }

            foreach (var id in new[] { page.Id, page.MirrorId }.Where(id => id != 0).Distinct().Order())
            {
                if (index?.Titles?.TryGetValue(id, out var table) != true)
                    continue;
                foreach (var (pv, names) in table.OrderBy(pair => pair.Key))
                    Add(pv, names, "", id < 0 ? "Diva 云盘登记" : "香蕉网登记线索");
            }
            if (sheet != null)
                foreach (var row in sheet)
                    Add(row.Pv, row.Titles, row.Artist, "作者公开表格");
            foreach (var post in new[] { page, mirror }.Where(p => p != null && page.MatchesId(p.Id)))
            {
                // A new display name does not imply a new song. Only accept an
                // explicit rename for one registered title on this very page.
                foreach (Match rename in Renamed.Matches(post.Changes ?? ""))
                {
                    var before = Key(rename.Groups["old"].Value);
                    var after = Clean(rename.Groups["new"].Value);
                    if (!Valid(after) || !byName.TryGetValue(before, out var position) ||
                        byName.ContainsKey(Key(after)) ||
                        result.Count(s => s.Names.Any(n => Key(n) == before)) != 1)
                        continue;
                    var original = result[position];
                    result[position] = original with { Names = original.Names.Prepend(after).Take(6).ToArray() };
                    byName.Add(Key(after), position);
                }
                foreach (var text in new[] { post.TrackNotes ?? post.Description, post.Changes }.Distinct())
                    foreach (var (pv, title, artist) in Lines(text))
                        Add(pv, new[] { title }, artist, "作者公布");
            }

            // Only interpret a page title as a song for a plausible single-song post.
            // It may supply an artist or another name for a registered single.
            if (result.Count <= 1 && page.Title is { Length: > 0 and <= 256 } && !IsCollection(page.Title))
            {
                var title = Port.Replace(Rating.Replace(Clean(page.Title), ""), "").Trim();
                var credit = Credit.Match(page.Description ?? "").Groups[1].Value;
                if (credit.Length > 0 && title.EndsWith($"『{credit}』", StringComparison.OrdinalIgnoreCase))
                    title = title[..^(credit.Length + 2)].Trim();
                var parts = title.Split(new[] { " - ", " — ", " – ", " by " }, 2, StringSplitOptions.TrimEntries);
                var unordered = parts.Length == 2 && result.Count == 0 && String.IsNullOrWhiteSpace(credit) &&
                    !title.Contains(" by ", StringComparison.OrdinalIgnoreCase);
                if (parts.Length == 2)
                {
                    var soundtrack = page.Title.EndsWith(" Charts", StringComparison.OrdinalIgnoreCase) &&
                        (page.Description?.Contains(parts[1] + " from " + parts[0], StringComparison.OrdinalIgnoreCase) ?? false);
                    var reverse = soundtrack || result.Count == 1 && result[0].Names.Any(n => Key(n) == Key(parts[1])) ||
                        !String.IsNullOrEmpty(credit) && Key(credit) == Key(parts[0]);
                    title = parts[reverse ? 1 : 0];
                    if (!soundtrack && String.IsNullOrWhiteSpace(credit))
                        credit = parts[reverse ? 0 : 1];
                }
                if (result.Count == 0 || result[0].Names.Any(n => Titles(title).Any(t => Key(t) == Key(n))))
                {
                    Add(0, new[] { title }, credit, "发布页标题");
                    if (unordered && result.Count == 1 && result[0].Artist.Length > 0)
                        result[0] = result[0] with { UnorderedCredit = true };
                }
            }
            return result;
        }

        private static bool HasKana(string name) => name.Any(c => c is >= '\u3040' and <= '\u30ff');

        private static IEnumerable<(int Pv, string Title, string Artist)> Lines(string text)
        {
            if (String.IsNullOrWhiteSpace(text))
                yield break;
            var listing = false;
            foreach (var value in text.Split('\n').Take(1000))
            {
                if (value.Length > 400)
                {
                    listing = false;
                    continue;
                }
                var line = value.Trim();
                if (Heading.IsMatch(line))
                {
                    listing = true;
                    continue;
                }
                var match = PvLine.Match(line);
                if (!match.Success)
                    match = TableRow.Match(line);
                int.TryParse(match.Groups["pv"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pv);
                if (!match.Success)
                    match = Named.Match(line);
                if (!match.Success && listing)
                    match = Numbered.Match(line);
                if (!match.Success && listing)
                    match = PlainRow.Match(line);
                if (!match.Success)
                {
                    if (listing && line.Length > 0)
                        listing = false;
                    continue;
                }
                var title = Annotation.Replace(match.Groups["name"].Value.Trim(), "").Trim();
                var artist = "";
                var credit = SongCredit.Match(title);
                if (credit.Success)
                {
                    title = credit.Groups["name"].Value.Trim();
                    artist = credit.Groups["artist"].Value.Trim();
                }
                title = Rating.Replace(title.Replace('（', '(').Replace('）', ')'), "").Trim().TrimEnd('-', '/', ' ').Trim();
                if (title.Length != 0 && !title.EndsWith('…') && !title.EndsWith("[EX", StringComparison.OrdinalIgnoreCase) && !Bundle.IsMatch(title))
                    yield return (pv, title, artist);
            }
        }
    }
}
