using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed class DivaPackClient
    {
        private const string Posts = "https://divamodarchive.com/api/v1/posts";
        private const int PageSize = 100;
        private static readonly Regex BananaLinks = new(
            @"https?://(?:www\.)?gamebanana\.com/mods/([0-9]+)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        private readonly HttpClient client;

        internal DivaPackClient(HttpClient client = null) => this.client = client ?? SongPackClient.Shared;

        internal async Task<PackPvIndex> ReadPvIndexAsync(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            // One fixed public URL. The local list never leaves the machine.
            var html = await client.GetStringAsync(PackPvIndex.Address, timeout.Token).ConfigureAwait(false);
            return await Task.Run(() => PackPvIndex.Parse(html, token), token).ConfigureAwait(false);
        }

        internal async Task<SongPackRelease> LookupAsync(int key, CancellationToken token)
        {
            if (key >= 0 || !PackPage.IsRemote(key))
                throw new ArgumentException("Diva 云盘编号无效。");
            using var response = await client.GetAsync($"{Posts}/{-key}", token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                return null;
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var release = Parse(json.RootElement);
            return release?.Id == key ? release : null;
        }

        // Each song listing already includes the files and authors. Reading the
        // pages is much cheaper than querying every installed post individually.
        internal async Task<PackSyncResult> SyncAsync(PackCatalog cache, IEnumerable<int> tracked,
            IProgress<string> progress, CancellationToken token)
        {
            var items = new Dictionary<int, SongPackRelease>();
            var seen = new HashSet<int>();
            var skipped = new HashSet<int>();
            try
            {
                for (var page = 0; ; page++)
                {
                    progress?.Report($"读取 Diva 云盘曲包 · 第 {page + 1} 页");
                    var url = $"{Posts}?sort=time:desc&filter=post_type=Song&offset={page * PageSize}&limit={PageSize}";
                    using var response = await client.GetAsync(url, token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                    var rows = json.RootElement;
                    if (rows.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Diva 云盘返回了无法识别的目录。");
                    // A full page of filtered records is valid. Reject a server
                    // that ignores the offset without treating those posts as public.
                    foreach (var row in rows.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var number) ||
                            number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var id) ||
                            id <= 0 || !seen.Add(id))
                            throw new InvalidDataException("Diva 云盘返回了重复或缺少编号的目录项。");
                        if (Flag(row, "private") || Flag(row, "explicit") ||
                            Text(row, "post_type") is { } type && type != "Song")
                            continue;
                        var release = Parse(row);
                        if (release == null)
                            skipped.Add(-id);
                        else
                            items.Add(release.Id, release);
                    }
                    if (rows.GetArrayLength() < PageSize)
                        break;
                }
                token.ThrowIfCancellationRequested();
                if (items.Count == 0)
                    throw new InvalidDataException("Diva 云盘未返回可用曲包。");
                var missing = cache.Releases.Keys.Concat(tracked).Where(id => id < 0).Distinct().Except(items.Keys)
                    .Except(skipped).ToArray();
                return new PackSyncResult(items.Values.ToArray(), missing, "", true) { SkippedPublicMetadata = skipped.Count > 0 };
            }
            catch (Exception ex) when (SongPackClient.IsRemoteError(ex, token))
            {
                // A partial listing cannot establish the first-sync baseline or prove deletions.
                return new PackSyncResult(Array.Empty<SongPackRelease>(), Array.Empty<int>(),
                    "Diva 云盘暂时无法同步，已保留上次记录。", false);
            }
        }

        internal static SongPackRelease Parse(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var number) ||
                number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var id) || id <= 0 ||
                Text(row, "post_type") != "Song" || Flag(row, "private") || Flag(row, "explicit") ||
                !row.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String ||
                !time.TryGetDateTimeOffset(out var updated) || updated.ToUnixTimeSeconds() <= 0 ||
                String.IsNullOrWhiteSpace(Text(row, "name")))
                return null;
            var names = Elements(row, "file_names").ToArray();
            var sizes = Elements(row, "file_sizes").ToArray();
            var sources = new List<PackSource>();
            var i = 0;
            foreach (var file in Elements(row, "files"))
            {
                var index = i++;
                if (file.ValueKind != JsonValueKind.String || !PackSource.TryParse(file.GetString(), out var uri))
                    continue;
                var name = index < names.Length && names[index].ValueKind == JsonValueKind.String ? names[index].GetString() : null;
                long? size = index < sizes.Length && sizes[index].ValueKind == JsonValueKind.Number &&
                    sizes[index].TryGetInt64(out var bytes) && bytes is > 0 and <= 1000000000000000 ? bytes : null;
                var label = String.IsNullOrWhiteSpace(name) ? $"文件 {index + 1}" : name;
                if (size.HasValue)
                    label += "  ·  " + StringConverters.FormatSize(size.Value);
                var direct = uri.AbsoluteUri == $"{Posts}/{id}/download/{index}";
                sources.Add(new PackSource(label, uri.AbsoluteUri, direct, name, size));
            }

            var text = Text(row, "text") ?? String.Empty;
            sources.AddRange(PackSource.FromText(text, "作者正文中的链接"));
            var authors = String.Join("、", Elements(row, "authors").Select(author => Text(author, "display_name"))
                .Where(name => !String.IsNullOrWhiteSpace(name)));
            var dependencies = String.Join("、", Elements(row, "dependencies").Select(item => Text(item, "name"))
                .Where(name => !String.IsNullOrWhiteSpace(name)));
            var banana = BananaLinks.Matches(text).Select(m =>
                Int32.TryParse(m.Groups[1].Value, out var value) ? value : 0).Distinct().ToArray();
            return new SongPackRelease
            {
                Id = -id,
                Title = WebUtility.HtmlDecode(Text(row, "name")).Trim(),
                Author = String.IsNullOrWhiteSpace(authors) ? "未知作者" : authors,
                Credits = Elements(row, "authors").Select(author => Text(author, "name"))
                    .Where(name => name is { Length: >= 2 and <= 120 }).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray(),
                Category = "Song",
                Updated = updated.ToUnixTimeSeconds(),
                Version = Text(row, "version")?.Trim(),
                Description = (dependencies.Length > 0 ? $"作者列出的依赖：{dependencies}\n\n" : "") +
                    PackSource.PlainText(text),
                TrackNotes = PublishedSong.TrackListText(text, null),
                TrackSheet = TrackSheetClient.Find(text),
                Cover = ImageUrl(row),
                LinkedGameBananaId = banana.Length == 1 ? banana[0] : 0,
                Sources = sources.DistinctBy(s => s.Url).ToArray()
            };
        }

        private static string Text(JsonElement row, string name) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        private static bool Flag(JsonElement row, string name) =>
            row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;

        private static Uri ImageUrl(JsonElement row)
        {
            foreach (var name in new[] { "image", "image_url", "thumbnail", "thumbnail_url", "cover", "cover_url", "icon" })
            {
                if (!row.TryGetProperty(name, out var field))
                    continue;
                var raw = field.ValueKind == JsonValueKind.String ? field.GetString() :
                    field.ValueKind == JsonValueKind.Object && field.TryGetProperty("url", out var url) &&
                    url.ValueKind == JsonValueKind.String ? url.GetString() : null;
                if (PackSource.TryParse(raw, out var image))
                    return image;
            }
            return null;
        }

        private static IEnumerable<JsonElement> Elements(JsonElement row, string name) =>
            row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Array
                ? field.EnumerateArray() : Enumerable.Empty<JsonElement>();
    }
}
