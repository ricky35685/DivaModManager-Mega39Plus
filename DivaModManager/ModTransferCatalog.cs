using DivaModManager.SongPacks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    internal sealed record ModTransferPage(string Type, int Id)
    {
        internal bool IsDiva => Type == "DMA";
        internal string Label => $"{(IsDiva ? "Diva 云盘" : "GameBanana")} #{Id}";
        internal int PackKey => IsDiva ? -Id : Type == "Mod" ? Id : 0;

        internal static ModTransferPage From(Metadata metadata)
        {
            if (ModTransferMetadata.TryParsePage(metadata?.homepage?.OriginalString, out var kind, out var id))
                return kind == "DMA" && metadata.id is > 0 && metadata.id != id ? null : new(kind, id);
            return metadata?.homepage == null && metadata?.id is > 0 ? new("DMA", metadata.id.Value) : null;
        }

        internal static int BananaFileId(Uri url)
        {
            if (!PackSource.IsWebUrl(url) || !url.IsDefaultPort || url.IdnHost is not ("gamebanana.com" or "www.gamebanana.com"))
                return 0;
            var parts = url.AbsolutePath.Trim('/').Split('/');
            return parts.Length == 2 && parts[0].Equals("dl", StringComparison.OrdinalIgnoreCase) &&
                Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
        }

        // Browser links can select a file ID, never an arbitrary download URL.
        // Re-read the page and use only the file returned by the provider.
        internal static (ModTransferPage Page, int FileId) ParseProtocol(string line)
        {
            const string scheme = "divamodmanager:";
            if (line?.Length is > 0 and <= 4096 && line.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) &&
                !line.Any(Char.IsControl))
            {
                var parts = line[scheme.Length..].TrimStart('/').TrimEnd('/').Split(',');
                if (parts.Length == 1 && parts[0].StartsWith("dma/", StringComparison.OrdinalIgnoreCase) &&
                    Int32.TryParse(parts[0][4..], NumberStyles.None, CultureInfo.InvariantCulture, out var dma) && dma > 0)
                    return (new ModTransferPage("DMA", dma), 0);
                if (parts.Length == 3 && parts[1].All(Char.IsAsciiLetter) && parts[2].All(Char.IsAsciiDigit) &&
                    ModTransferMetadata.TryParsePage($"https://gamebanana.com/{parts[1]}s/{parts[2]}", out var kind, out var id) &&
                    PackSource.TryParse(parts[0], out var link) && BananaFileId(link) is var file && file > 0)
                    return (new ModTransferPage(kind, id), file);
            }
            throw new InvalidDataException("一键安装链接无效，请从 GameBanana 或 Diva 云盘的发布页重新选择文件。");
        }
    }

    internal sealed record ModTransferResult(ModTransferPage Page, GameBananaAPIV4 Banana = null,
        DivaModArchivePost Diva = null, string Error = null)
    {
        internal bool IsSongPack => Diva?.IsSongPack == true || Page.Type == "Mod" &&
            (Banana?.RootCategory?.ID == SongPackRelease.CategoryId || Banana?.Category?.ID == SongPackRelease.CategoryId);
    }

    internal sealed class ModTransferCatalog
    {
        private const string Fields = "_idRow,_sName,_aGame,_aSubmitter,_aCategory,_aRootCategory,_aSuperCategory," +
            "_sProfileUrl,_sDescription,_bHasUpdates,_aLatestUpdates,_aFiles,_aPreviewMedia,_aAlternateFileSources,_tsDateUpdated";
        private readonly HttpClient client;
        internal Func<HttpMessageHandler> DownloadHandler { get; }
        internal ModTransferCatalog(HttpClient client = null, Func<HttpMessageHandler> downloadHandler = null)
        {
            this.client = client ?? SongPackClient.Shared;
            DownloadHandler = downloadHandler;
        }

        internal async Task<IReadOnlyDictionary<ModTransferPage, ModTransferResult>> LookupAsync(
            IEnumerable<ModTransferPage> pages, CancellationToken token)
        {
            var results = new ConcurrentDictionary<ModTransferPage, ModTransferResult>();
            var batches = pages.Distinct().GroupBy(page => page.Type)
                .SelectMany(group => group.Chunk(group.Key == "DMA" ? 1 : 50));
            await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                async (batch, ct) => await QueryAsync(batch, results, ct).ConfigureAwait(false)).ConfigureAwait(false);
            return results;
        }

        private async Task QueryAsync(ModTransferPage[] batch, ConcurrentDictionary<ModTransferPage, ModTransferResult> results,
            CancellationToken token)
        {
            var first = batch[0];
            var address = first.IsDiva ? $"https://divamodarchive.com/api/v1/posts/{first.Id}" :
                $"https://gamebanana.com/apiv6/{first.Type}/Multi?_csvProperties={Fields}&_csvRowIds={String.Join(",", batch.Select(p => p.Id))}";
            try
            {
                using var response = await client.GetAsync(address, token).ConfigureAwait(false);
                // Some GB builds reject a whole Multi request when one page was removed.
                if (batch.Length > 1 && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest &&
                    (await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)).Contains("NO_SUCH_RECORD", StringComparison.Ordinal))
                {
                    int half = batch.Length / 2;
                    await QueryAsync(batch[..half], results, token).ConfigureAwait(false);
                    await QueryAsync(batch[half..], results, token).ConfigureAwait(false);
                    return;
                }
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                var rows = json.RootElement;
                if (first.IsDiva)
                {
                    if (rows.ValueKind == JsonValueKind.Object)
                        AddDiva(first, rows, results);
                    else if (rows.ValueKind == JsonValueKind.Array)
                        foreach (var row in rows.EnumerateArray())
                            AddDiva(first, row, results);
                }
                else if (rows.ValueKind == JsonValueKind.Array)
                {
                    var wanted = batch.ToHashSet();
                    foreach (var row in rows.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        try { AddBanana(row, wanted, results); }
                        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
                        {
                            // A malformed row must not hide other valid updates in the same response.
                        }
                    }
                }
                foreach (var page in batch)
                    results.TryAdd(page, new(page, Error: "未找到匹配的公开发布页，请核对来源、游戏版本和访问权限。"));
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException))
            {
                var message = ex switch
                {
                    HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone } =>
                        "发布页不存在或已移除，请核对关联地址。",
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "请求过于频繁，请稍后重试。",
                    HttpRequestException => "无法连接发布站点，请检查网络或稍后重试。",
                    OperationCanceledException => "读取发布页超时，请稍后重试。",
                    _ => "发布页返回的数据不完整，请稍后重试。"
                };
                foreach (var page in batch)
                    results.TryAdd(page, new(page, Error: message));
            }
        }

        private static void AddDiva(ModTransferPage page, JsonElement row,
            ConcurrentDictionary<ModTransferPage, ModTransferResult> results)
        {
            if (row.ValueKind != JsonValueKind.Object || row.TryGetProperty("private", out var hidden) && hidden.ValueKind == JsonValueKind.True)
                return;
            var item = ModFeedData.Parse<DivaModArchivePost>(row);
            if (page.Id == item.ID && !String.IsNullOrWhiteSpace(item.Name))
                results.TryAdd(page, new(page, Diva: item));
        }

        private static void AddBanana(JsonElement row, HashSet<ModTransferPage> wanted,
            ConcurrentDictionary<ModTransferPage, ModTransferResult> results)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("_aGame", out var game) ||
                game.ValueKind != JsonValueKind.Object || !game.TryGetProperty("_idRow", out var gameId) ||
                gameId.ToString() != SongPackRelease.GameId.ToString(CultureInfo.InvariantCulture) ||
                !row.TryGetProperty("_idRow", out var rowId))
                return;
            var item = ModFeedData.Parse<GameBananaAPIV4>(row);
            if (String.IsNullOrWhiteSpace(item.Title) ||
                !ModTransferMetadata.TryParsePage(item.Link?.OriginalString, out var kind, out var id) || rowId.ToString() != id.ToString(CultureInfo.InvariantCulture))
                return;
            var key = new ModTransferPage(kind, id);
            if (!wanted.Contains(key))
                return;
            if (item.RootCategory == null && row.TryGetProperty("_aRootCategory", out var category) &&
                category.ValueKind == JsonValueKind.Object)
                item.RootCategory = ModFeedData.Parse<GameBananaCategory>(category);
            if (item.Files != null && row.TryGetProperty("_aFiles", out var files) && files.ValueKind == JsonValueKind.Array)
                for (var i = item.Files.Count - 1; i >= 0; i--)
                    if (item.Files[i] == null || files[i].TryGetProperty("_bIsArchived", out var archived) && archived.ValueKind == JsonValueKind.True)
                        item.Files.RemoveAt(i);
            results.TryAdd(key, new(key, Banana: item));
        }
    }
}
