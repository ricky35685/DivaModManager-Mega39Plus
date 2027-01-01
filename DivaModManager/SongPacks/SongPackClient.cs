using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    internal sealed record PackSyncResult(
        IReadOnlyList<SongPackRelease> Releases, IReadOnlyList<int> Missing, string Error, bool DiscoveryComplete)
    {
        internal bool SkippedPublicMetadata { get; init; }
    }

    /// <summary>Only sync public metadata. File transfers require a separate user action.</summary>
    internal sealed class SongPackClient
    {
        private const int PageSize = 50;
        private const string Properties = "_idRow,_sName,_sVersion,_aSubmitter,_tsDateUpdated,_tsDateAdded," +
            "_aCategory,_aRootCategory,_aGame,_bIsNsfw,_aAlternateFileSources,_aLatestUpdates,_aFiles,_sDescription,_sText," +
            "_aStudio,_aCredits,_aPreviewMedia";

        internal static readonly HttpClient Shared = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(35),
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };

        private readonly HttpClient client;

        internal SongPackClient(HttpClient client = null) => this.client = client ?? Shared;

        // v6 supports category sorting. v11 Multi also returns the author-supplied version
        // for a first release without an update post. Never pair Multi results by index.
        internal async Task<PackSyncResult> SyncAsync(
            IEnumerable<int> trackedIds, IReadOnlyDictionary<int, SongPackRelease> cache,
            long since, bool full, IProgress<string> progress, CancellationToken token)
        {
            var ids = new HashSet<int>(trackedIds.Where(id => id > 0));
            var seen = new HashSet<int>();
            var listed = new HashSet<int>();
            var error = String.Empty;
            var complete = false;
            try
            {
                for (var page = 1; ; page++)
                {
                    progress?.Report(full ? $"读取曲包目录 · 第 {page} 页" : "检查首次发布…");
                    var (items, hasMore) = await ReadIndexAsync(page, false, token, seen).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        listed.Add(item.Id);
                        if (full || !cache.TryGetValue(item.Id, out var known) || known.Updated < item.Updated)
                            ids.Add(item.Id);
                    }
                    if (!hasMore || (!full && items.Any(item => item.Published < since)))
                        break;
                }
                if (!full)
                {
                    progress?.Report("检查最近的更新公告…");
                    var (items, _) = await ReadIndexAsync(1, true, token).ConfigureAwait(false);
                    foreach (var item in items)
                        if (!cache.TryGetValue(item.Id, out var known) || known.Updated < item.Updated)
                            ids.Add(item.Id);
                }
                complete = true;
            }
            catch (Exception ex) when (IsRemoteError(ex, token))
            {
                error = "曲包目录获取失败，仍会检查已关注的条目。";
            }

            var result = await FetchTrackedAsync(ids, progress, token, complete, error).ConfigureAwait(false);
            // Truncated Multi responses have also been seen with HTTP 200. A
            // listed page without corresponding details is not a confirmed
            // deletion and may be the other half of an ambiguous name match.
            if (full && result.Missing.Any(listed.Contains))
                return result with
                {
                    DiscoveryComplete = false, Missing = result.Missing.Where(id => !listed.Contains(id)).ToArray(),
                    Error = "香蕉网的目录和发布页详情未完全对应，请稍后再同步。"
                };
            return result;
        }

        // Batch updates only need the selected publication IDs. Do not move
        // the discovery watermark when no discovery pages were requested.
        internal async Task<PackSyncResult> FetchTrackedAsync(IReadOnlyCollection<int> ids,
            IProgress<string> progress, CancellationToken token, bool complete = false, string error = "",
            bool continueAfterError = false)
        {
            var releases = new List<SongPackRelease>();
            var missing = new List<int>();
            int checkedCount = 0;
            foreach (var batch in ids.Chunk(PageSize))
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"正在核对版本和下载来源 · {checkedCount} / {ids.Count}");
                try
                {
                    var records = await FetchAsync(batch, token).ConfigureAwait(false);
                    releases.AddRange(records);
                    missing.AddRange(batch.Except(records.Select(item => item.Id)));
                }
                catch (Exception ex) when (IsRemoteError(ex, token))
                {
                    // Avoid advancing the new-release watermark over an interrupted batch.
                    complete = false;
                    error = "部分曲包未能刷新，已保留上次记录。请检查网络后重试。";
                    if (!continueAfterError || ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
                        break;
                }
                checkedCount += batch.Length;
            }
            token.ThrowIfCancellationRequested();
            return new PackSyncResult(releases, missing, error, complete);
        }

        internal async Task<SongPackRelease> LookupAsync(int id, CancellationToken token)
        {
            if (id <= 0)
                throw new ArgumentOutOfRangeException(nameof(id));
            var releases = await FetchAsync(new[] { id }, token).ConfigureAwait(false);
            return releases.SingleOrDefault();
        }

        private async Task<((int Id, long Published, long Updated)[] Items, bool HasMore)> ReadIndexAsync(
            int page, bool updates, CancellationToken token, HashSet<int> seen = null)
        {
            var order = updates ? "_tsDateUpdated" : "_tsDateAdded";
            var url = $"https://gamebanana.com/apiv6/Mod/ByCategory?_aCategoryRowIds[]={SongPackRelease.CategoryId}" +
                $"&_csvProperties=_idRow,_tsDateAdded,_tsDateUpdated,_bIsNsfw&_nPerpage={PageSize}" +
                $"&_aArgs[]=_sbIsNsfw%20=%20false&_sOrderBy={order},DESC&_nPage={page}";
            using var response = await client.GetAsync(url, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
            var items = json.RootElement.EnumerateArray()
                .Where(row => !Flag(row, "_bIsNsfw") && Id(row) > 0 && Time(row, "_tsDateAdded") > 0)
                .Select(row => (Id(row), Time(row, "_tsDateAdded"), Time(row, "_tsDateUpdated"))).ToArray();
            // Determine pagination before filtering. API pages sometimes include hidden records.
            var pageLength = json.RootElement.GetArrayLength();
            if (page == 1 && pageLength == 0)
                throw new InvalidDataException("没有收到有效的曲包目录。");
            var total = response.Headers.TryGetValues("X-GbApi-Metadata_nRecordCount", out var counts) &&
                Int32.TryParse(counts.FirstOrDefault(), out var count) ? count : Int32.MaxValue;
            if (seen != null)
            {
                if (total != Int32.MaxValue && pageLength != Math.Clamp(total - (page - 1) * PageSize, 0, PageSize))
                    throw new InvalidDataException("香蕉网返回的目录页不完整。");
                foreach (var row in json.RootElement.EnumerateArray())
                    if (Id(row) <= 0 || !seen.Add(Id(row)) || !Flag(row, "_bIsNsfw") && Time(row, "_tsDateAdded") <= 0)
                        throw new InvalidDataException("香蕉网返回了重复或缺少信息的目录页。");
            }
            return (items, pageLength >= PageSize && page * PageSize < total);
        }

        private async Task<IReadOnlyList<SongPackRelease>> FetchAsync(int[] ids, CancellationToken token)
        {
            var url = $"https://gamebanana.com/apiv11/Mod/Multi?_csvProperties={Properties}&_csvRowIds={String.Join(",", ids)}";
            using var response = await client.GetAsync(url, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                // A single deleted post can invalidate the entire Multi request.
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                if (body.Contains("NO_SUCH_RECORD", StringComparison.Ordinal))
                {
                    if (ids.Length == 1)
                        return Array.Empty<SongPackRelease>();
                    var half = ids.Length / 2;
                    var first = await FetchAsync(ids[..half], token).ConfigureAwait(false);
                    var second = await FetchAsync(ids[half..], token).ConfigureAwait(false);
                    return first.Concat(second).ToArray();
                }
            }
            response.EnsureSuccessStatusCode();
            using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
            return json.RootElement.EnumerateArray()
                .Where(row => ids.Contains(Id(row)))
                .Select(Parse).Where(record => record != null)
                .DistinctBy(record => record.Id).ToArray();
        }

        private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
        {
            var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            if (json.RootElement.ValueKind == JsonValueKind.Array)
                return json;
            json.Dispose();
            throw new InvalidDataException("GameBanana 返回了无法识别的数据。");
        }

        internal static bool IsRemoteError(Exception ex, CancellationToken token) =>
            !token.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException
                or InvalidDataException or OperationCanceledException or System.Text.RegularExpressions.RegexMatchTimeoutException;

        internal static SongPackRelease Parse(JsonElement row)
        {
            var id = Id(row);
            var category = Field(row, "_aCategory");
            var published = Time(row, "_tsDateAdded");
            var title = Text(row, "_sName");
            if (id <= 0 || published == 0 || String.IsNullOrWhiteSpace(title) || Flag(row, "_bIsNsfw") ||
                Id(Field(row, "_aGame")) != SongPackRelease.GameId ||
                (Id(Field(row, "_aRootCategory")) != SongPackRelease.CategoryId && Id(category) != SongPackRelease.CategoryId))
                return null;

            var updates = Rows(row, "_aLatestUpdates").OrderByDescending(u => Time(u, "_tsDateAdded")).ToArray();
            var update = updates.FirstOrDefault();
            var previous = updates.Skip(1).FirstOrDefault(u => Time(u, "_tsDateAdded") > 0 &&
                !String.IsNullOrWhiteSpace(Text(u, "_sVersion")));
            var version = Text(row, "_sVersion");
            if (String.IsNullOrWhiteSpace(version))
                version = Text(update, "_sVersion");
            var notes = Text(update, "_sText");
            var changes = Rows(update, "_aChangeLog")
                .Select(c => Text(c, "text") ?? Text(c, "_sText")).Where(c => !String.IsNullOrWhiteSpace(c)).ToList();
            changes.Insert(0, notes);
            var changeText = String.Join("\n", changes);
            var description = Text(row, "_sDescription");
            var body = Text(row, "_sText");

            var sources = new List<PackSource>();
            foreach (var alternate in Rows(row, "_aAlternateFileSources"))
            {
                if (PackSource.TryParse(WebUtility.HtmlDecode(Text(alternate, "url")), out var url))
                    sources.Add(new PackSource(PackSource.PlainText(Text(alternate, "description"), 220), url.AbsoluteUri));
            }
            sources.AddRange(PackSource.FromText(changeText, "更新公告中的链接"));
            sources.AddRange(PackSource.FromText(body, "作者正文中的链接"));
            sources.AddRange(PackSource.FromText(description, "简介中的链接"));
            foreach (var file in Rows(row, "_aFiles"))
            {
                var fileId = Id(file);
                if (fileId <= 0 || Flag(file, "_bIsArchived"))
                    continue;
                var name = Text(file, "_sFile");
                var size = Number(file, "_nFilesize");
                var label = size is > 0 and < 1000000000000000 ? $"{name}  ·  {StringConverters.FormatSize(size)}" : name;
                if (size is > 0 and < 4096 && sources.Any(source => !source.OnSite))
                    label = "小文件，请先查看作者说明  ·  " + label;
                var info = PackSource.PlainText(Text(file, "_sDescription"), 180);
                if (!String.IsNullOrEmpty(info))
                    label += "  ·  " + info;
                sources.Add(new PackSource(label, $"https://gamebanana.com/dl/{fileId}", true, name, size > 0 ? size : null));
            }

            return new SongPackRelease
            {
                Id = id,
                Title = WebUtility.HtmlDecode(title),
                Author = Text(Field(row, "_aSubmitter"), "_sName") ?? "未知作者",
                Studio = Text(Field(row, "_aStudio"), "_sName"),
                Credits = CreatorCredits(Field(row, "_aCredits")).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray(),
                Category = Text(category, "_sName") ?? "Custom Songs",
                Published = published,
                Updated = Math.Max(published, Math.Max(Time(row, "_tsDateUpdated"), Time(update, "_tsDateAdded"))),
                Version = version?.Trim(),
                Previous = previous.ValueKind == JsonValueKind.Object
                    ? new PackRevision(null, Text(previous, "_sVersion"), Time(previous, "_tsDateAdded")) : null,
                Description = PackSource.PlainText(String.IsNullOrWhiteSpace(description) ? body : description),
                TrackNotes = PublishedSong.TrackListText(body, description),
                TrackSheet = TrackSheetClient.Find(body),
                Cover = ImageUrl(Field(row, "_aPreviewMedia")),
                UpdateTitle = PackSource.PlainText(Text(update, "_sTitle"), 260),
                Changes = PackSource.PlainText(changeText),
                Sources = sources.DistinctBy(source => source.Url).OrderByDescending(source => source.IsDrive)
                    .ThenBy(source => source.OnSite).ToArray()
            };
        }

        // A submitter can upload on behalf of a team. Ignore acknowledgements,
        // links, arbitrary prose, contributors' numeric IDs and auxiliary roles.
        private static IEnumerable<string> CreatorCredits(JsonElement credits)
        {
            if (credits.ValueKind != JsonValueKind.Object)
                yield break;
            foreach (var group in credits.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array || group.Name.ToLowerInvariant() is not
                    ("key authors" or "creators" or "mod creators" or "mod authors" or "authors" or "creator" or "author"))
                    continue;
                foreach (var row in group.Value.EnumerateArray())
                    if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > 0 &&
                        row[0].ValueKind == JsonValueKind.String && row[0].GetString()?.Trim() is { Length: >= 2 and <= 120 } name)
                        yield return name;
            }
        }

        private static JsonElement Field(JsonElement row, string key) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

        private static Uri ImageUrl(JsonElement media)
        {
            // GameBanana returns preview media as an object containing an
            // `_aImages` gallery. Older responses and a few mirrors returned
            // the gallery array directly, so keep accepting both shapes.
            var items = media.ValueKind == JsonValueKind.Object && media.TryGetProperty("_aImages", out var gallery) &&
                gallery.ValueKind == JsonValueKind.Array
                ? gallery.EnumerateArray()
                : media.ValueKind == JsonValueKind.Array
                    ? media.EnumerateArray()
                    : Enumerable.Empty<JsonElement>();
            foreach (var item in items)
            {
                var type = Text(item, "_sType");
                if (!String.IsNullOrWhiteSpace(type) &&
                    !String.Equals(type, "image", StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(type, "screenshot", StringComparison.OrdinalIgnoreCase))
                    continue;
                // `_sFile` is the original preview. `_sFile220`, `_sFile530`
                // and `_sFile100` are gallery thumbnails and should not be
                // used for the large cover shown in the pack details.
                var file = Text(item, "_sFile");
                if (PackSource.TryParse(file, out var absolute))
                    return absolute;
                if (PackSource.TryParse(Text(item, "_sBaseUrl"), out var root) && file is { Length: > 0 } &&
                    Uri.TryCreate(root.AbsoluteUri.TrimEnd('/') + "/" + file.TrimStart('/'), UriKind.Absolute, out var image) &&
                    PackSource.IsWebUrl(image))
                    return image;
                // A few legacy API responses only expose a fully-qualified
                // `_sUrl`; use it as a final fallback after the original file.
                if (PackSource.TryParse(Text(item, "_sUrl"), out var direct))
                    return direct;
            }
            return null;
        }
        private static IEnumerable<JsonElement> Rows(JsonElement row, string key)
        {
            var field = Field(row, key);
            return field.ValueKind == JsonValueKind.Array ? field.EnumerateArray() : Enumerable.Empty<JsonElement>();
        }
        private static string Text(JsonElement row, string key)
        {
            var field = Field(row, key);
            return field.ValueKind is JsonValueKind.String or JsonValueKind.Number ? field.ToString() : null;
        }
        private static bool Flag(JsonElement row, string key) => Field(row, key).ValueKind == JsonValueKind.True;
        private static long Number(JsonElement row, string key) =>
            Int64.TryParse(Text(row, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
        private static long Time(JsonElement row, string key) => Number(row, key) is > 0 and <= 253402300799L
            ? Number(row, key) : 0;
        private static int Id(JsonElement row) => Int32.TryParse(Text(row, "_idRow"), out var id) ? id : 0;
    }
}
