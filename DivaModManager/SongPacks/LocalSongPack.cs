using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager.SongPacks
{
    internal sealed record LocalSongPack(
        string Folder, string Name, string Author, string Version, int PageId, long LegacyDate)
    {
        public string Label => $"{Folder}   ·   {Name}   ·   {Version ?? "未填版本"}";
        internal bool ManifestOnly { get; init; }

        internal static IReadOnlyList<LocalSongPack> Scan(string modsFolder, CancellationToken token = default)
        {
            var packs = new List<LocalSongPack>();
            foreach (var dir in new DirectoryInfo(modsFolder).EnumerateDirectories())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    var pack = Read(dir.FullName);
                    if (pack != null)
                        packs.Add(pack);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // One unreadable mod should not prevent checking other releases.
                }
            }
            return packs.OrderBy(pack => pack.Folder, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        internal static LocalSongPack Read(string path)
        {
            var configPath = Path.Combine(path, "config.toml");
            if (!IsRegularFile(configPath))
                return null;
            var metaPath = Path.Combine(path, "mod.json");
            var pageId = 0;
            long lastUpdate = 0;
            string category = null;
            if (IsRegularFile(metaPath))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllBytes(metaPath));
                    var root = json.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("homepage", out var homepage))
                            PackPage.TryParse(homepage.ToString(), out pageId);
                        if (root.TryGetProperty("cat", out var cat))
                            category = cat.ToString();
                        // Older DMA imports sometimes only recorded id and cat.
                        if (pageId == 0 && String.Equals(category, "Song", StringComparison.OrdinalIgnoreCase) &&
                            root.TryGetProperty("id", out var post) && Int32.TryParse(post.ToString(), out var number) && number > 0)
                            pageId = -number;
                        if (root.TryGetProperty("lastupdate", out var update) && update.ValueKind == JsonValueKind.String &&
                            update.TryGetDateTime(out var date))
                        {
                            // Previous versions wrote unspecified times derived from the UTC epoch.
                            lastUpdate = new DateTimeOffset(date.Kind == DateTimeKind.Unspecified
                                ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : date).ToUnixTimeSeconds();
                        }
                    }
                }
                catch (JsonException)
                {
                    // A manual install can still be linked using config.toml.
                }
            }
            if (!SongEditService.IsPackageRoot(path) && !SongCategory(category))
                return null;

            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            Toml.TryToModel(File.ReadAllText(configPath), out TomlTable config, out _);
            return new LocalSongPack(folder, Value(config, "name") ?? folder, Value(config, "author"),
                Value(config, "version"), pageId, lastUpdate)
            {
                ManifestOnly = SongCategory(category) && Directory.EnumerateFileSystemEntries(path).All(entry =>
                    entry.Equals(configPath, StringComparison.OrdinalIgnoreCase) ||
                    entry.Equals(metaPath, StringComparison.OrdinalIgnoreCase))
            };
        }

        private static bool IsRegularFile(string path) => File.Exists(path) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

        private static bool SongCategory(string category) =>
            String.Equals(category, "Song", StringComparison.OrdinalIgnoreCase) ||
            category?.Contains("Custom Song", StringComparison.OrdinalIgnoreCase) == true ||
            category?.Contains("Additional Difficult", StringComparison.OrdinalIgnoreCase) == true;

        internal static string Value(TomlTable config, string key)
        {
            var value = config?.FirstOrDefault(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            return String.IsNullOrWhiteSpace(text) ? null : text;
        }

        internal static bool SameVersion(string a, string b)
        {
            static string Normalize(string version)
            {
                var text = version?.Trim();
                return text?.Length > 1 && (text[0] == 'v' || text[0] == 'V') && Char.IsDigit(text[1])
                    ? text[1..] : text;
            }
            return !String.IsNullOrWhiteSpace(a) &&
                String.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
        }
    }
}
