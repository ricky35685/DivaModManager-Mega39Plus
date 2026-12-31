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
    internal sealed record CloudRecording(long Id, string Title, string[] Artists, string[] Aliases)
    {
        internal string Label => Artists.Length == 0 ? Title : $"{Title}  ·  {String.Join("、", Artists)}";
    }

    // Metadata only. The music client owns the account, permissions and playback.
    internal sealed class CloudSongCatalog
    {
        private const string Miku = "初音ミク";
        private static readonly HttpClient Shared = new(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
        })
        {
            MaxResponseContentBufferSize = 768 * 1024,
            Timeout = TimeSpan.FromSeconds(8)
        };
        private readonly HttpClient http;

        internal CloudSongCatalog(HttpClient http = null) => this.http = http ?? Shared;

        internal async Task<IReadOnlyList<CloudRecording>> MatchAsync(PublishedSong song, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(14));
            try
            {
                var pool = new Dictionary<long, CloudRecording>();
                var alternatives = song.Names.Select(PublishedSong.WithoutVocal).Where(n => n.Length > 0)
                    .DistinctBy(PublishedSong.Key).Take(2).ToArray();
                if (alternatives.Length == 0)
                    return Array.Empty<CloudRecording>();
                var queries = alternatives.Select(n => String.IsNullOrWhiteSpace(song.Artist) ? n : $"{n} {song.Artist}")
                    .Append(song.Artist.Length > 0 ? alternatives[0] : $"{alternatives[0]} {Miku}")
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var query in queries)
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
                var resolved = await VocalSongNames.ResolveAsync(http, song, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                if (resolved == null)
                    return Array.Empty<CloudRecording>();
                var credited = Rank(resolved, pool.Values);
                if (credited.Length != 0)
                    return credited;
                var expanded = $"{resolved.Name} {resolved.Artist}".Trim();
                if (queries.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                    return Array.Empty<CloudRecording>();
                var extra = await SearchAsync(expanded, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return Rank(resolved, extra);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidDataException("网易云音乐查询超时，请稍后重试。");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException("暂时无法查询网易云音乐，请检查网络后重试。");
            }
        }

        private async Task<CloudRecording[]> SearchAsync(string name, CancellationToken token)
        {
            var address = "https://music.163.com/api/search/get/web?type=1&limit=20&offset=0&s=" + Uri.EscapeDataString(name);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Referrer = new Uri("https://music.163.com/");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 429)
                throw new InvalidDataException("网易云音乐查询过于频繁，请稍后再试。");
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var code) ||
                code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var value) || value != 200 ||
                !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("网易云音乐暂未返回曲目信息，请稍后重试。");
            return Items(result, "songs").Take(20).Select(Read).Where(r => r != null).ToArray();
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
            var aliases = Items(song, "alias").Concat(Items(song, "transNames")).Take(10).Select(Text)
                .Where(n => n.Length > 0).Distinct().ToArray();
            return new CloudRecording(id, title, artists, aliases);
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
            static string Key(string name) => PublishedSong.Key(PublishedSong.WithoutVocal(name));
            var names = song.Names.Select(Key).Where(n => n.Length != 0).ToHashSet();
            var artist = PublishedSong.Key(song.Artist);
            var matches = new List<(CloudRecording Track, int Score)>();
            foreach (var item in candidates)
            {
                var title = Key(item.Title);
                var direct = names.Contains(title);
                var people = item.Artists.Select(PublishedSong.Key).ToArray();
                var vocal = people.Any(VoiceNames.Contains);
                if (!direct && song.UnorderedCredit && artist.Length > 0 && title == artist && people.Any(names.Contains))
                {
                    matches.Add((item, 26 + (vocal ? 8 : 0)));
                    continue;
                }
                // Alias fields sometimes contain the original title even on a
                // cover or backing track. Only accept such edits by direct name.
                if (!direct && (!item.Aliases.Any(n => names.Contains(Key(n))) ||
                    Regex.IsMatch(item.Title, @"(?i)\b(?:remix|cover|karaoke|instrumental|off[\s_-]*vocal|inst\.?)\b|伴奏|翻唱|カラオケ|歌ってみた")))
                    continue;
                var credited = artist.Length != 0 && people.Contains(artist);
                if (artist.Length != 0 && !credited || !direct && !credited && !vocal)
                    continue;
                matches.Add((item, (credited ? 20 : 0) + (direct ? 6 : 0) + (vocal ? 8 : 0)));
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
