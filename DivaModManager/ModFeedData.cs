using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    // Only the latest load of a key may populate it. An earlier response cannot
    // undo a refresh, an eviction, or Clear(), even if the server ignores cancellation.
    internal sealed class ModFeedCache<T>(TimeProvider clock = null)
    {
        private const int Capacity = 15;
        private readonly TimeProvider time = clock ?? TimeProvider.System;
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

        private sealed class Entry
        {
            internal T Value;
            internal long? Loaded;
            internal long LastUsed;
        }

        public void Clear()
        {
            lock (entries)
                entries.Clear();
        }

        public async Task<T> ReadAsync(string key, Func<Task<T>> load, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Entry pending;
            lock (entries)
            {
                var now = time.GetTimestamp();
                if (entries.TryGetValue(key, out var cached))
                {
                    if (cached.Loaded is long loaded && time.GetElapsedTime(loaded, now) < TimeSpan.FromMinutes(15))
                    {
                        cached.LastUsed = now;
                        return cached.Value;
                    }
                }
                else if (entries.Count >= Capacity)
                    entries.Remove(entries.MinBy(pair => pair.Value.LastUsed).Key);
                entries[key] = pending = new Entry { LastUsed = now };
            }

            try
            {
                var value = await load().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (entries)
                {
                    pending.Value = value;
                    pending.Loaded = pending.LastUsed = time.GetTimestamp();
                }
                return value;
            }
            catch
            {
                lock (entries)
                    if (entries.TryGetValue(key, out var current) && current == pending)
                        entries.Remove(key);
                throw;
            }
        }
    }

    // Keeps the original GetFeed / CurrentFeed API usable without mixing unrelated
    // requests. The browser instead awaits its own GetFeedAsync result.
    internal sealed class ModFeedState<T>(Action<T, Exception> publish)
    {
        private readonly Lock gate = new();
        private long revision;

        internal async Task RefreshAsync(Func<Task<T>> load)
        {
            long request;
            lock (gate)
                request = ++revision;

            T page;
            Exception failure = null;
            try { page = await load().ConfigureAwait(false); }
            catch (Exception ex)
            {
                failure = ex;
                page = default;
            }

            lock (gate)
            {
                if (request == revision)
                    publish(page, failure);
            }
        }
    }

    internal sealed record ModFeedPage<T>(List<T> Records, int Length, int? Total)
    {
        public DateTime Fetched { get; } = DateTime.UtcNow;
    }

    internal static class ModFeedData
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Converters = { new StringOrNumberConverter() }
        };

        // The same file ID can be a JSON number or a string, depending on the
        // GameBanana endpoint. Never strip quotes from unrelated names or text.
        private sealed class StringOrNumberConverter : JsonConverter<string>
        {
            public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString(),
                    JsonTokenType.Number when reader.TryGetInt64(out var id) => id.ToString(CultureInfo.InvariantCulture),
                    _ => throw new JsonException("目录中的文字字段格式错误。")
                };

            public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
                writer.WriteStringValue(value);
        }

        internal static T Parse<T>(JsonElement row) => row.Deserialize<T>(Options);

        internal static async Task<ModFeedPage<T>> ReadAsync<T>(
            HttpClient client, string url, Func<JsonElement, T> parse, CancellationToken token) where T : class
        {
            using var response = await client.GetAsync(url, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("服务器返回的模组目录格式错误。");

                var records = new List<T>();
                foreach (var row in root.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (row.ValueKind == JsonValueKind.Object && parse(row) is T item)
                        records.Add(item);
                }
                var total = response.GetHeader("X-GbApi-Metadata_nRecordCount");
                return new ModFeedPage<T>(records, root.GetArrayLength(), total >= 0 ? (int)total : null);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("服务器返回的模组目录格式错误，请稍后重试。", ex);
            }
        }

        internal static void ValidatePage(int page, int size)
        {
            if (page < 1)
                throw new ArgumentOutOfRangeException(nameof(page), "页码必须大于零。");
            if (size < 1)
                throw new ArgumentOutOfRangeException(nameof(size), "每页条数必须大于零。");
        }

        // Some responses omit the count. Keep a next page for a full response
        // even when local filtering hides records on that page.
        internal static int PageCount(int page, int size, int length, int? total)
        {
            if (total is int count)
                return Math.Max(length > 0 ? page : 1, (int)Math.Ceiling((double)count / size));

            return length >= size && page < int.MaxValue ? page + 1 : page;
        }
    }
}
