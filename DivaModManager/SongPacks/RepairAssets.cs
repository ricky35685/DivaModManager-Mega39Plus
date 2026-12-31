using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using DivaModManager.Audio;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairAsset(string RelativePath, string SourcePath, int PvId, string Reason);

    // The caller verifies the pack identity and stages the source separately.
    // Never infer a file by searching Mods for something with a similar name.
    internal static class RepairAssets
    {
        private enum Kind { Main, Alternate, Video, Chart, Artwork }

        private sealed record Asset(Kind Kind, string Slot, string Reference, string Path, string Label);
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        internal static IReadOnlyList<RepairAsset> Compare(LibraryPack target, LibraryPack source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var plan = new List<RepairAsset>();
            if (!LocalSongPack.SameVersion(target.Version, source.Version) ||
                Contains(target.Root, source.Root) || Contains(source.Root, target.Root))
                return plan;

            var local = UniqueSongs(target);
            var incoming = UniqueSongs(source);
            var artwork = new SongArtworkService(String.Empty);
            var used = new HashSet<string>(Names);
            foreach (var (id, song) in local.OrderBy(item => item.Key))
            {
                token.ThrowIfCancellationRequested();
                if (!incoming.TryGetValue(id, out var original) ||
                    !Names.Equals(Path.GetRelativePath(target.Root, song.ContentRoot),
                        Path.GetRelativePath(source.Root, original.ContentRoot)))
                    continue;

                var references = Assets(original).Distinct().ToLookup(Key, Names);
                foreach (var old in Assets(song))
                {
                    token.ThrowIfCancellationRequested();
                    var options = references[Key(old)].Take(2).ToArray();
                    if (options.Length != 1)
                        continue;
                    try
                    {
                        var replacement = Match(song, old, original, options[0], artwork, token);
                        if (replacement != null && used.Add(replacement.RelativePath))
                            plan.Add(replacement);
                    }
                    catch (Exception ex) when (ModLoader.IsConfigError(ex))
                    {
                        // Inaccessible or unsafe paths are not missing files.
                        // Keep checking independent assets in the same package.
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return plan;
        }

        private static bool Contains(string root, string path) =>
            !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path) ||
            (Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar)
                .StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);

        private static Dictionary<int, SongEntry> UniqueSongs(LibraryPack pack) =>
            pack.Songs.Select(s => s.Entry)
                .Where(e => e.PvId > 0 && !e.IsMetadataFragment && !e.IsOrphanResourceEntry &&
                    Names.Equals(e.ModRoot, pack.Root) && Path.IsPathFullyQualified(e.ContentRoot))
                .GroupBy(e => e.PvId).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single());

        private static string Key(Asset a) => a.Slot + "|" + a.Reference.Replace('\\', '/');

        // The batch preflight uses the same declaration and containment
        // rules as the final comparison, including video extension fallback.
        internal static IEnumerable<string> LocalPaths(SongEntry song, bool artworkOnly = false) => Assets(song)
            .Where(asset => (!artworkOnly || asset.Kind == Kind.Artwork) && LocalDeclaration(song, asset))
            .Select(asset => asset.Path).Distinct(Names);

        private static IEnumerable<Asset> Assets(SongEntry song)
        {
            foreach (var chart in song.Difficulties.Where(d => !d.IsAvailableFromGame && !d.UsesInheritedScript &&
                !String.IsNullOrWhiteSpace(d.ScriptReference)))
                yield return new Asset(Kind.Chart, $"chart:{chart.NormalizedName}:{chart.Index}:{chart.IsExtra}",
                    chart.ScriptReference, chart.ScriptPath, chart.DisplayName + " 谱面");

            if (song.IsSongPatch || song.HasStockExtension || song.Format == SongFormat.AdditionalDifficulty)
                yield break;

            if (!String.IsNullOrWhiteSpace(song.AudioReference))
                yield return new Asset(Kind.Main, "main", song.AudioReference, song.AudioPath, "主音轨");
            for (var i = 0; i < song.AlternateAudioReferences.Count; i++)
                yield return new Asset(Kind.Alternate, $"voice:{i}", song.AlternateAudioReferences[i],
                    song.AlternateAudioPaths.ElementAtOrDefault(i), "演唱版本");
            for (var i = 0; i < song.VideoReferences.Count; i++)
                yield return new Asset(Kind.Video, "video", song.VideoReferences[i],
                    song.VideoPaths.ElementAtOrDefault(i), "视频");

            // Only the standard, individual PV archive can be replaced. In
            // particular never propose a shared thumbnail atlas or sprite index.
            foreach (var path in song.ArtworkPaths)
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                const string prefix = "spr_sel_pv";
                if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Int32.TryParse(stem[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var pv) &&
                    pv == song.PvId)
                    yield return new Asset(Kind.Artwork, "art", "rom/2d/" + Path.GetFileName(path), path, "单曲图片档");
            }
        }

        private static RepairAsset Match(SongEntry song, Asset old, SongEntry original, Asset source,
            SongArtworkService artwork, CancellationToken token)
        {
            if (!LocalDeclaration(song, old) || !LocalDeclaration(original, source) || !File.Exists(source.Path))
                return null;
            var relative = Path.GetRelativePath(original.ModRoot, source.Path);
            var destination = Path.Combine(song.ModRoot, relative);
            if (!Names.Equals(old.Path, destination))
            {
                // The game also accepts the other supported movie extension.
                // Restore it under its actual filename, never relabel a video.
                if (old.Kind != Kind.Video || RegularFileExists(old.Path) ||
                    !Names.Equals(destination, Path.ChangeExtension(old.Path, Path.GetExtension(source.Path))))
                    return null;
                SongEditService.ValidatePathUnderRoot(song.ModRoot, destination);
            }
            var exists = RegularFileExists(destination);
            if (old.Kind == Kind.Artwork)
            {
                if (song.JacketExists || song.BackgroundExists || song.ArtworkPaths.Any(p =>
                    !Names.Equals(p, destination) && File.Exists(p)))
                    return null;
                if (exists && !artwork.IsDamagedSingleArchive(song, destination, token) ||
                    !artwork.IsUsableSingleArchive(original, source.Path, token))
                    return null;
            }
            else
            {
                if (exists && !IsDamaged(destination, token) || SongFileChecks.InspectHeader(source.Path) != null)
                    return null;
                if (old.Kind is (Kind.Main or Kind.Alternate) && !ValidAudio(original, source, token))
                    return null;
            }
            return new RepairAsset(relative, source.Path, song.PvId,
                old.Label + (exists ? "损坏" : "缺失"));
        }

        private static bool RegularFileExists(string path)
        {
            try
            {
                // File.Exists also returns false on access failure. Only a
                // genuinely absent path can be proposed as a new asset.
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("目标位置不是普通文件。");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool LocalDeclaration(SongEntry song, Asset asset)
        {
            var reference = asset.Reference.Replace('\\', '/');
            if (!reference.StartsWith("rom/", StringComparison.OrdinalIgnoreCase) ||
                reference.Split('/').Any(p => String.IsNullOrWhiteSpace(p) || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                String.IsNullOrEmpty(asset.Path) || !Path.IsPathFullyQualified(asset.Path))
                return false;
            var extension = Path.GetExtension(asset.Path).ToLowerInvariant();
            var supported = asset.Kind switch
            {
                Kind.Chart => extension == ".dsc",
                Kind.Video => extension is ".usm" or ".mp4",
                Kind.Artwork => extension == ".farc",
                _ => PreviewAudioFile.Supports(asset.Path)
            };
            if (!supported)
                return false;
            var declared = Path.GetFullPath(reference, song.ContentRoot);
            if (!Names.Equals(declared, asset.Path) && !(asset.Kind == Kind.Video &&
                Names.Equals(Path.ChangeExtension(declared, extension), asset.Path)))
                return false;
            // A virtual path may have resolved to game:// or another mod. Do
            // not write through that override, even when its audio is corrupt.
            SongEditService.ValidatePathUnderRoot(song.ModRoot, asset.Path);
            return true;
        }

        internal static bool IsDamaged(string path, CancellationToken token)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 8)
                return true;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".ogg" or ".oga")
            {
                // An Ogg container may be intentionally encoded with a codec
                // the preview player doesn't support. Do not call it damaged.
                Span<byte> head = stackalloc byte[289];
                var read = stream.Read(head);
                if (read >= 28 && BitConverter.ToUInt32(head) == 0x5367674f &&
                    34 + head[26] <= read && !head.Slice(27 + head[26], 7).SequenceEqual(VorbisIdentification))
                    return false;
                stream.Position = 0;
                try { VorbisContainer.Validate(stream, token); }
                catch (InvalidDataException) { return true; }
                return false;
            }
            // Preserve custom DSC variants and uncommon video encodings.
            // An unknown signature alone is not proof that a file is broken.
            if (extension == ".wav")
                return SongFileChecks.InspectHeader(path) != null;
            Span<byte> prefix = stackalloc byte[8];
            return stream.Read(prefix) == prefix.Length && BitConverter.ToUInt64(prefix) == 0;
        }

        private static readonly byte[] VorbisIdentification = System.Text.Encoding.ASCII.GetBytes("\x01vorbis");

        private static bool ValidAudio(SongEntry song, Asset source, CancellationToken token)
        {
            var candidate = new LibrarySong(song, null)
            {
                Audio = new[] { new PreviewAudioFile(song.ModRoot, source.Path, source.Label) }
            };
            SongFileChecks.VerifyAudio(new[] { candidate }, token, null);
            return !candidate.AudioFailure;
        }
    }
}

namespace DivaModManager
{
    public sealed partial class SongArtworkService
    {
        // Build once per index. A shared set or a set with unrecognised
        // labels has no single owner and cannot be repaired unattended.
        internal IReadOnlyDictionary<string, int> SingleArchiveOwners(string root, string database, CancellationToken token)
        {
            SongEditService.ValidatePathUnderRoot(root, database);
            var owners = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            SpriteDatabaseSnapshot index;
            try { index = ReadDatabase(database); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return owners;
            }
            foreach (var sprite in index.Entries)
            {
                token.ThrowIfCancellationRequested();
                var stem = Path.GetFileNameWithoutExtension(sprite.SetFileName);
                var pv = TryCreateArtworkLookupKey(sprite, out var key) && key.Kind != SongArtworkKind.Thumbnail
                    ? key.PvId : 0;
                if (!owners.TryAdd(stem, pv) && owners[stem] != pv)
                    owners[stem] = 0;
            }
            return owners;
        }

        private static bool IndividualSprite(SpriteStructureSnapshot sprite, int pv)
        {
            const string prefix = "SPR_SEL_PV";
            var label = sprite.Name;
            if (label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var separator = label.IndexOf('_', prefix.Length);
                if (separator < 0 || !Int32.TryParse(label[prefix.Length..separator], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var owner) || owner != pv)
                    return false;
            }
            return !IsThumbnailLabel(label) && (TryGetTrailingId(label, out var id) && id == pv ||
                label.Equals("SONG_JK001", StringComparison.OrdinalIgnoreCase) ||
                label.Equals("SONG_BG001", StringComparison.OrdinalIgnoreCase));
        }

        internal bool IsDamagedSingleArchive(SongEntry song, string path, CancellationToken token)
        {
            using var readable = File.OpenRead(path);
            var archive = ReadArchiveSnapshot(path, token);
            if (archive.FileNames.Count == 0)
                return true;
            if (archive.FileNames.Count != 1 ||
                !Path.GetFileNameWithoutExtension(archive.FileNames[0]).Equals(
                    Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!archive.TryGetSpriteSet(archive.FileNames[0], out var set))
                return true;
            // Even a partial, locally edited set may hold usable sprites.
            foreach (var sprite in set.Sprites)
            {
                if (!IndividualSprite(sprite, song.PvId))
                    return false;
                try { ValidateSprite(set, sprite); return false; }
                catch (InvalidDataException) { }
            }
            return true;
        }

        internal bool IsUsableSingleArchive(SongEntry song, string path, CancellationToken token)
        {
            var archive = ReadArchiveSnapshot(path, token);
            if (!archive.Complete || archive.FileNames.Count != 1 ||
                !Path.GetFileNameWithoutExtension(archive.FileNames[0]).Equals(
                    Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) ||
                !archive.TryGetSpriteSet(archive.FileNames[0], out var set) || set.Sprites.Count == 0)
                return false;
            foreach (var sprite in set.Sprites)
            {
                if (!IndividualSprite(sprite, song.PvId))
                    return false;
                ValidateSprite(set, sprite);
            }
            SongEditService.ValidatePathUnderRoot(song.ModRoot, Path.Combine(song.ContentRoot, "rom", "2d", "mod_spr_db.bin"));
            foreach (var kind in new[] { SongArtworkKind.Jacket, SongArtworkKind.Background })
            {
                var location = ResolveLocation(song, kind, true, token);
                if (location == null || !PathsEqual(location.ArchivePath, path))
                    continue;
                var sprite = SelectSprite(set, location, song.PvId, kind, false);
                if (sprite != null && !location.IndexMismatch)
                    return true;
            }
            return false;
        }
    }
}
