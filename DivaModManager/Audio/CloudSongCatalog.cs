using DivaModManager.SongPacks;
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

namespace DivaModManager.Audio
{
    internal sealed record CloudRecording(long Id, string Title, string[] Artists, string[] Aliases, int Popularity = 0,
        string Provider = "网易云音乐", Uri PreviewUrl = null, Uri ArtworkUrl = null, Uri PageUrl = null)
    {
        internal string Label => Artists.Length == 0 ? Title : $"{Title}  ·  {String.Join("、", Artists)}";
    }

    // Metadata only. The music client owns the account, permissions and playback.
    internal sealed class CloudSongCatalog
    {
        private const string Miku = "初音ミク";
        private const string Apple = "Apple Music 试听";
        private const string Deezer = "Deezer 试听";
        private static readonly HttpClient Shared = new(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
        })
        {
            MaxResponseContentBufferSize = 768 * 1024,
            Timeout = TimeSpan.FromSeconds(8)
        };
        private readonly HttpClient http;
        private static readonly SemaphoreSlim SearchGate = new(1, 1);
        private static readonly object SearchCacheLock = new();
        private static readonly Dictionary<string, (DateTimeOffset Time, CloudRecording[] Items)> SearchCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static DateTimeOffset NextSearch = DateTimeOffset.MinValue;
        private const int SearchCacheLimit = 320;
        private static readonly TimeSpan SearchCacheLife = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan SearchInterval = TimeSpan.FromMilliseconds(520);

        internal CloudSongCatalog(HttpClient http = null) => this.http = http ?? Shared;

        internal async Task<IReadOnlyList<CloudRecording>> MatchAsync(PublishedSong song, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(14));
            try
            {
                var pool = new Dictionary<long, CloudRecording>();
                var alternatives = song.Names.SelectMany(Variants).Select(PublishedSong.WithoutVocal).Where(n => n.Length > 0)
                    .DistinctBy(PublishedSong.Key).Take(4).ToArray();
                if (alternatives.Length == 0)
                    return Array.Empty<CloudRecording>();
                var queries = alternatives.Select(n => String.IsNullOrWhiteSpace(song.Artist) ? n : $"{n} {song.Artist}")
                    .Append(song.Artist.Length > 0 ? alternatives[0] : $"{alternatives[0]} {Miku}")
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var query in queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(5))
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    var songs = await SearchAsync(query, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    foreach (var recording in songs)
                        pool.TryAdd(recording.Id, recording);
                    var ranked = Rank(song, pool.Values);
                    if (ranked.Length != 0)
                        return ranked;
                }
                PublishedSong resolved = null;
                foreach (var candidate in alternatives.Take(2))
                {
                    var probe = PublishedSong.Key(candidate) == PublishedSong.Key(song.Name)
                        ? song : song with { Names = [candidate] };
                    resolved = await VocalSongNames.ResolveAsync(http, probe, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (resolved != null)
                        break;
                }
                if (resolved != null)
                {
                    var credited = Rank(resolved, pool.Values);
                    if (credited.Length != 0)
                        return credited;
                    var expanded = $"{resolved.Name} {resolved.Artist}".Trim();
                    if (!queries.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                    {
                        var extra = await SearchAsync(expanded, deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                        var ranked = Rank(resolved, extra);
                        if (ranked.Length != 0)
                            return ranked;
                    }
                }
                return await SearchOtherPlatformsAsync(resolved ?? song, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidDataException("在线曲目查询超时，请稍后重试。");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException("暂时无法查询在线曲目，请检查网络后重试。");
            }
        }

        private async Task<CloudRecording[]> SearchAsync(string name, CancellationToken token)
        {
            var key = "netease:" + PublishedSong.Key(name);
            if (key.Length == 0)
                return Array.Empty<CloudRecording>();
            if (ReferenceEquals(http, Shared))
            {
                lock (SearchCacheLock)
                    if (SearchCache.TryGetValue(key, out var cached) &&
                        DateTimeOffset.UtcNow - cached.Time < SearchCacheLife)
                        return cached.Items;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                await WaitForSearchSlot(token).ConfigureAwait(false);
                // cloudsearch/pc is the public catalogue endpoint. The older
                // search/get/web route starts returning code 405 after a few
                // harmless metadata requests from one desktop IP.
                var address = "https://music.163.com/api/cloudsearch/pc?type=1&limit=20&offset=0&s=" + Uri.EscapeDataString(name);
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Referrer = new Uri("https://music.163.com/");
                request.Headers.UserAgent.ParseAdd("DivaModManager/1.6");
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await http.SendAsync(request, token).ConfigureAwait(false);
                var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                if ((int)response.StatusCode == 429)
                {
                    if (attempt == 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(1350), token).ConfigureAwait(false);
                        continue;
                    }
                    throw new InvalidDataException("网易云音乐查询过于频繁，请稍后再试。");
                }
                using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
                var root = json.RootElement;
                var value = root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                    code.TryGetInt32(out var parsed) ? parsed : 0;
                if (value is 405 or 429)
                {
                    if (attempt == 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(1350), token).ConfigureAwait(false);
                        continue;
                    }
                    throw new InvalidDataException("网易云音乐查询过于频繁，请稍后再试。");
                }
                response.EnsureSuccessStatusCode();
                if (value != 200 || !root.TryGetProperty("result", out var result) ||
                    result.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("在线曲目暂未返回信息，请稍后重试。");
                var items = Items(result, "songs").Take(20).Select(Read).Where(r => r != null).ToArray();
                if (ReferenceEquals(http, Shared))
                {
                    lock (SearchCacheLock)
                    {
                        if (SearchCache.Count >= SearchCacheLimit)
                            SearchCache.Remove(SearchCache.Keys.First());
                        SearchCache[key] = (DateTimeOffset.UtcNow, items);
                    }
                }
                return items;
            }
            return Array.Empty<CloudRecording>();
        }

        private async Task<CloudRecording[]> SearchOtherPlatformsAsync(PublishedSong song, CancellationToken token)
        {
            var terms = song.Names.SelectMany(Variants).Select(PublishedSong.WithoutVocal)
                .Where(n => n.Length > 0).DistinctBy(PublishedSong.Key).Take(3).ToArray();
            foreach (var provider in new[] { "apple", "deezer" })
                foreach (var term in terms.Take(2))
                {
                    var query = String.IsNullOrWhiteSpace(song.Artist) ? term : $"{term} {song.Artist}";
                    var candidates = await SearchPlatformAsync(provider, query, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var ranked = Rank(song, candidates);
                    if (ranked.Length != 0)
                        return ranked;
                }
            return Array.Empty<CloudRecording>();
        }

        private async Task<CloudRecording[]> SearchPlatformAsync(string provider, string name, CancellationToken token)
        {
            var clean = PublishedSong.Key(name);
            if (clean.Length == 0)
                return Array.Empty<CloudRecording>();
            var key = provider + ":" + clean;
            if (ReferenceEquals(http, Shared))
            {
                lock (SearchCacheLock)
                    if (SearchCache.TryGetValue(key, out var cached) &&
                        DateTimeOffset.UtcNow - cached.Time < SearchCacheLife)
                        return cached.Items;
            }

            try
            {
                await WaitForSearchSlot(token).ConfigureAwait(false);
                var address = provider == "apple"
                    ? "https://itunes.apple.com/search?media=music&entity=song&limit=25&term=" + Uri.EscapeDataString(name)
                    : "https://api.deezer.com/search?limit=25&q=" + Uri.EscapeDataString(name);
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.UserAgent.ParseAdd("DivaModManager/1.6");
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await http.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return Array.Empty<CloudRecording>();
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false),
                    new JsonDocumentOptions { MaxDepth = 32 });
                var root = json.RootElement;
                var items = provider == "apple"
                    ? Items(root, "results").Select(ReadApplePreview).Where(r => r != null).ToArray()
                    : Items(root, "data").Select(ReadDeezerPreview).Where(r => r != null).ToArray();
                if (ReferenceEquals(http, Shared))
                {
                    lock (SearchCacheLock)
                    {
                        if (SearchCache.Count >= SearchCacheLimit)
                            SearchCache.Remove(SearchCache.Keys.First());
                        SearchCache[key] = (DateTimeOffset.UtcNow, items);
                    }
                }
                return items;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                token.ThrowIfCancellationRequested();
                return Array.Empty<CloudRecording>();
            }
        }

        private static CloudRecording ReadApplePreview(JsonElement item)
        {
            if (!item.TryGetProperty("trackId", out var id) || !id.TryGetInt64(out var number) || number <= 0 ||
                !item.TryGetProperty("trackName", out var title) || Text(title).Length == 0 ||
                !item.TryGetProperty("previewUrl", out var preview) || !Uri.TryCreate(Text(preview), UriKind.Absolute, out var previewUrl) ||
                !OnlinePreviewPlayer.IsAllowedPreview(previewUrl))
                return null;
            var artists = StringField(item, "artistName") is { Length: > 0 } artist ? new[] { artist } : Array.Empty<string>();
            Uri.TryCreate(StringField(item, "artworkUrl100"), UriKind.Absolute, out var artwork);
            Uri.TryCreate(StringField(item, "trackViewUrl"), UriKind.Absolute, out var page);
            return new CloudRecording(number, Text(title), artists, Array.Empty<string>(), 0, Apple, previewUrl, artwork, page);
        }

        private static CloudRecording ReadDeezerPreview(JsonElement item)
        {
            if (!item.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number) || number <= 0 ||
                !item.TryGetProperty("title", out var title) || Text(title).Length == 0 ||
                !item.TryGetProperty("preview", out var preview) || !Uri.TryCreate(Text(preview), UriKind.Absolute, out var previewUrl) ||
                !OnlinePreviewPlayer.IsAllowedPreview(previewUrl))
                return null;
            var artist = item.TryGetProperty("artist", out var artistObject) ? Text(artistObject) : "";
            var artists = artist.Length > 0 ? new[] { artist } : Array.Empty<string>();
            var popularity = item.TryGetProperty("rank", out var rank) && rank.TryGetInt32(out var value) ? Math.Clamp(value, 0, 1000) : 0;
            Uri.TryCreate(StringField(item, "link"), UriKind.Absolute, out var page);
            Uri artwork = null;
            if (item.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
                Uri.TryCreate(StringField(album, "cover_medium"), UriKind.Absolute, out artwork);
            return new CloudRecording(number, Text(title), artists, Array.Empty<string>(), popularity, Deezer, previewUrl, artwork, page);
        }

        private static string StringField(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? Text(value) : "";

        private async Task WaitForSearchSlot(CancellationToken token)
        {
            if (!ReferenceEquals(http, Shared))
                return;
            await SearchGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var wait = NextSearch - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, token).ConfigureAwait(false);
                NextSearch = DateTimeOffset.UtcNow + SearchInterval;
            }
            finally { SearchGate.Release(); }
        }

        private static IEnumerable<string> Variants(string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                yield break;
            yield return value.Trim();
            var simplified = Regex.Replace(value, @"\s*[\[(（【][^()\[\]（）【】]{1,100}[\])）】]\s*$", "").Trim();
            if (simplified.Length > 1 && !String.Equals(simplified, value.Trim(), StringComparison.Ordinal))
                yield return simplified;
            var suffix = Regex.Replace(simplified,
                @"\s+(?:remix|mix|edit|version|ver\.?|cover|instrumental|off[\s_-]*vocal|short|long|sekai)\b.*$",
                "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
            if (suffix.Length > 1 && !String.Equals(suffix, simplified, StringComparison.Ordinal))
                yield return suffix;
            var numbered = Regex.Replace(suffix, @"\s+\d{1,2}$", "").Trim();
            if (numbered.Length > 1 && !String.Equals(numbered, suffix, StringComparison.Ordinal))
                yield return numbered;
        }

        private static IEnumerable<string> TitleKeys(string value) =>
            Variants(value).Select(PublishedSong.WithoutVocal).Select(PublishedSong.Key)
                .Where(k => k.Length > 0).Distinct();

        private static IEnumerable<string> CandidateTitleKeys(string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                yield break;
            yield return PublishedSong.Key(PublishedSong.WithoutVocal(value));
            if (Regex.IsMatch(value, @"(?i)\b(?:remix|mix|edit|cover|karaoke|instrumental|off[\s_-]*vocal|inst\.?|version|ver\.?)\b|伴奏|翻唱|カラオケ|歌ってみた"))
                yield break;
            var bracket = Regex.Replace(value, @"\s*[\[(（【][^()\[\]（）【】]{1,100}[\])）】]\s*$", "").Trim();
            if (bracket.Length > 1)
                yield return PublishedSong.Key(PublishedSong.WithoutVocal(bracket));
        }

        private static string[] ArtistKeys(string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                return Array.Empty<string>();
            return Regex.Split(value, @"\s*(?:,|，|、|/|＆|&|\+|×|\band\b|\bwith\b)\s*",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                .Append(value).Select(PublishedSong.Key).Where(k => k.Length > 1).Distinct().ToArray();
        }

        private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var values) &&
            values.ValueKind == JsonValueKind.Array ? values.EnumerateArray() : Enumerable.Empty<JsonElement>();

        private static string Text(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("name", out var field))
                element = field;
            return element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 and <= 256 } name &&
                !name.Any(Char.IsControl) ? name.Trim() : "";
        }

        private static CloudRecording Read(JsonElement song)
        {
            var title = Text(song);
            if (song.ValueKind != JsonValueKind.Object || title.Length == 0 ||
                !song.TryGetProperty("id", out var number) || number.ValueKind != JsonValueKind.Number ||
                !number.TryGetInt64(out var id) || id is <= 0 or > 9007199254740991 ||
                song.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number &&
                status.TryGetInt32(out var state) && state < 0)
                return null;
            var artists = Items(song, "artists").Concat(Items(song, "ar")).Take(12).Select(Text)
                .Where(n => n.Length > 0).Distinct().ToArray();
            var aliases = Items(song, "alias").Concat(Items(song, "alia")).Concat(Items(song, "transNames"))
                .Concat(Items(song, "tns")).Take(10).Select(Text)
                .Where(n => n.Length > 0).Distinct().ToArray();
            var popularity = song.TryGetProperty("pop", out var pop) && pop.ValueKind == JsonValueKind.Number &&
                pop.TryGetDouble(out var value) ? Math.Clamp((int)Math.Round(value), 0, 1000) : 0;
            return new CloudRecording(id, title, artists, aliases, popularity);
        }

        private static readonly HashSet<string> VoiceNames = new(new[] {
            Miku, "初音未来", "初音未來", "Hatsune Miku", "鏡音リン", "鏡音レン", "镜音铃", "镜音连",
            "巡音ルカ", "巡音流歌", "KAITO", "MEIKO", "GUMI", "IA", "重音テト", "重音Teto", "可不", "flower",
            "星界", "音街ウナ", "洛天依", "結月ゆかり", "神威がくぽ", "ナクモ", "V flower"
        }.Select(PublishedSong.Key));

        // Never play the first fuzzy hit. Prefer the actual song title over an
        // alias, and refuse ambiguous names without independent evidence.
        internal static CloudRecording[] Rank(PublishedSong song, IEnumerable<CloudRecording> candidates)
        {
            var names = song.Names.SelectMany(TitleKeys).ToHashSet();
            var rawNames = song.Names.SelectMany(Variants).ToArray();
            var artists = ArtistKeys(song.Artist);
            var matches = new List<(CloudRecording Track, int Score)>();
            foreach (var item in candidates)
            {
                var titleKeys = CandidateTitleKeys(item.Title).Where(k => k.Length > 0).Distinct().ToArray();
                var direct = titleKeys.Any(names.Contains);
                if (!direct)
                    direct = names.Any(name => name.Length >= 5 && titleKeys.Any(title => title.Length >= 5 &&
                        (title.Contains(name, StringComparison.Ordinal) || name.Contains(title, StringComparison.Ordinal)) &&
                        Math.Abs(title.Length - name.Length) <= 16 &&
                        (Math.Min(title.Length, name.Length) * 100 >= Math.Max(title.Length, name.Length) * 72 ||
                         rawNames.Any(raw => item.Title.Contains(raw, StringComparison.OrdinalIgnoreCase)))));
                var people = item.Artists.Select(PublishedSong.Key).ToArray();
                var vocal = people.Any(VoiceNames.Contains);
                if (!direct && song.UnorderedCredit && artists.Length > 0 &&
                    titleKeys.Any(title => artists.Contains(title)) && people.Any(names.Contains))
                {
                    matches.Add((item, 26 + (vocal ? 8 : 0)));
                    continue;
                }
                var alias = item.Aliases.SelectMany(TitleKeys).Any(names.Contains);
                var aliasCredible = alias && (vocal || item.Popularity >= 20);
                // Alias fields sometimes contain the original title even on a
                // cover or backing track. Only accept such edits by direct name.
                if (!direct && (!aliasCredible ||
                    Regex.IsMatch(item.Title, @"(?i)\b(?:remix|cover|karaoke|instrumental|off[\s_-]*vocal|inst\.?)\b|伴奏|翻唱|カラオケ|歌ってみた")))
                    continue;
                var credited = artists.Length != 0 && people.Any(artists.Contains);
                if (artists.Length != 0 && !credited || !direct && !credited && !vocal && !aliasCredible)
                    continue;
                matches.Add((item, (credited ? 20 : 0) + (direct ? 6 + Math.Min(item.Popularity / 5, 6) :
                    4 + Math.Min(item.Popularity / 5, 6)) +
                    (vocal ? 8 : 0)));
            }

            var ordered = matches.OrderByDescending(p => p.Score).ToArray();
            if (ordered.Length == 0)
                return Array.Empty<CloudRecording>();
            if (ordered[0].Score <= 6 && (names.All(n => n.Length <= 2) ||
                ordered.Select(p => p.Track.Artists.FirstOrDefault()).Distinct().Skip(1).Any()))
                return Array.Empty<CloudRecording>();
            return ordered.Where(p => p.Score == ordered[0].Score).Select(p => p.Track).DistinctBy(r => r.Id).ToArray();
        }
    }
}
