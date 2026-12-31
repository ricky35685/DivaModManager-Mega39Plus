using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using HtmlAgilityPack;

namespace DivaModManager.SongPacks
{
    // Public registration metadata is only a matching hint. The spreadsheet
    // also contains reservations, stock songs and unrelated author links.
    internal sealed record PackPvIndex(DateTimeOffset Fetched, Dictionary<int, int[]> ByPost)
    {
        internal const string Address = "https://divamodarchive.com/pv_spreadsheet";

        internal static PackPvIndex Parse(string html, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var document = new HtmlDocument { OptionFixNestedTags = true, OptionMaxNestedChildNodes = 100 };
            document.LoadHtml(html);
            var result = new Dictionary<int, HashSet<int>>();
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
                    if (!result.TryGetValue(key, out var set))
                        result.Add(key, set = new HashSet<int>());
                    set.Add(pv);
                }
            }
            if (result.Count == 0)
                throw new InvalidDataException("未能识别 Diva 云盘的 PV 登记表。");
            return new PackPvIndex(DateTimeOffset.UtcNow, result.ToDictionary(p => p.Key, p => p.Value.OrderBy(id => id).ToArray()));
        }
    }
}
