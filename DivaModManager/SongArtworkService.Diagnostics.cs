using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivaModManager
{
    public sealed partial class SongArtworkService
    {
        private sealed record BindingSource(string Database, SpriteDatabaseEntry Sprite, int Pv);
        private readonly ConcurrentDictionary<(SongEntry Entry, SongArtworkKind Kind), string> unmatchedSlots = new();
        private readonly ConcurrentDictionary<SongEntry, string> independentThumbnails = new();

        internal void InspectBindings(IEnumerable<LibrarySong> tracks, CancellationToken token, string mergedRoot = null)
        {
            var songs = tracks.Where(song => !song.Entry.IsOrphanResourceEntry && !song.Entry.IsMetadataFragment && !song.Entry.IsSongPatch &&
                !song.Entry.HasStockExtension).ToArray();
            var byPv = songs.Where(song => song.Entry.ModEnabled).ToLookup(song => song.Entry.PvId);
            var byRoot = songs.ToLookup(song => song.Entry.ContentRoot, StringComparer.OrdinalIgnoreCase);
            var bindings = new List<BindingSource>();
            var registeredThumbnails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var merged = new HashSet<int>();
            var placeholders = new HashSet<int>();
            var cacheFile = mergedRoot == null ? null : Path.Combine(mergedRoot, "rom", "2d", "spr_sel_pvtmb.farc");
            var cacheIndex = mergedRoot == null ? null : Path.Combine(mergedRoot, "rom", "2d", "mod_spr_db.bin");
            if (cacheFile != null && File.Exists(cacheFile) && File.Exists(cacheIndex))
            {
                try
                {
                    var index = ReadDatabase(cacheIndex);
                    var cache = ReadArchiveSnapshot(cacheFile, token);
                    if (cache.TryGetSpriteSet("spr_sel_pvtmb.bin", out var set))
                    {
                        for (var i = 0; i < set.Sprites.Count; i++)
                        {
                            var sprite = set.Sprites[i];
                            if (!TryGetTrailingId(sprite.Name, out var id) || sprite.TextureIndex >= set.Textures.Count ||
                                !index.Get(SongArtworkKind.Thumbnail, id).Any(s => s.Index == i &&
                                    s.SetFileName.Equals("spr_sel_pvtmb.bin", StringComparison.OrdinalIgnoreCase)))
                                continue;
                            merged.Add(id);
                            // MMTM 0.2.x uses its final texture as a shared
                            // placeholder at this fixed rectangle.
                            if (sprite.TextureIndex == set.Textures.Count - 1 && sprite.X == 2 && sprite.Y == 2 &&
                                sprite.Width == 512 && sprite.Height == 128)
                                placeholders.Add(id);
                        }
                        // A single ordinary thumbnail can use the same rectangle.
                        if (placeholders.Count < 2)
                            placeholders.Clear();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    merged.Clear();
                    placeholders.Clear();
                }
            }
            foreach (var path in GetGlobalDatabasePaths())
            {
                token.ThrowIfCancellationRequested();
                SpriteDatabaseSnapshot database;
                try
                {
                    database = ReadDatabase(path);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    foreach (var track in byRoot[GetContentRootFromDatabase(path)])
                        track.Add(SongConcern.Artwork, "图片索引无法读取",
                            "请对照原版曲包核对 mod_spr_db.bin，确认没有混用不同版本的图集和索引。", path);
                    continue;
                }
                foreach (var sprite in database.Entries)
                {
                    if (!TryCreateArtworkLookupKey(sprite, out var key))
                        continue;
                    if (key.Kind == SongArtworkKind.Thumbnail)
                    {
                        registeredThumbnails.Add(sprite.Name);
                        // The generated atlas replaces these generic bindings.
                        // Independent/custom sets can still conflict.
                        if (merged.Contains(key.PvId) &&
                            sprite.SetFileName.Equals("spr_sel_pvtmb.bin", StringComparison.OrdinalIgnoreCase) &&
                            !PathsEqual(GetContentRootFromDatabase(path), mergedRoot))
                            continue;
                    }
                    bindings.Add(new BindingSource(path, sprite, key.PvId));
                }
            }

            // A replacement reusing an ID and its existing name can be
            // deliberate. Report only IDs which map to distinct identities.
            foreach (var group in bindings.GroupBy(b => b.Sprite.Id))
                Compare(group, "Sprite", b => b.Sprite.Name);
            foreach (var group in bindings.GroupBy(b => b.Sprite.SetId))
                Compare(group, "SpriteSet", b => b.Sprite.SetFileName);

            void Compare(IGrouping<uint, BindingSource> group, string type, Func<BindingSource, string> key)
            {
                token.ThrowIfCancellationRequested();
                var first = group.First();
                var other = group.FirstOrDefault(row => !key(first).Equals(key(row), StringComparison.OrdinalIgnoreCase));
                if (other == null)
                    return;
                foreach (var row in group.DistinctBy(row => row.Pv))
                {
                    var conflict = key(first).Equals(key(row), StringComparison.OrdinalIgnoreCase) ? other : first;
                    var description = $"{GetProviderName(row.Database)} 的 {key(row)} 与 {GetProviderName(conflict.Database)} 的 " +
                        $"{key(conflict)} 使用相同编号。请分别启用两个来源，对比游戏内图片。";
                    foreach (var song in byPv[row.Pv])
                        song.Add(SongConcern.Artwork | SongConcern.Conflict,
                            $"{type} 编号 {group.Key} 指向不同内容", description, conflict.Database);
                }
            }

            foreach (var track in songs)
            {
                token.ThrowIfCancellationRequested();
                var entry = track.Entry;
                if (entry.ModEnabled && placeholders.Contains(entry.PvId))
                {
                    if (entry.ThumbnailExists && independentThumbnails.TryGetValue(entry, out var independent))
                        track.Add(SongConcern.None, "另有独立小图标",
                            "合并缓存中为占位图，但另一个已登记的独立图集可提供此图。DML 0.0.16 支持独立图集，请以游戏实际显示为准。", independent);
                    else
                        track.Add(SongConcern.Artwork, "合并缓存使用占位图",
                            "MegaMixThumbnailManager 缓存中此曲与其他曲目共用默认图片。核对原包图集及索引，更新后重启游戏刷新缓存。", cacheFile);
                }
                foreach (var kind in ArtworkKinds)
                {
                    if (!unmatchedSlots.TryGetValue((entry, kind), out var path))
                        continue;
                    if (kind == SongArtworkKind.Thumbnail && entry.ModEnabled && merged.Contains(entry.PvId) &&
                        Path.GetFileName(path).Equals("spr_sel_pvtmb.farc", StringComparison.OrdinalIgnoreCase))
                        continue;
                    track.Add(SongConcern.Artwork, GetKindDisplayName(kind) + "登记位置不符",
                        "仅能按名称找到图像。核对 mod_spr_db.bin 与图集是否来自同一版本，管理器只允许预览。", path);
                }
                if (entry.ThumbnailExists && entry.ModEnabled && !registeredThumbnails.Contains($"SPR_SEL_PVTMB_{entry.PvId:D3}"))
                    track.Add(SongConcern.Artwork, "小图标可预览，未找到标准登记名",
                        $"加载器按 SPR_SEL_PVTMB_{entry.PvId:D3} 查找。检查缩略图插件和图片索引。", Path.Combine(entry.ContentRoot, "rom", "2d"));
                foreach (var path in entry.ArtworkPaths.Where(File.Exists))
                {
                    try
                    {
                        if (ReadArchiveHeaderSnapshot(path).FileNames.Count > 0)
                            continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    track.Add(SongConcern.Artwork | SongConcern.Selection, "歌曲图片档无法读取",
                        "FARC 没有可读的目录。请用同版本完整包核对文件，不要删除共享图集。", path);
                }
            }
        }
    }
}
