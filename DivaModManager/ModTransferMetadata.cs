using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DivaModManager
{
    // Keep provider identifiers and category names in their wire format. The UI
    // translates them only for display. mod.json is also used by the song tracker.
    internal static class ModTransferMetadata
    {
        private static readonly Dictionary<string, string> BananaTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mods"] = "Mod", ["sounds"] = "Sound", ["tools"] = "Tool", ["wips"] = "Wip",
            ["scripts"] = "Script", ["guis"] = "Gui", ["maps"] = "Map", ["skins"] = "Skin",
            ["textures"] = "Texture", ["gamefiles"] = "Gamefile", ["sprays"] = "Spray",
            ["threads"] = "Thread", ["requests"] = "Request", ["models"] = "Model",
            ["prefabs"] = "Prefab", ["effects"] = "Effect", ["sprites"] = "Sprite",
            ["tutorials"] = "Tutorial", ["stamps"] = "Stamp"
        };

        internal static bool TryParsePage(string text, out string type, out int id)
        {
            type = null;
            id = 0;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 4096)
                return false;
            text = text.Trim();
            if (PackPage.TryParse(text, out var key))
            {
                type = key < 0 ? "DMA" : "Mod";
                id = Math.Abs(key);
                return true;
            }
            if (text.StartsWith("gamebanana.com/", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("www.gamebanana.com/", StringComparison.OrdinalIgnoreCase))
                text = "https://" + text;
            if (!PackSource.TryParse(text, out var address) || !address.IsDefaultPort ||
                address.IdnHost is not ("gamebanana.com" or "www.gamebanana.com"))
                return false;
            var parts = address.AbsolutePath.Trim('/').Split('/');
            if (parts.Length != 2 || !BananaTypes.TryGetValue(parts[0], out var kind) ||
                !Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                return false;
            type = kind;
            id = number;
            return true;
        }

        internal static Uri Page(string type, int id) => type == "DMA"
            ? new Uri($"https://divamodarchive.com/post/{id}")
            : new Uri($"https://gamebanana.com/{type.ToLowerInvariant()}s/{id}");

        private static Uri Web(Uri value) => PackSource.IsWebUrl(value) ? value : null;

        private static DateTime? BananaDate(long? seconds) =>
            seconds is > 0 ? ModDisplay.UnixDate(seconds) : null;

        internal static GameBananaItemUpdate Latest(GameBananaAPIV4 item) =>
            item.Updates?.Where(u => u != null && BananaDate(u.DateAddedLong).HasValue)
                .MaxBy(u => u.DateAddedLong);

        internal static Metadata From(GameBananaAPIV4 item)
        {
            var seconds = Math.Max(item.DateUpdatedLong ?? 0, Latest(item)?.DateAddedLong ?? 0);
            return Banana(item.Link, item.Owner, item.Description, item.Category, item.RootCategory, item.Media, seconds);
        }

        internal static Metadata From(GameBananaRecord item) =>
            Banana(item.Link, item.Owner, item.Description, item.Category, item.RootCategory, item.Media,
                Math.Max(item.DateUpdatedLong, item.DateAddedLong));

        private static Metadata Banana(Uri link, GameBananaMember owner, string description, GameBananaCategory category,
            GameBananaCategory root, IEnumerable<GameBananaImage> media, long seconds)
        {
            var title = root?.ID == SongPackRelease.CategoryId || category?.ID == SongPackRelease.CategoryId
                ? "Custom Song" : StringConverters.FormatSingular(root?.Name, category?.Name);
            return new Metadata
            {
                homepage = TryParsePage(link?.ToString(), out var kind, out var id) && kind != "DMA" ? Page(kind, id) : null,
                submitter = owner?.Name, avi = Web(owner?.Avatar), upic = Web(owner?.Upic),
                description = description, preview = media?.Select(m => m?.ImageUri).FirstOrDefault(PackSource.IsWebUrl),
                cat = title, caticon = Web(category?.Icon ?? root?.Icon),
                lastupdate = BananaDate(seconds)
            };
        }

        internal static Metadata From(DivaModArchivePost post)
        {
            var author = post.Authors?.FirstOrDefault(a => a != null);
            return new Metadata
            {
                id = post.ID > 0 ? post.ID : null,
                homepage = post.ID > 0 ? post.Link : null,
                submitter = author?.Name, avi = Web(author?.Avatar), description = post.Text, cat = post.PostType,
                preview = post.Images?.FirstOrDefault(PackSource.IsWebUrl),
                lastupdate = post.Time == default ? null : post.Time
            };
        }

        private static ReadOnlySpan<byte> JsonBytes(byte[] bytes) =>
            bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes;

        internal static Metadata Read(byte[] source) => JsonSerializer.Deserialize<Metadata>(JsonBytes(source))
            ?? throw new JsonException("模组资料为空。");

        // Keep unrelated fields from the local sidecar, including fields added by other tools.
        internal static byte[] Merge(byte[] previous, Metadata metadata)
        {
            var document = previous == null ? new JsonObject() : JsonNode.Parse(JsonBytes(previous)) as JsonObject;
            if (document == null)
                throw new JsonException("模组资料不是有效的对象。");
            foreach (var field in JsonSerializer.SerializeToNode(metadata).AsObject())
            {
                if (field.Value == null)
                    document.Remove(field.Key);
                else
                    document[field.Key] = field.Value.DeepClone();
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, new JsonSerializerOptions { WriteIndented = true });
            return previous.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
        }
    }
}
