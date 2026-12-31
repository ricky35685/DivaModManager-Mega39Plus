using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.Audio
{
    // VocaDB is a title/credit reference only. Never request a PV, recording,
    // artwork, or link from a search result. An ambiguous title is not an alias.
    internal static class VocalSongNames
    {
        private static string Field(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 and <= 160 } name &&
            !name.Any(Char.IsControl) ? name.Trim() : "";

        private static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();

        internal static async Task<PublishedSong> ResolveAsync(HttpClient http, PublishedSong song, CancellationToken token)
        {
            var title = PublishedSong.WithoutVocal(song.Name);
            if (PublishedSong.Key(title).Length < 2)
                return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                const string url = "https://vocadb.net/api/songs?fields=Names,Artists&nameMatchMode=Exact" +
                    "&maxResults=10&songTypes=Original&lang=Default&getTotalCount=true&query=";
                using var request = new HttpRequestMessage(HttpMethod.Get, url + Uri.EscapeDataString(title));
                request.Headers.UserAgent.ParseAdd("DivaModManager/1.6 (+https://github.com/ricky35685/DivaModManager-Mega39Plus)");
                using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    root.TryGetProperty("totalCount", out var total) && total.ValueKind == JsonValueKind.Number &&
                    total.TryGetInt32(out var count) && count > 10)
                    return null;
                return Resolve(song, Items(root, "items"));
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or
                OperationCanceledException or IOException or JsonException)
            {
                return null;
            }
        }

        private static PublishedSong Resolve(PublishedSong song, IEnumerable<JsonElement> items)
        {
            var original = PublishedSong.Key(PublishedSong.WithoutVocal(song.Name));
            var credit = PublishedSong.Key(song.Artist);
            PublishedSong match = null;
            foreach (var item in items)
            {
                if (Field(item, "songType") != "Original")
                    continue;
                var names = Items(item, "names").Select(n => Field(n, "value"))
                    .Prepend(Field(item, "defaultName")).Prepend(Field(item, "name"))
                    .Where(n => !String.IsNullOrWhiteSpace(n)).DistinctBy(PublishedSong.Key).ToArray();
                if (!names.Any(n => PublishedSong.Key(n) == original))
                    continue;
                var producers = Items(item, "artists").Where(a => Field(a, "categories").Split(", ").Contains("Producer"))
                    .Select(a => Field(a, "name")).Where(n => n.Length > 0).DistinctBy(PublishedSong.Key).ToArray();
                if (credit.Length != 0 && !producers.Any(a => PublishedSong.Key(a) == credit))
                    continue;
                if (match != null)
                    return null;
                var producer = credit.Length > 0 ? song.Artist : producers.Length == 1 ? producers[0] : "";
                match = song with
                {
                    Names = names.Concat(song.Names).DistinctBy(PublishedSong.Key).ToArray(),
                    Artist = producer, UnorderedCredit = false
                };
            }
            return match;
        }
    }
}
