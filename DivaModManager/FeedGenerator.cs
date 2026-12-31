using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager
{
    public enum GameFilter { MMP }
    public enum FeedFilter { Featured, Recent, Popular, None }
    public enum TypeFilter { Mods, WiPs, Sounds }

    public static class FeedGenerator
    {
        internal static GameBananaFeed Browser { get; } = new(SongPackClient.Shared);
        private static readonly ModFeedState<GameBananaModList> Legacy = new((page, failure) =>
        {
            CurrentFeed = page ?? new GameBananaModList { Records = new(), TotalPages = 1 };
            exception = failure;
            error = failure != null;
        });

        public static bool error;
        public static Exception exception;
        public static GameBananaModList CurrentFeed;

        public static double GetHeader(this HttpResponseMessage request, string key) =>
            request.Headers.TryGetValues(key, out var values) &&
            int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            && count >= 0 ? count : -1;

        public static void ClearCache() => Browser.Clear();

        public static Task GetFeed(int page, GameFilter game, TypeFilter type, FeedFilter filter,
            GameBananaCategory category, GameBananaCategory subcategory, int perPage, bool nsfw, string search) =>
            Legacy.RefreshAsync(() => GetFeedAsync(page, game, type, filter, category, subcategory, perPage, nsfw, search));

        public static Task<GameBananaModList> GetFeedAsync(int page, GameFilter game, TypeFilter type, FeedFilter filter,
            GameBananaCategory category, GameBananaCategory subcategory, int perPage, bool nsfw, string search,
            CancellationToken cancellationToken = default) =>
            Browser.GetAsync(page, game, type, filter, category, subcategory, perPage, nsfw, search, cancellationToken);

        public static Task<IReadOnlyList<GameBananaCategory>> GetCategoriesAsync(GameFilter game, TypeFilter type,
            CancellationToken cancellationToken = default) => Browser.GetCategoriesAsync(game, type, cancellationToken);
    }

    internal sealed class GameBananaFeed(HttpClient client)
    {
        private const string Properties = "_sName,_sProfileUrl,_aSubmitter,_tsDateUpdated,_tsDateAdded," +
            "_aPreviewMedia,_sText,_sDescription,_aCategory,_aRootCategory,_aGame,_nViewCount,_nLikeCount," +
            "_nDownloadCount,_aFiles,_bIsNsfw,_aAlternateFileSources";

        private readonly ModFeedCache<ModFeedPage<GameBananaRecord>> pages = new();
        private readonly ModFeedCache<IReadOnlyList<GameBananaCategory>> categories = new();

        internal void Clear()
        {
            pages.Clear();
            categories.Clear();
        }

        private static string Model(GameFilter game, TypeFilter type)
        {
            if (game != GameFilter.MMP)
                throw new ArgumentOutOfRangeException(nameof(game), "仅支持 MEGA39+。");
            return type switch
            {
                TypeFilter.Mods => "Mod",
                TypeFilter.WiPs => "Wip",
                TypeFilter.Sounds => "Sound",
                _ => throw new ArgumentOutOfRangeException(nameof(type), "请选择有效的条目类型。")
            };
        }

        internal Task<IReadOnlyList<GameBananaCategory>> GetCategoriesAsync(
            GameFilter game, TypeFilter type, CancellationToken token)
        {
            const int size = 50;
            var url = $"https://gamebanana.com/apiv4/{Model(game, type)}Category/ByGame?" +
                $"_aGameRowIds[]={SongPackRelease.GameId}&_sRecordSchema=Custom" +
                $"&_csvProperties=_idRow,_sName,_sIconUrl,_idParentCategoryRow&_nPerpage={size}";
            return categories.ReadAsync(url, async () =>
            {
                var seen = new HashSet<int>();
                var result = new List<GameBananaCategory>();
                for (int page = 1; ; page++)
                {
                    var data = await ModFeedData.ReadAsync(client, $"{url}&_nPage={page}",
                        ModFeedData.Parse<GameBananaCategory>, token).ConfigureAwait(false);
                    int before = result.Count;
                    foreach (var category in data.Records)
                    {
                        if (category.ID is > 0 && !string.IsNullOrWhiteSpace(category.Name) && seen.Add(category.ID.Value))
                        {
                            category.RootID ??= 0;
                            result.Add(category);
                        }
                    }
                    if (data.Length < size || page * size >= data.Total)
                        return result.AsReadOnly();
                    if (before == result.Count)
                        throw new InvalidDataException("GameBanana 返回了重复的分类页，请稍后重试。");
                }
            }, token);
        }

        internal async Task<GameBananaModList> GetAsync(int page, GameFilter game, TypeFilter type, FeedFilter filter,
            GameBananaCategory category, GameBananaCategory subcategory, int perPage, bool nsfw, string search,
            CancellationToken token)
        {
            ModFeedData.ValidatePage(page, perPage);
            int? selected = subcategory?.ID is > 0 ? subcategory.ID : category?.ID is > 0 ? category.ID : null;
            var query = !string.IsNullOrWhiteSpace(search)
                ? $"ByName?_sName=*{Uri.EscapeDataString(search.Trim())}*&_idGameRow={SongPackRelease.GameId}"
                : selected is int id ? $"ByCategory?_aCategoryRowIds[]={id}"
                : $"ByGame?_aGameRowIds[]={SongPackRelease.GameId}";
            if (selected.HasValue && !string.IsNullOrWhiteSpace(search))
                query += $"&_aCategoryRowIds[]={selected}";
            if (!nsfw)
                query += "&_aArgs[]=_sbIsNsfw%20=%20false";
            query += filter switch
            {
                FeedFilter.Featured => "&_aArgs[]=_sbWasFeatured%20=%20true&_sOrderBy=_tsDateAdded,DESC",
                FeedFilter.Popular => "&_sOrderBy=_nDownloadCount,DESC",
                FeedFilter.Recent => "&_sOrderBy=_tsDateUpdated,DESC",
                FeedFilter.None => "",
                _ => throw new ArgumentOutOfRangeException(nameof(filter), "请选择有效的排序方式。")
            };
            var url = $"https://gamebanana.com/apiv6/{Model(game, type)}/{query}" +
                $"&_csvProperties={Properties}&_nPerpage={perPage}&_nPage={page}";
            var data = await pages.ReadAsync(url, () => ModFeedData.ReadAsync(client, url,
                row => Parse(row, selected, nsfw), token), token).ConfigureAwait(false);
            return new GameBananaModList
            {
                Records = new ObservableCollection<GameBananaRecord>(data.Records),
                TimeFetched = data.Fetched,
                TotalPages = ModFeedData.PageCount(page, perPage, data.Length, data.Total)
            };
        }

        private static GameBananaRecord Parse(JsonElement row, int? category, bool nsfw)
        {
            // GameBanana can return hidden rows despite _sbIsNsfw=false.
            // ByName can also include other categories when a filter is supplied.
            if (row.TryGetProperty("_aGame", out var game) && game.ValueKind == JsonValueKind.Object &&
                game.TryGetProperty("_idRow", out var gameId) &&
                gameId.ToString() != SongPackRelease.GameId.ToString(CultureInfo.InvariantCulture))
                return null;

            var record = ModFeedData.Parse<GameBananaRecord>(row);
            if ((!nsfw && record.IsNsfw) || (category.HasValue && record.Category?.ID != category &&
                record.RootCategory?.ID != category && record.Category?.RootID != category))
                return null;

            if (record.AllFiles?.Count > 0 && row.TryGetProperty("_aFiles", out var files))
            {
                for (int i = record.AllFiles.Count - 1; i >= 0; i--)
                {
                    if (record.AllFiles[i] == null || (files[i].TryGetProperty("_bIsArchived", out var flag) &&
                        flag.ValueKind == JsonValueKind.True))
                        record.AllFiles.RemoveAt(i);
                }
            }
            return record;
        }
    }
}
