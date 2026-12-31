using Microsoft.VisualBasic.FileIO;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    // Only consulted on an explicit preview when the post lacks numbered songs.
    // A sheet is never a download source, an installation record or link evidence.
    internal sealed class TrackSheetClient
    {
        internal sealed record Row(int Pv, string[] Titles, string Artist);

        private const int Limit = 512 * 1024;
        private static readonly HttpClient Shared = new(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = Limit };
        private readonly HttpClient http;
        private readonly Dictionary<string, (DateTimeOffset Time, Row[] Rows)> cache = new();

        internal TrackSheetClient(HttpClient http = null) => this.http = http ?? Shared;

        private static readonly Regex Link = new(
            @"(?<![a-z0-9=/:])https://(?:docs\.google\.com/spreadsheets/d/|bit\.ly/)[^\s""'<>)]{1,512}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        private static readonly Regex Label = new(
            @"(?:song|track)\s*(?:list|info|sheet)|曲目表|歌单|収録曲",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal static string Find(string body)
        {
            if (String.IsNullOrWhiteSpace(body) || body.Length > 256000 ||
                !body.Contains("docs.google.com/spreadsheets/", StringComparison.OrdinalIgnoreCase) &&
                !body.Contains("bit.ly/", StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                var text = WebUtility.HtmlDecode(body);
                string found = null;
                foreach (Match link in Link.Matches(text))
                {
                    var address = link.Value.TrimEnd('.', ',', '!', ']');
                    var start = Math.Max(0, link.Index - 200);
                    var context = text[start..Math.Min(text.Length, link.Index + link.Length + 200)];
                    if (!Label.IsMatch(context))
                        continue;
                    var sheet = Canonical(address);
                    if (sheet == null && ShortLink(address))
                    {
                        var after = text[(link.Index + link.Length)..Math.Min(text.Length, link.Index + link.Length + 200)];
                        // The author has to identify this exact link as a sheet,
                        // not just place another short URL near the track list.
                        if (Regex.IsMatch(after, @"(?i)^[""'][^<>]{0,110}>[^<>]*(?:google\s*(?:spread)?sheet|谷歌表格)"))
                            sheet = address;
                    }
                    if (sheet == null)
                        continue;
                    // Multiple pack-specific links cannot be disambiguated safely.
                    if (found != null && sheet != found)
                        return null;
                    found = sheet;
                }
                return found;
            }
            catch (RegexMatchTimeoutException) { return null; }
        }

        private static bool ShortLink(string url) => url != null &&
            Regex.IsMatch(url, @"\Ahttps://bit\.ly/[A-Za-z0-9_-]{3,80}\z");

        // Rebuild the API address from the public document and tab identifiers.
        // Never forward upstream query parameters, credentials or other redirects.
        private static string Canonical(string url)
        {
            if (String.IsNullOrWhiteSpace(url) || url.Length > 600 || url.Contains('\\'))
                return null;
            var match = Regex.Match(url,
                @"\Ahttps://docs\.google\.com/spreadsheets/d/([A-Za-z0-9_-]{20,120})(?:/(?:edit|view|preview|htmlview)?)?(?:[?#][^\s]*)?\z");
            if (!match.Success)
                return null;
            var gid = Regex.Match(url, @"[?#&]gid=([0-9]{1,10})(?=[&#]|\z)");
            return "https://docs.google.com/spreadsheets/d/" + match.Groups[1].Value +
                (gid.Success ? "?gid=" + gid.Groups[1].Value : "");
        }

        internal async Task<Row[]> ReadAsync(string address, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (address == null)
                return Array.Empty<Row>();
            if (cache.TryGetValue(address, out var cached) && DateTimeOffset.UtcNow - cached.Time < TimeSpan.FromMinutes(10))
                return cached.Rows;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(9));
            var url = Canonical(address);
            if (url == null && ShortLink(address))
            {
                // Only inspect the first response's headers for a direct Sheets link.
                using var head = new HttpRequestMessage(HttpMethod.Head, address);
                using var redirect = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)redirect.StatusCode is 301 or 302 or 303 or 307 or 308)
                    url = Canonical(redirect.Headers.Location?.OriginalString);
            }
            if (url == null)
                return Array.Empty<Row>();
            var sheet = new Uri(url);
            var query = sheet.GetLeftPart(UriPartial.Path) + "/gviz/tq?tqx=out:csv&headers=0&range=A1:L1001" +
                (sheet.Query.Length > 1 ? "&" + sheet.Query[1..] : "");
            using var response = await http.GetAsync(query, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK ||
                !String.Equals(response.Content.Headers.ContentType?.MediaType, "text/csv", StringComparison.OrdinalIgnoreCase) ||
                response.Content.Headers.ContentLength > Limit)
                return Array.Empty<Row>();
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (bytes.Length > Limit)
                return Array.Empty<Row>();
            var rows = await Task.Run(() => Parse(Encoding.UTF8.GetString(bytes), timeout.Token), timeout.Token);
            token.ThrowIfCancellationRequested();
            if (rows.Length > 0)
            {
                if (cache.Count >= 24)
                    cache.Clear();
                cache[address] = (DateTimeOffset.UtcNow, rows);
            }
            return rows;
        }

        internal static Row[] Parse(string csv, CancellationToken token)
        {
            using var parser = new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')))
            {
                TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true
            };
            parser.SetDelimiters(",");
            var rows = new List<Row>();
            var seen = new HashSet<int>();
            int pv = -1, artist = -1;
            var titles = new List<int>();
            try
            {
                for (var line = 0; line < 1001 && !parser.EndOfData; line++)
                {
                    token.ThrowIfCancellationRequested();
                    var fields = parser.ReadFields();
                    if (fields == null || fields.Length > 12)
                        break;
                    if (pv < 0)
                    {
                        if (line >= 8)
                            break;
                        var keys = fields.Select(PublishedSong.Key).ToArray();
                        titles = Enumerable.Range(0, keys.Length).Where(i => keys[i] is "SONG" or "SONGNAME"
                            or "SONGTITLE" or "ENGLISHNAME" or "JAPANESENAME" or "SONGNAMEENJPN" or "TRACKTITLE"
                            or "曲名" or "歌名" or "歌曲名").ToList();
                        if (titles.Count == 0)
                            continue;
                        pv = Array.FindIndex(keys, k => k is "PV" or "PVID" or "PVNO" or "PV编号");
                        // Sheets can leave a numeric column's header blank in CSV.
                        if (pv < 0 && keys[0].Length == 0 && titles.Count >= 2)
                            pv = 0;
                        artist = Array.FindIndex(keys, k => k is "ARTIST" or "ARTISTS" or "PRODUCER" or "ARTISTSPRODUCERS"
                            or "MAINTRACKVOCALISTS" or "作曲" or "歌手");
                        continue;
                    }
                    // Stop at a repeated header instead of reading a sequel's tracks.
                    var number = Regex.Match(fields.ElementAtOrDefault(pv) ?? "", @"(?i)^(?:pv[_ -]?)?([0-9]{1,8})$");
                    if (!number.Success || !Int32.TryParse(number.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                        out var id) || id <= 0)
                        break;
                    var names = titles.Select(i => fields.ElementAtOrDefault(i)).Where(n => !String.IsNullOrWhiteSpace(n)).ToArray();
                    if (names.Length == 0 || !seen.Add(id))
                        continue;
                    var credit = fields.ElementAtOrDefault(artist) ?? "";
                    if (credit.Contains(" / ") || credit.Contains(" | ") || credit.Contains('\n'))
                        credit = "";
                    rows.Add(new Row(id, names, credit));
                }
            }
            catch (MalformedLineException) { return Array.Empty<Row>(); }
            return rows.ToArray();
        }
    }
}
