using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager
{
    public enum DMAFeedSort { Latest, Downloads, Likes }
    public enum DMAFeedFilter { None, Song, Cover, Module, Ui, Plugin, Other }

    public static class DMAFeedGenerator
    {
        internal static DivaArchiveFeed Browser { get; } = new(SongPackClient.Shared);
        private static readonly ModFeedState<DivaModArchiveModList> Legacy = new((page, failure) =>
        {
            CurrentFeed = page ?? new DivaModArchiveModList { Posts = new(), TotalPages = 1 };
            exception = failure;
            error = failure != null;
        });

        public static bool error;
        public static Exception exception;
        public static DivaModArchiveModList CurrentFeed;

        public static void ClearCache() => Browser.Clear();

        public static Task GetFeed(int page, DMAFeedSort sort, DMAFeedFilter filter, string search, int limit) =>
            Legacy.RefreshAsync(() => GetFeedAsync(page, sort, filter, search, limit));

        public static Task<DivaModArchiveModList> GetFeedAsync(int page, DMAFeedSort sort, DMAFeedFilter filter,
            string search, int limit, CancellationToken cancellationToken = default) =>
            Browser.GetAsync(page, sort, filter, search, limit, cancellationToken);

        internal static string SearchQuery(DMAFeedFilter filter, string search)
        {
            if (!Enum.IsDefined(filter))
                throw new ArgumentOutOfRangeException(nameof(filter), "请选择有效的模组类型。");
            var type = filter == DMAFeedFilter.Ui ? "UI" : filter.ToString();
            var prefix = filter == DMAFeedFilter.None ? "" : $"filter=post_type={type}&";
            return prefix + "query=" + Uri.EscapeDataString(search?.Trim() ?? "");
        }
    }

    internal sealed class DivaArchiveFeed(HttpClient client)
    {
        private const string Posts = "https://divamodarchive.com/api/v1/posts";
        private readonly ModFeedCache<ModFeedPage<DivaModArchivePost>> pages = new();
        private readonly ModFeedCache<int> counts = new();

        internal void Clear()
        {
            pages.Clear();
            counts.Clear();
        }

        internal async Task<DivaModArchiveModList> GetAsync(int page, DMAFeedSort sort, DMAFeedFilter filter,
            string search, int limit, CancellationToken token)
        {
            ModFeedData.ValidatePage(page, limit);
            var order = sort switch
            {
                DMAFeedSort.Latest => "time:desc",
                DMAFeedSort.Downloads => "download_count:desc",
                DMAFeedSort.Likes => "like_count:desc",
                _ => throw new ArgumentOutOfRangeException(nameof(sort), "请选择有效的排序方式。")
            };
            string query = DMAFeedGenerator.SearchQuery(filter, search);
            long offset = (page - 1L) * limit;
            string url = $"{Posts}?sort={order}&{query}&offset={offset}&limit={limit}";

            // The count depends only on the search, not on page number or sort.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var total = CountAsync($"{Posts}/count?{query}", timeout.Token);
            ModFeedPage<DivaModArchivePost> data;
            try
            {
                data = await pages.ReadAsync(url, () => ModFeedData.ReadAsync(client, url, Parse, token), token)
                    .ConfigureAwait(false);
            }
            catch
            {
                timeout.Cancel();
                throw;
            }
            var count = await total.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new DivaModArchiveModList
            {
                Posts = new ObservableCollection<DivaModArchivePost>(data.Records),
                TimeFetched = data.Fetched,
                TotalPages = ModFeedData.PageCount(page, limit, data.Length, count)
            };
        }

        private async Task<int?> CountAsync(string url, CancellationToken token)
        {
            try
            {
                return await counts.ReadAsync(url, async () =>
                {
                    var text = await client.GetStringAsync(url, token).ConfigureAwait(false);
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0)
                        throw new InvalidDataException("Diva 云盘返回的条目总数无效。");
                    return count;
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException
                or OperationCanceledException)
            {
                // Show the page even when the separate count endpoint is down.
                // No failure is cached, so the next navigation can recover the exact count.
                return null;
            }
        }

        private static DivaModArchivePost Parse(JsonElement row)
        {
            if ((row.TryGetProperty("private", out var hidden) && hidden.ValueKind == JsonValueKind.True) ||
                (row.TryGetProperty("explicit", out var adult) && adult.ValueKind == JsonValueKind.True))
                return null;

            return ModFeedData.Parse<DivaModArchivePost>(row);
        }
    }
}
