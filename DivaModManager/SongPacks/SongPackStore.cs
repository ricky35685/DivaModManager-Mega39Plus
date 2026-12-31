using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DivaModManager.SongPacks
{
    internal sealed record PackRevision(string Stamp, string Label, long Updated)
    {
        internal static PackRevision From(SongPackRelease release) =>
            new PackRevision(release.Stamp, release.VersionLabel, release.Updated);
    }

    internal sealed record PendingPack(PackRevision Revision, string Source, DateTimeOffset Opened);

    internal sealed record InstalledPack(
        string Folder, string ConfigVersion, PackRevision Revision, string Source, DateTimeOffset Recorded, string Backup)
    {
        // Optional for existing tracking.json files and ordinary installations.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RepairRestore BeforeRepair { get; init; }
    }

    internal sealed record PackPreference
    {
        internal const int HistoryLimit = 20;
        public bool Seen { get; init; }
        public bool Ignored { get; init; }
        public PackRevision FollowedAt { get; init; }
        // First observed remote version for an installed folder. It is not an install receipt.
        public PackRevision ObservedAt { get; init; }
        public string Skipped { get; init; }
        public string LinkedFolder { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string AutoLinkReason { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string AutoLinkIdentity { get; init; }
        // An explicit unlink must survive the next match, including a restart.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string UnlinkedFolder { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int MatchedDivaId { get; init; }
        public string CustomUrl { get; init; }
        public PendingPack Pending { get; init; }
        public InstalledPack[] History { get; init; } = Array.Empty<InstalledPack>();

        internal PackPreference Follow(SongPackRelease release) => this with
        {
            Seen = true, Ignored = false, FollowedAt = FollowedAt ?? PackRevision.From(release)
        };

        internal PackPreference Queue(SongPackRelease release, string source) => this with
        {
            Seen = true, Ignored = false,
            Pending = new PendingPack(PackRevision.From(release), source, DateTimeOffset.UtcNow)
        };

        internal PackPreference Record(InstalledPack installation) => this with
        {
            Seen = true, Ignored = false, Skipped = null, LinkedFolder = installation.Folder,
            AutoLinkReason = null, AutoLinkIdentity = null, UnlinkedFolder = null,
            Pending = null, ObservedAt = null, History = History.Prepend(installation).Take(HistoryLimit).ToArray()
        };
    }

    internal sealed record PackPreferences
    {
        public int Schema { get; init; } = 1;
        public long DiscoverFrom { get; init; } = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
        public Dictionary<int, PackPreference> Items { get; init; } = new();

        internal PackPreference Get(int id) => Items.TryGetValue(id, out var item) ? item : new PackPreference();

        internal PackPreferences Change(IEnumerable<int> ids, Func<PackPreference, PackPreference> update) =>
            Change(ids, (_, previous) => update(previous));

        internal PackPreferences Change(IEnumerable<int> ids, Func<int, PackPreference, PackPreference> update)
        {
            var next = new Dictionary<int, PackPreference>(Items);
            foreach (var id in ids.Where(PackPage.IsRemote).Distinct())
            {
                var previous = Get(id);
                var changed = update(id, previous);
                if (changed == null)
                    next.Remove(id); // Undo can restore the absence of a preference, including for mirror selection.
                else
                    next[id] = RepairTracking.PreserveUserChanges(previous, changed);
            }
            return this with { Items = next };
        }
    }

    internal sealed record PackCatalog
    {
        public DateTimeOffset? LastRefresh { get; init; }
        public DateTimeOffset? LastDivaRefresh { get; init; }
        public int LastDivaId { get; init; }
        public Dictionary<int, SongPackRelease> Releases { get; init; } = new();
        public int[] Unavailable { get; init; } = Array.Empty<int>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LinkCatalogSnapshot CompleteLinks { get; init; }

        internal PackCatalog Merge(PackSyncResult result, DateTimeOffset started)
        {
            var items = new Dictionary<int, SongPackRelease>(Releases);
            foreach (var release in result.Releases)
                items[release.Id] = release;
            return this with
            {
                Releases = items,
                LastRefresh = result.DiscoveryComplete ? started : LastRefresh,
                Unavailable = Unavailable.Union(result.Missing).Except(result.Releases.Select(item => item.Id)).ToArray()
            };
        }

        internal PackCatalog MergeDiva(PackSyncResult result, DateTimeOffset started)
        {
            // DMA exposes modification time, not publication time. Establish a
            // baseline from a complete listing. Never promote a bumped old ID.
            var items = new Dictionary<int, SongPackRelease>(Releases);
            var highest = LastDivaId;
            foreach (var release in result.Releases.Where(release => release.Id < 0))
            {
                highest = Math.Max(highest, -release.Id);
                var published = items.TryGetValue(release.Id, out var known) ? known.Published :
                    LastDivaId > 0 && -release.Id > LastDivaId ? release.Updated : 0;
                items[release.Id] = release with
                {
                    Published = published,
                    DivaChanged = known != null && (known.DivaChanged || release.Updated > known.Updated ||
                        release.Updated == known.Updated && release.Stamp != known.Stamp)
                };
            }
            return this with
            {
                Releases = items,
                LastDivaId = result.DiscoveryComplete ? highest : LastDivaId,
                LastDivaRefresh = result.DiscoveryComplete ? started : LastDivaRefresh,
                Unavailable = Unavailable.Union(result.Missing).Except(result.Releases.Select(item => item.Id)).ToArray()
            };
        }
    }

    /// <summary>Per Mods directory. A broken network cache must never reset user decisions.</summary>
    internal sealed class SongPackStore
    {
        private readonly string folder;
        internal string PreferencesPath => Path.Combine(folder, "tracking.json");
        internal string CatalogPath => Path.Combine(folder, "catalog.json");
        internal string ArtworkPath => Path.Combine(folder, "artwork-v1.json");
        private string PvPath => Path.Combine(folder, "pv-links.json");
        internal bool IsEnabled => File.Exists(PreferencesPath);

        internal SongPackStore(string modsFolder, string basePath = null)
        {
            var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsFolder)).ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
            folder = Path.Combine(basePath ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DivaModManager", "SongPacks", hash);
        }

        internal PackPreferences ReadPreferences()
        {
            if (!IsEnabled)
                return new PackPreferences();
            try
            {
                var state = JsonSerializer.Deserialize<PackPreferences>(File.ReadAllBytes(PreferencesPath));
                if (state?.Schema != 1 || state.DiscoverFrom <= 0 || state.Items == null ||
                    state.Items.Any(pair => !PackPage.IsRemote(pair.Key) || pair.Value?.History == null ||
                        pair.Value.History.Any(record => record?.Revision == null ||
                            record.BeforeRepair?.Pending is { Revision: null } ||
                            record.BeforeRepair?.Displaced is { Revision: null } or { BeforeRepair: not null }) ||
                        pair.Value.Pending is { Revision: null }))
                    throw new JsonException();
                return state;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"曲包记录无法读取，已保留原文件。请检查 {PreferencesPath} 和同目录下的 .bak 备份。", ex);
            }
        }

        internal PackCatalog ReadCatalog()
        {
            if (File.Exists(CatalogPath))
            {
                try
                {
                    var catalog = JsonSerializer.Deserialize<PackCatalog>(File.ReadAllBytes(CatalogPath));
                    if (catalog?.Releases != null && catalog.Unavailable != null &&
                        catalog.Releases.All(pair => PackPage.IsRemote(pair.Key) && pair.Value?.Id == pair.Key &&
                            !String.IsNullOrWhiteSpace(pair.Value.Title) && pair.Value.Sources != null &&
                            pair.Value.Sources.All(s => PackSource.TryParse(s?.Url, out _))))
                        return catalog;
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // A catalog can be rebuilt at the next refresh.
                }
            }
            return new PackCatalog();
        }

        internal PackPvIndex ReadPvIndex()
        {
            try
            {
                if (File.Exists(PvPath))
                {
                    var index = JsonSerializer.Deserialize<PackPvIndex>(File.ReadAllBytes(PvPath));
                    if (index?.IsUsable == true)
                        return index;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            return null;
        }

        internal void Save(PackPvIndex index) => Write(PvPath, index, false);
        internal void Save(PackPreferences state) => Write(PreferencesPath, state, true);
        internal void Save(PackCatalog catalog) => Write(CatalogPath, catalog, false);

        internal void SaveLinks(PackPreferences expected, PackPreferences next, bool existed)
        {
            if (IsEnabled != existed || (!existed && expected.Items.Count > 0) ||
                existed && !JsonSerializer.SerializeToUtf8Bytes(ReadPreferences()).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected)))
                throw new InvalidOperationException("其他窗口或程序已更改曲包记录，请重新打开管理器后再关联。");
            Save(next);
        }

        private void Write<T>(string path, T data, bool backup)
        {
            Directory.CreateDirectory(folder);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(data));
                if (backup && File.Exists(path))
                    File.Replace(temporary, path, path + ".bak");
                else
                    File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}
