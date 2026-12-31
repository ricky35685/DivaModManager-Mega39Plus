using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DivaModManager
{
    public sealed partial class SongArtworkService
    {
        private IReadOnlyDictionary<string, ArchiveStructureSnapshot> previousStructures;

        // Only call under cacheLock. File discovery and the order of providers
        // always come from the live scan. Never open a path supplied by a cache.
        private bool TryCachedStructure(string path, FileInfo file, out ArchiveCacheEntry cached)
        {
            if (archiveCache.TryGetValue(path, out cached) && cached.Matches(file))
                return true;
            if (previousStructures == null || !previousStructures.TryGetValue(
                ArchiveCache.Key(path, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc), out var set))
                return false;
            archiveCache[path] = cached = new ArchiveCacheEntry(file, set);
            return true;
        }

        // Only immutable geometry is reused between scans. No pixels, song
        // objects, load order, user decisions or diagnostics are persisted here.
        internal sealed class ArchiveCache
        {
            private const int MaxArchives = 8192;
            private const int MaxBytes = 32 * 1024 * 1024;
            private readonly string root;
            private readonly Dictionary<string, ArchiveStructureSnapshot> structures;
            internal int Count => structures.Count;

            internal static string Key(string path, long length, DateTime created, DateTime modified)
            {
                var key = FormattableString.Invariant($"{path.ToUpperInvariant()}|{length}|{created.Ticks}|{modified.Ticks}");
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            }

            internal ArchiveCache(SongArtworkService source)
            {
                root = source.modsFolder;
                structures = new();
                lock (source.cacheLock)
                {
                    foreach (var (path, entry) in source.archiveCache)
                    {
                        if (entry.Snapshot.Complete)
                            structures[Key(path, entry.Length, entry.Created, entry.LastWriteTimeUtc)] = entry.Snapshot;
                        if (Count == MaxArchives)
                            break;
                    }
                }
            }

            private ArchiveCache(string root, Dictionary<string, ArchiveStructureSnapshot> structures)
            {
                this.root = NormalizePath(root);
                this.structures = structures;
            }

            internal void Restore(SongArtworkService target)
            {
                if (String.Equals(root, target.modsFolder, StringComparison.OrdinalIgnoreCase))
                    target.previousStructures = structures;
            }

            private static bool CacheError(Exception ex) => ModLoader.IsConfigError(ex) || ex is JsonException;

            internal static ArchiveCache Read(string root, string path)
            {
                if (!File.Exists(path))
                    return null;
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (file.Length is <= 0 or > MaxBytes)
                        return null;
                    var data = JsonSerializer.Deserialize<Dictionary<string, ArchiveStructureSnapshot>>(file);
                    if (data == null || data.Count > MaxArchives || data.Any(item => item.Key.Length != 64 ||
                        item.Value?.FileNames == null || item.Value.FileNames.Any(String.IsNullOrWhiteSpace) ||
                        !item.Value.Complete || item.Value.SpriteSets.Values.Any(set =>
                            set?.Sprites == null || set.Textures == null || set.Sprites.Any(s => s == null) ||
                            set.Textures.Any(t => t == null))))
                        return null;
                    return new ArchiveCache(root, data);
                }
                catch (Exception ex) when (CacheError(ex))
                {
                    return null;
                }
            }

            internal void Save(string path)
            {
                if (String.IsNullOrEmpty(path))
                    return;
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(output, structures);
                        if (output.Length > MaxBytes)
                            return;
                    }
                    File.Move(temp, path, true);
                }
                catch (Exception ex) when (CacheError(ex))
                {
                    // A full disk or an unavailable profile must not prevent browsing.
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) when (CacheError(ex)) { }
                }
            }
        }
    }
}
