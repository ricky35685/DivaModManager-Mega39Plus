using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using HtmlAgilityPack;

namespace DivaModManager.SongPacks
{
    // Keep confirmed DMA registrations separate from user-entered GB references.
    // Reserved numbers (and links in the notes) are never proof of ownership.
    internal sealed record PackPvIndex(DateTimeOffset Fetched, Dictionary<int, int[]> ByPost)
    {
        internal const string Address = "https://divamodarchive.com/pv_spreadsheet";

        // Absent in older caches. Keys in Titles are signed public page IDs.
        public Dictionary<int, int[]> BananaHints { get; init; }
        public Dictionary<int, Dictionary<int, string[]>> Titles { get; init; }
        internal bool HasTitles => BananaHints != null && Titles?.Any(p =>
            p.Value?.Any(e => e.Value is { Length: > 0 }) == true) == true;

        internal bool IsUsable => ByPost?.Count > 0 && ByPost.All(p => p.Key < 0 && p.Key != Int32.MinValue &&
            p.Value is { Length: > 0 } && p.Value.All(id => id > 0)) &&
            (BananaHints == null || BananaHints.All(p => p.Key > 0 && p.Value is { Length: > 0 } && p.Value.All(id => id > 0))) &&
            (Titles == null || Titles.All(p => PackPage.IsRemote(p.Key) && p.Value != null &&
                p.Value.All(n => n.Key > 0 && n.Value != null && n.Value.All(t => t is { Length: > 0 and <= 512 }))));

        internal static PackPvIndex Parse(string html, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var document = new HtmlDocument { OptionFixNestedTags = true, OptionMaxNestedChildNodes = 100 };
            document.LoadHtml(html);
            var result = new Dictionary<int, HashSet<int>>();
            var hints = new Dictionary<int, HashSet<int>>();
            var titles = new Dictionary<int, Dictionary<int, string[]>>();
            void Add(int key, int pv, params string[] names)
            {
                var target = key < 0 ? result : hints;
                if (!target.TryGetValue(key, out var set))
                    target.Add(key, set = new HashSet<int>());
                set.Add(pv);
                var text = names.Select(t => HtmlEntity.DeEntitize(t).Trim())
                    .Where(t => t.Length is > 0 and <= 512).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (text.Length == 0)
                    return;
                if (!titles.TryGetValue(key, out var tracks))
                    titles.Add(key, tracks = new Dictionary<int, string[]>());
                tracks.TryAdd(pv, text);
            }
            foreach (var row in document.DocumentNode.Descendants("tr"))
            {
                token.ThrowIfCancellationRequested();
                var cells = row.Elements("td").Take(4).ToArray();
                if (cells.Length < 4 || !Int32.TryParse(cells[0].InnerText.Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var pv) || pv <= 0)
                    continue;
                foreach (var link in cells[3].Descendants("a"))
                {
                    var url = link.GetAttributeValue("href", "").Trim();
                    if (url.StartsWith("/post/", StringComparison.Ordinal))
                        url = "https://divamodarchive.com" + url;
                    if (!PackPage.TryParse(url, out var key) || key >= 0 ||
                        !url.TrimEnd('/').Equals(PackPage.Url(key), StringComparison.OrdinalIgnoreCase))
                        continue;
                    Add(key, pv, cells[1].InnerText, cells[2].InnerText);
                }

                // Legacy reservations put a canonical GameBanana mod URL after
                // "track - pack" in the third column. Never follow the URL, use
                // author/profile links, or take arbitrary numbers as page IDs.
                if (!cells[1].HasClass("red-background") || !cells[2].HasClass("red-background") ||
                    cells[3].Descendants("a").Any())
                    continue;
                var links = cells[2].Descendants("a").Take(2).ToArray();
                if (links.Length != 1)
                    continue;
                var address = links[0].GetAttributeValue("href", "").Trim().TrimEnd('/');
                if (!PackPage.TryParse(address, out var banana) || banana <= 0 ||
                    !address.Equals(PackPage.Url(banana), StringComparison.OrdinalIgnoreCase))
                    continue;
                var note = String.Concat(cells[2].ChildNodes.TakeWhile(n => n != links[0])
                    .Where(n => n.NodeType == HtmlNodeType.Text).Select(n => n.InnerText)).Trim();
                var split = note.LastIndexOf(" - ", StringComparison.Ordinal);
                Add(banana, pv, split > 0 ? note[..split] : note);
            }
            if (result.Count == 0)
                throw new InvalidDataException("未能识别 Diva 云盘的 PV 登记表。");
            return new PackPvIndex(DateTimeOffset.UtcNow, result.ToDictionary(p => p.Key, p => p.Value.Order().ToArray()))
            {
                BananaHints = hints.ToDictionary(p => p.Key, p => p.Value.Order().ToArray()),
                Titles = titles
            };
        }
    }
}
