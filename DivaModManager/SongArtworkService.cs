using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using BcnPixelFormat = BCnEncoder.Encoder.PixelFormat;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace DivaModManager
{
    public enum SongArtworkKind
    {
        Thumbnail,
        Jacket,
        Background
    }

    public sealed class SongArtworkPreview
    {
        internal SongArtworkPreview(
            SongArtworkKind kind,
            byte[] pngBytes,
            int width,
            int height,
            string sourceDescription,
            string archivePath,
            bool canReplace,
            string message)
        {
            Kind = kind;
            PngBytes = pngBytes ?? Array.Empty<byte>();
            Width = width;
            Height = height;
            SourceDescription = sourceDescription ?? String.Empty;
            ArchivePath = archivePath ?? String.Empty;
            CanReplace = canReplace;
            Message = message ?? String.Empty;
        }

        public SongArtworkKind Kind { get; }
        public byte[] PngBytes { get; }
        public int Width { get; }
        public int Height { get; }
        public string SourceDescription { get; }
        public string ArchivePath { get; }
        public bool CanReplace { get; }
        public string Message { get; }
        public bool IsAvailable => PngBytes.Length > 0;

        internal static SongArtworkPreview Missing(SongArtworkKind kind, string message)
        {
            return new SongArtworkPreview(kind, null, 0, 0, String.Empty, String.Empty, false, message);
        }
    }

    public sealed class SongArtworkAvailability
    {
        internal SongArtworkAvailability(bool thumbnail, bool jacket, bool background)
        {
            Thumbnail = thumbnail;
            Jacket = jacket;
            Background = background;
        }

        public bool Thumbnail { get; }
        public bool Jacket { get; }
        public bool Background { get; }

        public bool IsAvailable(SongArtworkKind kind)
        {
            return kind switch
            {
                SongArtworkKind.Thumbnail => Thumbnail,
                SongArtworkKind.Jacket => Jacket,
                SongArtworkKind.Background => Background,
                _ => false
            };
        }
    }

    /// <summary>
    /// Reads and edits MEGA39+ sprite atlases. Game atlases are stored upside down;
    /// all crop coordinates are applied after the atlas is vertically corrected.
    /// </summary>
    public sealed partial class SongArtworkService
    {
        private readonly object cacheLock = new object();
        private readonly Dictionary<string, DatabaseCacheEntry> databaseCache =
            new Dictionary<string, DatabaseCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ArchiveCacheEntry> archiveCache =
            new Dictionary<string, ArchiveCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ArchiveCacheEntry> archiveHeaderCache =
            new Dictionary<string, ArchiveCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string[]> thumbnailArchivePathCache =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Lazy<string[]> mountedRoots;
        private readonly SongEditService editService;
        private readonly string modsFolder;
        private readonly Lazy<GlobalSpriteDatabaseIndex> globalDatabaseIndex;
        private readonly Lazy<GlobalLooseArchiveIndex> globalLooseArchiveIndex;
        private int globalDatabaseIndexBuildCount;
        private int archiveSnapshotBuildCount;
        private bool PlaylistOnly { get; init; }

        internal static SongArtworkService ForPlaylist() => new(String.Empty) { PlaylistOnly = true };

        public SongArtworkService(string modsFolder, SongEditService editService = null)
        {
            this.modsFolder = NormalizePath(modsFolder);
            this.editService = editService ?? new SongEditService();
            mountedRoots = new Lazy<string[]>(() => SongCatalogService.GetMountedContentRoots(this.modsFolder));
            globalDatabaseIndex = new Lazy<GlobalSpriteDatabaseIndex>(
                BuildGlobalDatabaseIndex,
                LazyThreadSafetyMode.ExecutionAndPublication);
            globalLooseArchiveIndex = new Lazy<GlobalLooseArchiveIndex>(
                BuildGlobalLooseArchiveIndex,
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        internal int GlobalDatabaseIndexBuildCount =>
            Volatile.Read(ref globalDatabaseIndexBuildCount);
        internal int ArchiveSnapshotBuildCount =>
            Volatile.Read(ref archiveSnapshotBuildCount);

        public Task<SongArtworkPreview> LoadPreviewAsync(
            SongEntry song,
            SongArtworkKind kind,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() => LoadPreview(song, kind, cancellationToken), cancellationToken);
        }

        public bool ProbeAvailability(
            SongEntry song,
            SongArtworkKind kind,
            CancellationToken cancellationToken = default)
        {
            if (song == null)
                return false;

            try
            {
                var location = ResolveLocation(song, kind, false, cancellationToken);
                if (location == null)
                    return false;

                // A sprite database is an index, not proof that a matching
                // texture and valid rectangle were shipped in the archive.
                var archive = ReadArchiveSnapshot(location.ArchivePath, cancellationToken);
                if (!archive.TryGetSpriteSet(location.InternalFileName, out var spriteSet))
                    return false;
                var sprite = SelectSprite(spriteSet, location, song.PvId, kind);
                ValidateSprite(spriteSet, sprite);
                if (location.IndexMismatch)
                    unmatchedSlots[(song, kind)] = location.ArchivePath;
                else if (location.IndependentThumbnail)
                    independentThumbnails[song] = location.ArchivePath;
                return true;
            }
            catch (Exception exception) when (!(exception is OperationCanceledException))
            {
                return false;
            }
        }

        public SongArtworkAvailability ProbeAvailability(
            SongEntry song,
            CancellationToken cancellationToken = default)
        {
            if (song == null)
                return new SongArtworkAvailability(false, false, false);

            return new SongArtworkAvailability(
                ProbeAvailability(song, SongArtworkKind.Thumbnail, cancellationToken),
                ProbeAvailability(song, SongArtworkKind.Jacket, cancellationToken),
                ProbeAvailability(song, SongArtworkKind.Background, cancellationToken));
        }

        public IReadOnlyDictionary<SongEntry, SongArtworkAvailability> ProbeAvailability(
            IEnumerable<SongEntry> songs,
            CancellationToken cancellationToken = default,
            IProgress<string> progress = null)
        {
            var entries = (songs ?? Enumerable.Empty<SongEntry>())
                .Where(song => song != null)
                .Distinct()
                .ToArray();
            progress?.Report("正在读取图片索引…");
            var archivePaths = CollectPotentialArchivePaths(entries, cancellationToken);
            var processed = 0;
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount)
            };
            Parallel.ForEach(archivePaths, parallelOptions, path =>
            {
                try { ReadArchiveSnapshot(path, cancellationToken); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                var current = Interlocked.Increment(ref processed);
                if (current % 25 == 0 || current == archivePaths.Count)
                    progress?.Report($"正在核对图片档  {current} / {archivePaths.Count}");
            });

            var availability = new Dictionary<SongEntry, SongArtworkAvailability>();
            foreach (var song in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (availability.Count % 100 == 0)
                    progress?.Report($"正在匹配小图标、封面和背景  {availability.Count} / {entries.Length}");
                availability.Add(song, ProbeAvailability(song, cancellationToken));
            }
            return availability;
        }

        public async Task<SongEditResult> ReplaceAsync(
            SongEntry song,
            SongArtworkKind kind,
            string imagePath,
            CancellationToken cancellationToken = default)
        {
            if (song == null)
                return SongEditResult.Failed("没有选中歌曲。");
            if (String.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                return SongEditResult.Failed("请选择存在的 PNG、JPEG 或 BMP 图片。");

            PreparedReplacement replacement;
            try
            {
                replacement = await Task.Run(
                    () => PrepareReplacement(song, kind, imagePath, cancellationToken),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return SongEditResult.Failed($"无法生成 {GetKindDisplayName(kind)}：{UserErrorMessage.From(exception)}");
            }

            return await editService.ReplaceArtworkArchiveAsync(
                song,
                replacement.Location.ArchivePath,
                replacement.Location.OwnerContentRoot,
                replacement.OriginalHash,
                replacement.ArchiveBytes,
                GetKindDisplayName(kind),
                cancellationToken);
        }

        private IReadOnlyList<string> CollectPotentialArchivePaths(
            IReadOnlyList<SongEntry> songs,
            CancellationToken cancellationToken)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var thumbnailDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var contentGroup in songs.GroupBy(song => song.ContentRoot, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var twoDDirectory = Path.Combine(contentGroup.Key ?? String.Empty, "rom", "2d");
                AddThumbnailArchives(twoDDirectory, paths, thumbnailDirectories);
                foreach (var song in contentGroup)
                    AddPerPvArchives(twoDDirectory, song, paths);

                foreach (var databasePath in EnumerateSpriteDatabases(contentGroup.Key))
                {
                    SpriteDatabaseSnapshot database;
                    try
                    {
                        database = ReadDatabase(databasePath);
                    }
                    catch
                    {
                        continue;
                    }
                    foreach (var song in contentGroup)
                    {
                        foreach (var kind in ArtworkKinds)
                        {
                            foreach (var match in FindDatabaseMatches(database, song, kind))
                                AddSetArchive(twoDDirectory, match.SetFileName, paths);
                        }
                    }
                }
            }

            foreach (var song in songs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var looseArchive in GetGlobalLooseArchiveCandidates(song))
                    paths.Add(looseArchive.Path);
                foreach (var kind in ArtworkKinds)
                {
                    foreach (var database in GetGlobalDatabaseCandidates(song, kind))
                    {
                        var twoDDirectory = Path.GetDirectoryName(database.Path);
                        foreach (var match in FindDatabaseMatches(database.Snapshot, song, kind))
                            AddSetArchive(twoDDirectory, match.SetFileName, paths);
                        if (kind == SongArtworkKind.Thumbnail)
                            AddThumbnailArchives(twoDDirectory, paths, thumbnailDirectories);
                        else
                            AddPerPvArchives(twoDDirectory, song, paths);
                    }
                }
            }
            return paths.ToArray();
        }

        private void AddThumbnailArchives(
            string twoDDirectory,
            ISet<string> paths,
            ISet<string> visitedDirectories)
        {
            if (String.IsNullOrWhiteSpace(twoDDirectory) || !visitedDirectories.Add(twoDDirectory))
                return;
            foreach (var path in GetThumbnailArchivePaths(twoDDirectory))
                paths.Add(path);
        }

        private static void AddPerPvArchives(
            string twoDDirectory,
            SongEntry song,
            ISet<string> paths)
        {
            if (String.IsNullOrWhiteSpace(twoDDirectory))
                return;
            foreach (var rawId in GetRawIds(song))
            {
                var path = Path.Combine(twoDDirectory, $"spr_sel_pv{rawId}.farc");
                if (File.Exists(path))
                    paths.Add(path);
            }
        }

        private static void AddSetArchive(
            string twoDDirectory,
            string setFileName,
            ISet<string> paths)
        {
            if (String.IsNullOrWhiteSpace(twoDDirectory))
                return;
            var normalizedSetName = Path.GetFileName(setFileName ?? String.Empty);
            if (String.IsNullOrWhiteSpace(normalizedSetName))
                return;
            var path = Path.Combine(
                twoDDirectory,
                Path.GetFileNameWithoutExtension(normalizedSetName) + ".farc");
            if (File.Exists(path))
                paths.Add(path);
        }

        private static readonly SongArtworkKind[] ArtworkKinds =
        {
            SongArtworkKind.Thumbnail,
            SongArtworkKind.Jacket,
            SongArtworkKind.Background
        };

        public static string GetKindDisplayName(SongArtworkKind kind)
        {
            return kind switch
            {
                SongArtworkKind.Thumbnail => "歌曲小图标",
                SongArtworkKind.Jacket => "歌曲封面",
                SongArtworkKind.Background => "歌曲背景",
                _ => "歌曲图片"
            };
        }

        // List covers share the same provider and sprite selection as the
        // details panel. Downsample before encoding so a virtualized row never
        // holds a full game texture or a full-resolution PNG.
        internal SongArtworkPreview LoadListCover(SongEntry song, bool scanned, CancellationToken token,
            Action<SongArtworkKind> prepare = null)
        {
            if (song == null || song.IsMetadataFragment || song.IsOrphanResourceEntry)
                return null;
            token.ThrowIfCancellationRequested();
            if (String.IsNullOrWhiteSpace(song.ModRoot) || String.IsNullOrWhiteSpace(song.ContentRoot))
                return null;
            SongEditService.ValidatePathUnderRoot(song.ModRoot, Path.Combine(song.ContentRoot, "rom", "2d", "mod_spr_db.bin"));
            foreach (var kind in new[] { SongArtworkKind.Jacket, SongArtworkKind.Thumbnail, SongArtworkKind.Background })
            {
                token.ThrowIfCancellationRequested();
                if (scanned && !(kind switch
                {
                    SongArtworkKind.Jacket => song.JacketExists,
                    SongArtworkKind.Thumbnail => song.ThumbnailExists,
                    _ => song.BackgroundExists
                }))
                    continue;
                try
                {
                    prepare?.Invoke(kind);
                    var location = ResolveLocation(song, kind, PlaylistOnly, token);
                    if (location == null)
                        continue;
                    SongEditService.ValidatePathUnderRoot(location.OwnerContentRoot, location.ArchivePath);
                    using var archiveSource = OpenCoverArchive(location.ArchivePath);
                    using var archive = BinaryFile.Load<FarcArchive>(archiveSource, true);
                    // A merged in-game atlas can be much larger than one
                    // package. It is never taken from a downloaded preview.
                    var limit = !PlaylistOnly && IsThumbnailManagerPath(location.ArchivePath)
                        ? 320 * 1024 * 1024 : CoverLimit;
                    return ReadSpriteEntry(archive, location.InternalFileName, token,
                        stream => RenderCover(stream, location, song.PvId, kind, token), limit);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // A broken jacket must not suppress the thumbnail/background.
                }
            }
            return null;
        }

        // Read the selected texture rather than allocating every mip of every
        // atlas in a set. An automatic row preview only supports bounded classic
        // SPR/TXP records. The explicit full preview and editor use the library.
        private const int CoverLimit = 64 * 1024 * 1024;

        private static SpriteSetStructureSnapshot CoverStructure(MemoryStream stream)
        {
            ReadOnlySpan<byte> bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            if (bytes.Length < 32 || Integer(bytes, 0) != 0 || Integer(bytes, 12) is < 1 or > 16384)
                throw new InvalidDataException("无法读取此选歌图集。");
            var txp = bytes[Integer(bytes, 4)..];
            if (Integer(txp, 0) != 0x03505854 || Integer(txp, 4) is < 1 or > 4096)
                throw new InvalidDataException("无法读取此贴图集。");
            var levels = 0;
            for (var i = 0; i < Integer(txp, 4); i++)
            {
                var texture = txp[Integer(txp, 12 + i * 4)..];
                var count = Integer(texture, 4);
                if (count is < 1 or > 32 || (levels += count) > 32768)
                    throw new InvalidDataException("贴图层数超过预览范围。");
            }
            return ClassicStructure(bytes, txp);
        }

        private static SongArtworkPreview RenderCover(MemoryStream data, ArtworkLocation location, int pvId,
            SongArtworkKind kind, CancellationToken token)
        {
            var set = CoverStructure(data);
            var sprite = SelectSprite(set, location, pvId, kind);
            ValidateSprite(set, sprite);
            token.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
            var txp = bytes[Integer(bytes, 4)..];
            var index = (int)sprite.TextureIndex;
            var texture = txp[Integer(txp, 12 + index * 4)..];
            if (((Integer(texture, 8) >> 8) & 255) != 1)
                throw new InvalidDataException("不支持数组纹理。");
            var first = ReadLevel(texture, 0);
            var ycbcr = first.Format == TextureFormat.ATI2 && Integer(texture, 4) == 2;
            var levels = new SubTexture[1, ycbcr ? 2 : 1];
            levels[0, 0] = first;
            if (ycbcr)
            {
                var chroma = ReadLevel(texture, 1);
                if (chroma.Format != TextureFormat.ATI2)
                    throw new InvalidDataException("色度贴图的格式不正确。");
                levels[0, 1] = chroma;
            }
            token.ThrowIfCancellationRequested();
            using var atlas = DecodeTexture(new Texture(levels));
            token.ThrowIfCancellationRequested();
            atlas.RotateFlip(RotateFlipType.Rotate180FlipX);
            using var cropped = ResizeCover(atlas, GetSpriteRectangle(sprite, atlas.Width, atlas.Height));
            using var output = new MemoryStream();
            cropped.Save(output, ImageFormat.Png);
            var description = String.Equals("2d", location.SourceDescription, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(location.ArchivePath) : location.SourceDescription;
            return new SongArtworkPreview(kind, output.ToArray(), cropped.Width, cropped.Height,
                description, location.ArchivePath, false, description);

            static SubTexture ReadLevel(ReadOnlySpan<byte> texture, int level)
            {
                var source = texture[Integer(texture, 12 + level * 4)..];
                var width = Integer(source, 4);
                var height = Integer(source, 8);
                var format = (TextureFormat)Integer(source, 12);
                if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 8388608)
                    throw new InvalidDataException("贴图尺寸超出列表预览范围。");
                var sub = new SubTexture(width, height, format);
                if (sub.Data.Length > Integer(source, 20))
                    throw new InvalidDataException("贴图内容不完整。");
                source.Slice(24, sub.Data.Length).CopyTo(sub.Data);
                return sub;
            }
        }

        private static Bitmap ResizeCover(Bitmap source, Rectangle area)
        {
            var scale = Math.Min(1.0, Math.Min(224.0 / area.Width, 126.0 / area.Height));
            var image = new Bitmap(Math.Max(1, (int)Math.Round(area.Width * scale)),
                Math.Max(1, (int)Math.Round(area.Height * scale)), DrawingPixelFormat.Format32bppArgb);
            try
            {
                using var graphics = Graphics.FromImage(image);
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, new Rectangle(0, 0, image.Width, image.Height), area, GraphicsUnit.Pixel);
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private SongArtworkPreview LoadPreview(
            SongEntry song,
            SongArtworkKind kind,
            CancellationToken cancellationToken)
        {
            if (song == null)
                return SongArtworkPreview.Missing(kind, "没有选中歌曲。");

            cancellationToken.ThrowIfCancellationRequested();
            var location = ResolveLocation(song, kind, false, cancellationToken);
            if (location == null)
            {
                return SongArtworkPreview.Missing(
                    kind,
                    $"未在歌曲模组或其他已安装模组中找到 {GetKindDisplayName(kind)}。");
            }

            try
            {
                using var archiveSource = OpenArchiveSource(location.ArchivePath);
                using var archive = BinaryFile.Load<FarcArchive>(archiveSource, true);
                using var spriteSet = ReadSpriteSet(archive, location.InternalFileName, cancellationToken);
                using var textureSet = spriteSet.TextureSet;
                var sprite = SelectSprite(spriteSet, location, song.PvId, kind);
                ValidateSprite(spriteSet, sprite);

                cancellationToken.ThrowIfCancellationRequested();
                var texture = textureSet.Textures[(int)sprite.TextureIndex];
                using var atlas = DecodeTexture(texture);
                cancellationToken.ThrowIfCancellationRequested();
                atlas.RotateFlip(RotateFlipType.Rotate180FlipX);
                var rectangle = GetSpriteRectangle(sprite, atlas.Width, atlas.Height);
                using var cropped = atlas.Clone(rectangle, DrawingPixelFormat.Format32bppArgb);
                using var output = new MemoryStream();
                cropped.Save(output, ImageFormat.Png);

                var message = location.IndexMismatch
                    ? $"来源 {location.SourceDescription}。图片编号与索引位置不一致，已按名称匹配，仅供预览。"
                    : location.CanReplace
                    ? $"来源：{location.SourceDescription}"
                    : $"来源：{location.SourceDescription}。该图片由其他模组提供，只能预览。";
                return new SongArtworkPreview(
                    kind,
                    output.ToArray(),
                    cropped.Width,
                    cropped.Height,
                    location.SourceDescription,
                    location.ArchivePath,
                    location.CanReplace,
                    message);
            }
            catch (Exception exception) when (!(exception is OperationCanceledException))
            {
                return SongArtworkPreview.Missing(
                    kind,
                    $"{GetKindDisplayName(kind)}存在，但无法解析：{UserErrorMessage.From(exception)}");
            }
        }

        private PreparedReplacement PrepareReplacement(
            SongEntry song,
            SongArtworkKind kind,
            string imagePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = ResolveLocation(song, kind, true, cancellationToken);
            if (location == null)
            {
                throw new FileNotFoundException(
                    $"歌曲所属模组没有提供可编辑的 {GetKindDisplayName(kind)}。" +
                    "管理器不会改写其他模组或 Thumbnail Manager 的生成缓存。");
            }

            var originalHash = ComputeSha256(location.ArchivePath);
            using var archiveSource = OpenArchiveSource(location.ArchivePath);
            using var archive = BinaryFile.Load<FarcArchive>(archiveSource, true);
            using var spriteSet = ReadSpriteSet(archive, location.InternalFileName, cancellationToken);
            using var textureSet = spriteSet.TextureSet;
            var sprite = SelectSprite(spriteSet, location, song.PvId, kind);
            ValidateSprite(spriteSet, sprite);
            if (!location.CanReplace)
                throw new InvalidOperationException("图片来自共享缓存、外部模组或索引位置不符，仅供预览。");

            var textureIndex = (int)sprite.TextureIndex;
            var originalTexture = textureSet.Textures[textureIndex];
            using var atlas = DecodeTexture(originalTexture);
            atlas.RotateFlip(RotateFlipType.Rotate180FlipX);
            var rectangle = GetSpriteRectangle(sprite, atlas.Width, atlas.Height);
            var protectedRectangles = GetProtectedSpriteRectangles(
                spriteSet,
                sprite,
                textureIndex,
                rectangle,
                atlas.Width,
                atlas.Height);
            var storedRectangle = new Rectangle(
                rectangle.X,
                atlas.Height - rectangle.Bottom,
                rectangle.Width,
                rectangle.Height);
            var forkTexture = RequiresTextureFork(
                originalTexture,
                storedRectangle,
                protectedRectangles);

            using (var source = LoadInputBitmap(imagePath))
                DrawImageCover(atlas, source, rectangle);
            var compressionPadding = originalTexture.IsYCbCr
                ? 10
                : TextureFormatUtilities.IsBlockCompressed(originalTexture.Format) ? 4 : 0;
            ExtendSpriteEdges(atlas, rectangle, compressionPadding);

            atlas.RotateFlip(RotateFlipType.Rotate180FlipX);
            cancellationToken.ThrowIfCancellationRequested();
            var replacementTexture = EncodeTexture(
                atlas,
                originalTexture,
                storedRectangle,
                forkTexture ? Array.Empty<Rectangle>() : protectedRectangles,
                cancellationToken);
            replacementTexture.Name = originalTexture.Name;
            if (forkTexture)
            {
                replacementTexture.Id = GetUnusedTextureId(spriteSet);
                var replacementTextureIndex = (uint)spriteSet.TextureSet.Textures.Count;
                foreach (var candidate in spriteSet.Sprites.Where(candidate =>
                    candidate.TextureIndex == textureIndex))
                {
                    try
                    {
                        if (GetSpriteRectangle(candidate, atlas.Width, atlas.Height) == rectangle)
                            candidate.TextureIndex = replacementTextureIndex;
                    }
                    catch (InvalidDataException)
                    {
                    }
                }
                spriteSet.TextureSet.Textures.Add(replacementTexture);
            }
            else
            {
                replacementTexture.Id = originalTexture.Id;
                spriteSet.TextureSet.Textures[textureIndex] = replacementTexture;
            }

            using var spriteSetBytes = new MemoryStream();
            spriteSet.Save(spriteSetBytes, true);
            spriteSetBytes.Position = 0;
            archive.Add(location.InternalFileName, spriteSetBytes, true, ConflictPolicy.Replace);

            using var archiveBytes = new MemoryStream();
            archive.Save(archiveBytes, true);
            return new PreparedReplacement(location, originalHash, archiveBytes.ToArray());
        }

        private ArtworkLocation ResolveLocation(
            SongEntry song,
            SongArtworkKind kind,
            bool localOnly,
            CancellationToken cancellationToken)
        {
            var localDatabases = EnumerateSpriteDatabases(song.ContentRoot).ToArray();
            var localDatabaseMatched = false;
            foreach (var databasePath in localDatabases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var location = ResolveFromDatabase(
                    song,
                    kind,
                    databasePath,
                    true,
                    cancellationToken,
                    out var databaseMatched);
                localDatabaseMatched |= databaseMatched;
                if (location != null)
                    return location;
            }

            var fallback = localDatabaseMatched
                ? null
                : ResolveWithoutDatabase(song, kind, song.ContentRoot, true, cancellationToken);
            if (fallback != null || localOnly || String.IsNullOrWhiteSpace(modsFolder) || !Directory.Exists(modsFolder))
                return fallback;

            foreach (var indexedDatabase in GetGlobalDatabaseCandidates(song, kind))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (localDatabases.Any(local => PathsEqual(local, indexedDatabase.Path)))
                    continue;

                var location = ResolveFromDatabase(
                    song,
                    kind,
                    indexedDatabase.Path,
                    false,
                    cancellationToken,
                    indexedDatabase.Snapshot,
                    out _);
                if (location != null)
                    return location;
            }

            if (kind != SongArtworkKind.Thumbnail)
            {
                foreach (var looseArchive in GetGlobalLooseArchiveCandidates(song))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsPathUnder(song.ContentRoot, looseArchive.Path))
                        continue;
                    var location = ResolveWithoutDatabase(
                        song,
                        kind,
                        looseArchive.ContentRoot,
                        false,
                        cancellationToken);
                    if (location != null)
                        return location;
                }
            }
            return null;
        }

        private ArtworkLocation ResolveFromDatabase(
            SongEntry song,
            SongArtworkKind kind,
            string databasePath,
            bool isLocal,
            CancellationToken cancellationToken,
            out bool databaseMatched)
        {
            databaseMatched = false;
            SpriteDatabaseSnapshot database;
            try
            {
                database = ReadDatabase(databasePath);
            }
            catch
            {
                return null;
            }

            return ResolveFromDatabase(
                song,
                kind,
                databasePath,
                isLocal,
                cancellationToken,
                database,
                out databaseMatched);
        }

        private ArtworkLocation ResolveFromDatabase(
            SongEntry song,
            SongArtworkKind kind,
            string databasePath,
            bool isLocal,
            CancellationToken cancellationToken,
            SpriteDatabaseSnapshot database,
            out bool databaseMatched)
        {
            databaseMatched = false;

            var matches = FindDatabaseMatches(database, song, kind).ToArray();
            databaseMatched = matches.Length > 0;
            foreach (var match in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var twoDDirectory = Path.GetDirectoryName(databasePath);
                var archive = FindArchive(
                    twoDDirectory,
                    match.SetFileName,
                    song,
                    kind,
                    cancellationToken,
                    out var internalFileName);
                if (String.IsNullOrWhiteSpace(archive))
                    continue;

                var contentRoot = GetContentRootFromDatabase(databasePath);
                var canReplace = isLocal &&
                    IsPathUnder(song.ModRoot, contentRoot) &&
                    !IsThumbnailManagerPath(archive);
                return new ArtworkLocation(
                    kind,
                    archive,
                    internalFileName,
                    match.Index,
                    match.Name,
                    contentRoot,
                    GetProviderName(archive),
                    canReplace)
                {
                    // DML 0.0.16 loads non-base sets by the exact registered
                    // name. A file name alone does not establish a binding.
                    IndependentThumbnail = kind == SongArtworkKind.Thumbnail && match.SetId != 4527 &&
                        match.Name.Equals($"SPR_SEL_PVTMB_{song.PvId:D3}", StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(archive).StartsWith("spr_sel_pvtmb_", StringComparison.OrdinalIgnoreCase) &&
                        !IsThumbnailManagerPath(archive)
                };
            }
            return null;
        }

        private ArtworkLocation ResolveWithoutDatabase(
            SongEntry song,
            SongArtworkKind kind,
            string contentRoot,
            bool canReplace,
            CancellationToken cancellationToken)
        {
            var twoDDirectory = Path.Combine(contentRoot, "rom", "2d");
            if (!Directory.Exists(twoDDirectory))
                return null;

            var candidates = new List<string>();
            if (kind == SongArtworkKind.Thumbnail)
            {
                candidates.AddRange(GetThumbnailArchivePaths(twoDDirectory));
            }
            else
            {
                foreach (var rawId in GetRawIds(song))
                    candidates.Add(Path.Combine(twoDDirectory, $"spr_sel_pv{rawId}.farc"));
            }

            foreach (var archivePath in candidates
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var archive = ReadArchiveSnapshot(archivePath, cancellationToken);
                    foreach (var internalName in archive.FileNames.Where(IsSpriteSetFile))
                    {
                        if (!archive.TryGetSpriteSet(internalName, out var spriteSet))
                            continue;
                        var temporary = new ArtworkLocation(
                            kind,
                            archivePath,
                            internalName,
                            -1,
                            String.Empty,
                            contentRoot,
                            GetProviderName(archivePath),
                            canReplace && !IsThumbnailManagerPath(archivePath));
                        var sprite = SelectSprite(spriteSet, temporary, song.PvId, kind, false);
                        if (sprite != null)
                            return temporary;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
            return null;
        }

        private SpriteDatabaseSnapshot ReadDatabase(string path)
        {
            var file = new FileInfo(path);
            lock (cacheLock)
            {
                if (databaseCache.TryGetValue(path, out var cached) &&
                    cached.Length == file.Length &&
                    cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
                {
                    return cached.Snapshot;
                }
            }

            using var input = OpenArchiveSource(path);
            if (PlaylistOnly)
                ValidateCoverDatabase(input);
            using var database = BinaryFile.Load<SpriteDatabase>(input, true);
            var entries = database.SpriteSets
                .SelectMany(set => set.Sprites.Select(sprite => new SpriteDatabaseEntry(
                    sprite.Name,
                    set.FileName,
                    sprite.Index,
                    sprite.Id,
                    set.Id)))
                .ToArray();
            var snapshot = new SpriteDatabaseSnapshot(entries);
            lock (cacheLock)
            {
                databaseCache[path] = new DatabaseCacheEntry(
                    file.Length,
                    file.LastWriteTimeUtc,
                    snapshot);
            }
            return snapshot;
        }

        // Only classic, bounded song databases are consumed automatically
        // while inspecting a package. A missing/invalid DB still permits a
        // loose sprite whose internal name uniquely identifies the song.
        private static void ValidateCoverDatabase(FileStream input)
        {
            if (input.Length is < 16 or > 16777216)
                throw new InvalidDataException("选歌图集索引大小异常。");
            var bytes = new byte[input.Length];
            if (input.Read(bytes, 0, bytes.Length) != bytes.Length)
                throw new InvalidDataException("选歌图集索引不完整。");
            input.Position = 0;
            var sets = Integer(bytes, 0);
            var records = Integer(bytes, 8);
            if (sets is < 0 or > 4096 || records is < 0 or > 65536)
                throw new InvalidDataException("选歌图集索引条目过多。");
            var setTable = bytes.AsSpan(Integer(bytes, 4), sets * 16);
            var spriteTable = bytes.AsSpan(Integer(bytes, 12), records * 12);
            var total = 0;
            for (var i = 0; i < sets; i++)
            {
                ValidateName(Integer(setTable, i * 16 + 4));
                ValidateName(Integer(setTable, i * 16 + 8));
            }
            for (var i = 0; i < records; i++)
                ValidateName(Integer(spriteTable, i * 12 + 4));

            void ValidateName(int offset)
            {
                if (offset == 0)
                    return;
                var name = bytes.AsSpan(offset);
                var length = name[..Math.Min(name.Length, 1024)].IndexOf((byte)0);
                if (length < 0 || (total += length) > 8 * 1024 * 1024)
                    throw new InvalidDataException("选歌图集索引中的名称无效。");
            }
        }

        private static SpriteSet ReadSpriteSet(FarcArchive archive, string name, CancellationToken token) =>
            ReadSpriteEntry(archive, name, token, stream => BinaryFile.Load<SpriteSet>(stream));

        // The library's MemoryStream mode doubles capacity as it inflates a
        // file. A single merged thumbnail set may be hundreds of MB. FARC
        // already knows the uncompressed length, and SpriteSet fully loads
        // its own data, so we can release the scratch space immediately.
        private static T ReadSpriteEntry<T>(FarcArchive archive, string name, CancellationToken token,
            Func<MemoryStream, T> read, int maxSize = 1024 * 1024 * 1024)
        {
            token.ThrowIfCancellationRequested();
            using var entry = archive.Open(name, EntryStreamMode.OriginalStream);
            using var source = entry.Source;
            if (source.Length <= 0 || source.Length > maxSize)
                throw new InvalidDataException($"图片档内部文件为空或超过 {maxSize / (1024 * 1024)} MiB。");
            var length = (int)source.Length;
            var pooled = length <= 16 * 1024 * 1024;
            var buffer = pooled ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
            try
            {
                var offset = 0;
                while (offset < length)
                {
                    token.ThrowIfCancellationRequested();
                    // Read the underlying stream directly. The bundled
                    // EntryStream.Read ignores the destination offset.
                    var count = source.Read(buffer, offset, Math.Min(256 * 1024, length - offset));
                    if (count == 0)
                        throw new EndOfStreamException("图片档内部文件提前结束。");
                    offset += count;
                }
                token.ThrowIfCancellationRequested();
                using var data = new MemoryStream(buffer, 0, length, writable: false, publiclyVisible: true);
                return read(data);
            }
            finally
            {
                if (pooled)
                    ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private ArchiveStructureSnapshot ReadArchiveSnapshot(string path, CancellationToken token)
        {
            var file = new FileInfo(path);
            lock (cacheLock)
            {
                if (TryCachedStructure(path, file, out var cached))
                {
                    return cached.Snapshot;
                }
            }

            ArchiveStructureSnapshot snapshot;
            Interlocked.Increment(ref archiveSnapshotBuildCount);
            try
            {
                using var archiveSource = PlaylistOnly ? OpenCoverArchive(path) : OpenArchiveSource(path);
                using var archive = BinaryFile.Load<FarcArchive>(archiveSource, true);
                var fileNames = archive.FileNames.ToArray();
                var spriteSets = new Dictionary<string, SpriteSetStructureSnapshot>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var internalName in fileNames.Where(IsSpriteSetFile))
                {
                    try
                    {
                        spriteSets[internalName] = PlaylistOnly
                            ? ReadSpriteEntry(archive, internalName, token, CoverStructure, CoverLimit)
                            : ReadSpriteEntry(archive, internalName, token, ReadSpriteStructure);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    }
                }
                snapshot = new ArchiveStructureSnapshot(fileNames, spriteSets);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                snapshot = ArchiveStructureSnapshot.Empty;
            }

            lock (cacheLock)
            {
                archiveCache[path] = new ArchiveCacheEntry(file, snapshot);
            }
            return snapshot;
        }

        private ArchiveStructureSnapshot ReadArchiveHeaderSnapshot(string path)
        {
            var file = new FileInfo(path);
            lock (cacheLock)
            {
                if (TryCachedStructure(path, file, out var cached) ||
                    archiveHeaderCache.TryGetValue(path, out cached) && cached.Matches(file))
                {
                    return cached.Snapshot;
                }
            }

            ArchiveStructureSnapshot snapshot;
            try
            {
                using var archiveSource = PlaylistOnly ? OpenCoverArchive(path) : OpenArchiveSource(path);
                using var archive = BinaryFile.Load<FarcArchive>(archiveSource, true);
                snapshot = new ArchiveStructureSnapshot(
                    archive.FileNames.ToArray(),
                    new Dictionary<string, SpriteSetStructureSnapshot>(StringComparer.OrdinalIgnoreCase));
            }
            catch
            {
                snapshot = ArchiveStructureSnapshot.Empty;
            }

            lock (cacheLock)
            {
                archiveHeaderCache[path] = new ArchiveCacheEntry(file, snapshot);
            }
            return snapshot;
        }

        private IReadOnlyList<string> GetThumbnailArchivePaths(string twoDDirectory)
        {
            lock (cacheLock)
            {
                if (thumbnailArchivePathCache.TryGetValue(twoDDirectory, out var cached))
                    return cached;
            }

            string[] paths;
            try
            {
                paths = Directory
                    .EnumerateFiles(
                        twoDDirectory,
                        "spr_sel_pvtmb*.farc",
                        SearchOption.TopDirectoryOnly)
                    .ToArray();
            }
            catch
            {
                paths = Array.Empty<string>();
            }

            lock (cacheLock)
            {
                if (!thumbnailArchivePathCache.TryGetValue(twoDDirectory, out var cached))
                {
                    thumbnailArchivePathCache.Add(twoDDirectory, paths);
                    return paths;
                }
                return cached;
            }
        }

        private IReadOnlyList<string> GetGlobalDatabasePaths()
        {
            // Only the loader's active include roots contribute resources.
            // Recursing the entire Mods tree also picked up backups and unused variants.
            return mountedRoots.Value.SelectMany(EnumerateSpriteDatabases).ToArray();
        }

        private GlobalSpriteDatabaseIndex BuildGlobalDatabaseIndex()
        {
            Interlocked.Increment(ref globalDatabaseIndexBuildCount);
            var lookup = new Dictionary<ArtworkLookupKey, List<IndexedSpriteDatabase>>();
            var order = 0;
            foreach (var path in GetGlobalDatabasePaths())
            {
                SpriteDatabaseSnapshot snapshot;
                try
                {
                    snapshot = ReadDatabase(path);
                }
                catch
                {
                    order++;
                    continue;
                }

                var indexedDatabase = new IndexedSpriteDatabase(path, snapshot, order++);
                foreach (var key in snapshot.Keys)
                {
                    if (!lookup.TryGetValue(key, out var databases))
                    {
                        databases = new List<IndexedSpriteDatabase>();
                        lookup.Add(key, databases);
                    }
                    databases.Add(indexedDatabase);
                }
            }

            return new GlobalSpriteDatabaseIndex(lookup.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<IndexedSpriteDatabase>)pair.Value.ToArray()));
        }

        private GlobalLooseArchiveIndex BuildGlobalLooseArchiveIndex()
        {
            var lookup = new Dictionary<int, List<LooseArchiveLocation>>();
            foreach (var contentRoot in mountedRoots.Value)
            {
                var twoDDirectory = Path.Combine(contentRoot, "rom", "2d");
                if (!Directory.Exists(twoDDirectory))
                    continue;
                IEnumerable<string> archivePaths;
                try
                {
                    archivePaths = Directory
                        .EnumerateFiles(
                            twoDDirectory,
                            "spr_sel_pv*.farc",
                            SearchOption.TopDirectoryOnly)
                        .ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var archivePath in archivePaths)
                {
                    var stem = Path.GetFileNameWithoutExtension(archivePath);
                    const string prefix = "spr_sel_pv";
                    if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !Int32.TryParse(
                            stem.Substring(prefix.Length),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var pvId))
                    {
                        continue;
                    }
                    if (!lookup.TryGetValue(pvId, out var matches))
                    {
                        matches = new List<LooseArchiveLocation>();
                        lookup.Add(pvId, matches);
                    }
                    matches.Add(new LooseArchiveLocation(archivePath, contentRoot));
                }
            }
            return new GlobalLooseArchiveIndex(lookup.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<LooseArchiveLocation>)pair.Value.ToArray()));
        }

        private IReadOnlyList<LooseArchiveLocation> GetGlobalLooseArchiveCandidates(SongEntry song)
        {
            var expectedNames = new HashSet<string>(
                GetRawIds(song).Select(rawId => $"spr_sel_pv{rawId}.farc"),
                StringComparer.OrdinalIgnoreCase);
            return globalLooseArchiveIndex.Value
                .Get(song.PvId)
                .Where(location => expectedNames.Contains(Path.GetFileName(location.Path)))
                .ToArray();
        }

        private IReadOnlyList<IndexedSpriteDatabase> GetGlobalDatabaseCandidates(
            SongEntry song,
            SongArtworkKind kind)
        {
            var index = globalDatabaseIndex.Value;
            var numericIds = GetNumericLookupIds(song);
            if (numericIds.Count == 1)
                return index.Get(kind, numericIds[0]);

            var matches = new Dictionary<string, IndexedSpriteDatabase>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in numericIds)
            {
                foreach (var database in index.Get(kind, id))
                    matches.TryAdd(database.Path, database);
            }
            return matches.Values
                .OrderBy(database => database.Order)
                .ToArray();
        }

        private static IEnumerable<SpriteDatabaseEntry> FindDatabaseMatches(
            SpriteDatabaseSnapshot database,
            SongEntry song,
            SongArtworkKind kind)
        {
            var ids = GetRawIds(song);
            var expectedNames = new List<string>();
            foreach (var id in ids)
            {
                switch (kind)
                {
                    case SongArtworkKind.Thumbnail:
                        expectedNames.Add("SPR_SEL_PVTMB_" + id);
                        break;
                    case SongArtworkKind.Jacket:
                        expectedNames.Add($"SPR_SEL_PV{id}_SONG_JK{id}");
                        break;
                    case SongArtworkKind.Background:
                        expectedNames.Add($"SPR_SEL_PV{id}_SONG_BG{id}");
                        break;
                }
            }

            var indexedCandidates = GetNumericLookupIds(song)
                .SelectMany(id => database.Get(kind, id))
                .Distinct()
                .ToArray();
            var exact = indexedCandidates
                .Where(entry => expectedNames.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (exact.Length > 0)
                return exact;

            var marker = kind switch
            {
                SongArtworkKind.Thumbnail => "SPR_SEL_PVTMB_",
                SongArtworkKind.Jacket => "_SONG_JK",
                SongArtworkKind.Background => "_SONG_BG",
                _ => String.Empty
            };
            return database.Get(kind, song.PvId).Where(entry =>
                entry.Name.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0 &&
                TryGetTrailingId(entry.Name, out var id) &&
                id == song.PvId);
        }

        private static IReadOnlyList<int> GetNumericLookupIds(SongEntry song)
        {
            var ids = new List<int> { song.PvId };
            foreach (var rawId in GetRawIds(song))
            {
                if (Int32.TryParse(
                    rawId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var numericId) &&
                    !ids.Contains(numericId))
                {
                    ids.Add(numericId);
                }
            }
            return ids;
        }

        private static bool TryCreateArtworkLookupKey(
            SpriteDatabaseEntry entry,
            out ArtworkLookupKey key)
        {
            key = default;
            if (!TryGetTrailingId(entry.Name, out var pvId))
                return false;

            SongArtworkKind kind;
            if (entry.Name.IndexOf("SPR_SEL_PVTMB_", StringComparison.OrdinalIgnoreCase) >= 0)
                kind = SongArtworkKind.Thumbnail;
            else if (entry.Name.IndexOf("_SONG_JK", StringComparison.OrdinalIgnoreCase) >= 0)
                kind = SongArtworkKind.Jacket;
            else if (entry.Name.IndexOf("_SONG_BG", StringComparison.OrdinalIgnoreCase) >= 0)
                kind = SongArtworkKind.Background;
            else
                return false;

            key = new ArtworkLookupKey(kind, pvId);
            return true;
        }

        private string FindArchive(
            string twoDDirectory,
            string setFileName,
            SongEntry song,
            SongArtworkKind kind,
            CancellationToken cancellationToken,
            out string internalFileName)
        {
            internalFileName = null;
            if (String.IsNullOrWhiteSpace(twoDDirectory) || !Directory.Exists(twoDDirectory))
                return null;

            var normalizedSetName = Path.GetFileName(setFileName ?? String.Empty);
            if (normalizedSetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
            if (String.IsNullOrWhiteSpace(Path.GetExtension(normalizedSetName)))
                normalizedSetName += ".bin";
            var setStem = Path.GetFileNameWithoutExtension(normalizedSetName);
            var candidates = new List<string>
            {
                Path.Combine(twoDDirectory, setStem + ".farc")
            };
            if (kind == SongArtworkKind.Thumbnail)
            {
                candidates.AddRange(GetThumbnailArchivePaths(twoDDirectory));
            }
            else
            {
                foreach (var rawId in GetRawIds(song))
                    candidates.Add(Path.Combine(twoDDirectory, $"spr_sel_pv{rawId}.farc"));
            }

            foreach (var candidate in candidates
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var archive = ReadArchiveHeaderSnapshot(candidate);
                    var entry = archive.FileNames.FirstOrDefault(name =>
                        Path.GetFileName(name).Equals(normalizedSetName, StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                        continue;

                    internalFileName = entry;
                    return candidate;
                }
                catch
                {
                }
            }
            return null;
        }

        private static Sprite SelectSprite(SpriteSet set, ArtworkLocation location, int pvId, SongArtworkKind kind) =>
            SelectSprite(set.Sprites, s => s.Name, location, pvId, kind, true);

        private static SpriteStructureSnapshot SelectSprite(SpriteSetStructureSnapshot set, ArtworkLocation location,
            int pvId, SongArtworkKind kind, bool throwWhenMissing = true) =>
            SelectSprite(set.Sprites, s => s.Name, location, pvId, kind, throwWhenMissing);

        // Keep the probe and the full preview on exactly the same rules.
        private static T SelectSprite<T>(IReadOnlyList<T> sprites, Func<T, string> name, ArtworkLocation location,
            int pvId, SongArtworkKind kind, bool throwWhenMissing) where T : class
        {
            var index = location.SpriteIndex;
            var expected = location.SpriteName;
            bool indexed = index >= 0 || !String.IsNullOrWhiteSpace(expected);
            if (indexed && index >= 0 && index < sprites.Count)
            {
                var label = name(sprites[index]);
                if (IsCompatibleSpriteName(label, expected, pvId, kind) ||
                    IsTemplateSprite(label, location, pvId, kind))
                    return sprites[index];
            }

            // Some thumbnail databases were produced for an earlier atlas.
            // Accept a unique PV label in this same internal file for a
            // read-only preview. Never redirect writes to another slot.
            var matches = sprites.Where(sprite =>
            {
                var label = name(sprite);
                if (String.IsNullOrWhiteSpace(label))
                    return false;
                if (!String.IsNullOrWhiteSpace(expected) && label.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (indexed && kind != SongArtworkKind.Thumbnail)
                    return false;
                if (!TryGetTrailingId(label, out var actual) || actual != pvId)
                    return false;
                return kind switch
                {
                    SongArtworkKind.Thumbnail => IsThumbnailLabel(label),
                    SongArtworkKind.Jacket => label.Contains("SONG_JK", StringComparison.OrdinalIgnoreCase),
                    SongArtworkKind.Background => label.Contains("SONG_BG", StringComparison.OrdinalIgnoreCase),
                    _ => false
                };
            }).Take(2).ToArray();
            if (matches.Length == 1)
            {
                location.IndexMismatch = indexed;
                return matches[0];
            }
            if (!throwWhenMissing)
                return null;
            throw new InvalidDataException($"SpriteSet 中找不到能唯一对应 PV {pvId} 的{GetKindDisplayName(kind)}。");
        }

        private static bool IsThumbnailLabel(string label)
        {
            const string prefix = "SPR_SEL_PVTMB_";
            return label.All(Char.IsDigit) || label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                label[prefix.Length..].All(Char.IsDigit);
        }

        private static bool IsTemplateSprite(string label, ArtworkLocation location, int pvId, SongArtworkKind kind)
        {
            // Template sets often retain SONG_JK001 / SONG_BG001. Require
            // the exact per-song set, database identity, kind and slot.
            if (kind == SongArtworkKind.Thumbnail || String.IsNullOrWhiteSpace(label))
                return false;
            var marker = kind == SongArtworkKind.Jacket ? "SONG_JK" : "SONG_BG";
            if (!label.Equals(marker + "001", StringComparison.OrdinalIgnoreCase))
                return false;
            var stem = Path.GetFileNameWithoutExtension(location.InternalFileName);
            const string prefix = "spr_sel_pv";
            if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !Int32.TryParse(stem[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id != pvId)
                return false;
            var raw = stem[prefix.Length..];
            return location.SpriteName.Equals($"SPR_SEL_PV{raw}_{marker}{raw}", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCompatibleSpriteName(
            string actualName,
            string expectedName,
            int pvId,
            SongArtworkKind kind)
        {
            if (String.IsNullOrWhiteSpace(actualName))
                return true;
            if (!String.IsNullOrWhiteSpace(expectedName) &&
                actualName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!TryGetTrailingId(actualName, out var id) || id != pvId)
                return false;
            return kind switch
            {
                SongArtworkKind.Thumbnail => IsThumbnailLabel(actualName),
                SongArtworkKind.Jacket => actualName.IndexOf(
                    "SONG_JK", StringComparison.OrdinalIgnoreCase) >= 0,
                SongArtworkKind.Background => actualName.IndexOf(
                    "SONG_BG", StringComparison.OrdinalIgnoreCase) >= 0,
                _ => false
            };
        }

        private static void ValidateSprite(SpriteSet spriteSet, Sprite sprite)
        {
            if (sprite == null)
                throw new InvalidDataException("目标 Sprite 不存在。");
            if (sprite.TextureIndex >= spriteSet.TextureSet.Textures.Count)
                throw new InvalidDataException("目标 Sprite 指向了不存在的纹理。");
            if (sprite.Width <= 0 || sprite.Height <= 0)
                throw new InvalidDataException("目标 Sprite 的尺寸无效。");
        }

        private static void ValidateSprite(
            SpriteSetStructureSnapshot spriteSet,
            SpriteStructureSnapshot sprite)
        {
            if (sprite == null)
                throw new InvalidDataException("目标 Sprite 不存在。");
            if (sprite.TextureIndex >= spriteSet.Textures.Count)
                throw new InvalidDataException("目标 Sprite 指向了不存在的纹理。");
            if (sprite.Width <= 0 || sprite.Height <= 0)
                throw new InvalidDataException("目标 Sprite 的尺寸无效。");
            var texture = spriteSet.Textures[(int)sprite.TextureIndex];
            GetSpriteRectangle(sprite, texture.Width, texture.Height);
        }

        private static Rectangle GetSpriteRectangle(Sprite sprite, int atlasWidth, int atlasHeight)
        {
            var left = (int)Math.Floor(sprite.X);
            var top = (int)Math.Floor(sprite.Y);
            var right = (int)Math.Ceiling(sprite.X + sprite.Width);
            var bottom = (int)Math.Ceiling(sprite.Y + sprite.Height);
            if (left < 0 || top < 0 || right > atlasWidth || bottom > atlasHeight || right <= left || bottom <= top)
                throw new InvalidDataException("目标 Sprite 超出了纹理边界。");
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static Rectangle GetSpriteRectangle(
            SpriteStructureSnapshot sprite,
            int atlasWidth,
            int atlasHeight)
        {
            var left = (int)Math.Floor(sprite.X);
            var top = (int)Math.Floor(sprite.Y);
            var right = (int)Math.Ceiling(sprite.X + sprite.Width);
            var bottom = (int)Math.Ceiling(sprite.Y + sprite.Height);
            if (left < 0 || top < 0 || right > atlasWidth || bottom > atlasHeight || right <= left || bottom <= top)
                throw new InvalidDataException("目标 Sprite 超出了纹理边界。");
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static IReadOnlyList<Rectangle> GetProtectedSpriteRectangles(
            SpriteSet spriteSet,
            Sprite selectedSprite,
            int textureIndex,
            Rectangle selectedRectangle,
            int atlasWidth,
            int atlasHeight)
        {
            var protectedRectangles = new List<Rectangle>();
            foreach (var sprite in spriteSet.Sprites)
            {
                if (ReferenceEquals(sprite, selectedSprite) ||
                    sprite.TextureIndex != textureIndex ||
                    sprite.Width <= 0 ||
                    sprite.Height <= 0)
                {
                    continue;
                }

                Rectangle logicalRectangle;
                try
                {
                    logicalRectangle = GetSpriteRectangle(sprite, atlasWidth, atlasHeight);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                if (logicalRectangle == selectedRectangle)
                    continue;

                protectedRectangles.Add(new Rectangle(
                    logicalRectangle.X,
                    atlasHeight - logicalRectangle.Bottom,
                    logicalRectangle.Width,
                    logicalRectangle.Height));
            }
            return protectedRectangles;
        }

        private static uint GetUnusedTextureId(SpriteSet spriteSet)
        {
            var usedIds = new HashSet<uint>(spriteSet.TextureSet.Textures.Select(texture => texture.Id));
            for (uint candidate = 0; candidate < UInt32.MaxValue; candidate++)
            {
                if (!usedIds.Contains(candidate))
                    return candidate;
            }
            throw new InvalidDataException("SpriteSet 中没有可用的纹理 ID。");
        }

        private static bool RequiresTextureFork(
            Texture texture,
            Rectangle replacementRectangle,
            IReadOnlyList<Rectangle> protectedRectangles)
        {
            if (protectedRectangles.Count == 0)
                return false;
            if (!TextureFormatUtilities.IsBlockCompressed(texture.Format))
                return protectedRectangles.Any(replacementRectangle.IntersectsWith);

            if (texture.IsYCbCr)
            {
                if (HasSharedCompressedBlock(
                    texture[0, 0],
                    replacementRectangle,
                    protectedRectangles))
                {
                    return true;
                }

                var chroma = texture[0, 1];
                var blocksWide = (chroma.Width + 3) / 4;
                var blocksHigh = (chroma.Height + 3) / 4;
                for (var blockY = 0; blockY < blocksHigh; blockY++)
                {
                    var y = blockY * 4;
                    var height = Math.Min(4, chroma.Height - y);
                    for (var blockX = 0; blockX < blocksWide; blockX++)
                    {
                        var x = blockX * 4;
                        var width = Math.Min(4, chroma.Width - x);
                        var horizontalInfluence = GetSampleInfluence(
                            x,
                            width,
                            chroma.Width,
                            texture.Width);
                        var verticalInfluence = GetSampleInfluence(
                            y,
                            height,
                            chroma.Height,
                            texture.Height);
                        var influence = new Rectangle(
                            horizontalInfluence.Start,
                            verticalInfluence.Start,
                            horizontalInfluence.Length,
                            verticalInfluence.Length);
                        if (influence.IntersectsWith(replacementRectangle) &&
                            protectedRectangles.Any(influence.IntersectsWith))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            for (var level = 0; level < texture.MipMapCount; level++)
            {
                var subTexture = texture[0, level];
                var target = ScaleRectangleToCoverage(
                    replacementRectangle,
                    texture.Width,
                    texture.Height,
                    subTexture.Width,
                    subTexture.Height);
                var neighbors = protectedRectangles
                    .Select(rectangle => ScaleRectangleToCoverage(
                        rectangle,
                        texture.Width,
                        texture.Height,
                        subTexture.Width,
                        subTexture.Height))
                    .ToArray();
                if (HasSharedCompressedBlock(subTexture, target, neighbors))
                    return true;
            }
            return false;
        }

        private static bool HasSharedCompressedBlock(
            SubTexture texture,
            Rectangle replacementRectangle,
            IReadOnlyList<Rectangle> protectedRectangles)
        {
            var blocksWide = (texture.Width + 3) / 4;
            var blocksHigh = (texture.Height + 3) / 4;
            for (var blockY = 0; blockY < blocksHigh; blockY++)
            {
                var y = blockY * 4;
                var height = Math.Min(4, texture.Height - y);
                for (var blockX = 0; blockX < blocksWide; blockX++)
                {
                    var x = blockX * 4;
                    var width = Math.Min(4, texture.Width - x);
                    var block = new Rectangle(x, y, width, height);
                    if (block.IntersectsWith(replacementRectangle) &&
                        protectedRectangles.Any(block.IntersectsWith))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static Bitmap DecodeTexture(Texture texture)
        {
            if (texture.ArraySize != 1)
                throw new NotSupportedException("暂不支持数组纹理。");

            var subTexture = texture[0, 0];
            var rgba = texture.IsYCbCr
                ? DecodeYCbCr(texture)
                : DecodeRgba(subTexture);
            var bitmap = new Bitmap(subTexture.Width, subTexture.Height, DrawingPixelFormat.Format32bppArgb);
            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[bitmap.Width * 4];
                for (var y = 0; y < bitmap.Height; y++)
                {
                    for (var x = 0; x < bitmap.Width; x++)
                    {
                        var source = (y * bitmap.Width + x) * 4;
                        var target = x * 4;
                        row[target] = rgba[source + 2];
                        row[target + 1] = rgba[source + 1];
                        row[target + 2] = rgba[source];
                        row[target + 3] = rgba[source + 3];
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            return bitmap;
        }

        private static byte[] DecodeRgba(SubTexture texture)
        {
            var pixelCount = checked(texture.Width * texture.Height);
            if (TextureFormatUtilities.IsBlockCompressed(texture.Format))
            {
                if (texture.Format == TextureFormat.BC6H)
                    throw new NotSupportedException("BC6H HDR Sprite 不能作为歌曲图片编辑。");
                var decoder = new BcDecoder();
                var colors = decoder.DecodeRaw(
                    texture.Data,
                    texture.Width,
                    texture.Height,
                    ToCompressionFormat(texture.Format));
                var rgba = new byte[pixelCount * 4];
                for (var index = 0; index < colors.Length; index++)
                {
                    var target = index * 4;
                    rgba[target] = colors[index].r;
                    rgba[target + 1] = colors[index].g;
                    rgba[target + 2] = texture.Format == TextureFormat.ATI2 ? (byte)255 : colors[index].b;
                    rgba[target + 3] = colors[index].a;
                }
                return rgba;
            }

            var output = new byte[pixelCount * 4];
            for (var index = 0; index < pixelCount; index++)
            {
                var target = index * 4;
                switch (texture.Format)
                {
                    case TextureFormat.A8:
                        output[target] = output[target + 1] = output[target + 2] = 255;
                        output[target + 3] = texture.Data[index];
                        break;
                    case TextureFormat.L8:
                        output[target] = output[target + 1] = output[target + 2] = texture.Data[index];
                        output[target + 3] = 255;
                        break;
                    case TextureFormat.RGB8:
                        CopyRgb(texture.Data, index * 3, output, target, false);
                        break;
                    case TextureFormat.RGBA8:
                        Buffer.BlockCopy(texture.Data, index * 4, output, target, 4);
                        break;
                    case TextureFormat.RGB5:
                        Decode16(texture.Data, index * 2, output, target, TextureFormat.RGB5);
                        break;
                    case TextureFormat.RGB5A1:
                        Decode16(texture.Data, index * 2, output, target, TextureFormat.RGB5A1);
                        break;
                    case TextureFormat.RGBA4:
                        Decode16(texture.Data, index * 2, output, target, TextureFormat.RGBA4);
                        break;
                    case TextureFormat.L8A8:
                        output[target] = output[target + 1] = output[target + 2] = texture.Data[index * 2];
                        output[target + 3] = texture.Data[index * 2 + 1];
                        break;
                    default:
                        throw new NotSupportedException($"不支持纹理格式 {texture.Format}。");
                }
            }
            return output;
        }

        private static byte[] DecodeYCbCr(Texture texture)
        {
            var luminance = texture[0, 0];
            var chroma = texture[0, 1];
            var decoder = new BcDecoder();
            var luminanceColors = decoder.DecodeRaw(
                luminance.Data,
                luminance.Width,
                luminance.Height,
                CompressionFormat.Bc5);
            var chromaColors = decoder.DecodeRaw(
                chroma.Data,
                chroma.Width,
                chroma.Height,
                CompressionFormat.Bc5);
            var output = new byte[luminance.Width * luminance.Height * 4];
            for (var y = 0; y < luminance.Height; y++)
            {
                for (var x = 0; x < luminance.Width; x++)
                {
                    var luminanceColor = luminanceColors[y * luminance.Width + x];
                    SampleChroma(chromaColors, chroma.Width, chroma.Height, x, y,
                        luminance.Width, luminance.Height, out var encodedCb, out var encodedCr);

                    var valueY = luminanceColor.r / 255f;
                    var valueCb = encodedCb * 1.003922f - 0.503929f;
                    var valueCr = encodedCr * 1.003922f - 0.503929f;
                    var target = (y * luminance.Width + x) * 4;
                    output[target] = ClampToByte(valueY + 1.5748f * valueCr);
                    output[target + 1] = ClampToByte(valueY - 0.1873f * valueCb - 0.4681f * valueCr);
                    output[target + 2] = ClampToByte(valueY + 1.8556f * valueCb);
                    output[target + 3] = luminanceColor.g;
                }
            }
            return output;
        }

        private static Texture EncodeTexture(
            Bitmap bitmap,
            Texture original,
            Rectangle replacementRectangle,
            IReadOnlyList<Rectangle> protectedRectangles,
            CancellationToken cancellationToken)
        {
            if (original.ArraySize != 1)
                throw new NotSupportedException("不能重编码此纹理布局。");
            if (original.IsYCbCr)
                return EncodeYCbCrTexture(
                    bitmap,
                    original,
                    replacementRectangle,
                    protectedRectangles,
                    cancellationToken);
            if (original.Format == TextureFormat.BC6H)
                throw new NotSupportedException("不能重编码 BC6H HDR Sprite。");

            var subTextures = new SubTexture[1, original.MipMapCount];
            var baseLevelChanged = false;
            for (var level = 0; level < original.MipMapCount; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var originalSubTexture = original[0, level];
                var width = originalSubTexture.Width;
                var height = originalSubTexture.Height;
                using var mip = ResizeBitmap(bitmap, width, height);
                var encoded = EncodeBitmap(mip, original.Format);
                var subTexture = CloneSubTexture(originalSubTexture);
                if (encoded.Length != subTexture.Data.Length)
                {
                    throw new InvalidDataException(
                        $"纹理编码大小不匹配：预期 {subTexture.Data.Length}，实际 {encoded.Length}。");
                }

                var mipRectangle = ScaleRectangleToCoverage(
                    replacementRectangle,
                    bitmap.Width,
                    bitmap.Height,
                    width,
                    height);
                var mipProtectedRectangles = protectedRectangles
                    .Select(rectangle => ScaleRectangleToCoverage(
                        rectangle,
                        bitmap.Width,
                        bitmap.Height,
                        width,
                        height))
                    .ToArray();
                var changedUnits = MergeEncodedRegion(
                    subTexture,
                    encoded,
                    mipRectangle,
                    mipProtectedRectangles);
                if (level == 0)
                    baseLevelChanged = changedUnits > 0;
                subTextures[0, level] = subTexture;
            }

            if (!baseLevelChanged)
            {
                throw new InvalidDataException(
                    "目标 Sprite 与邻图共享全部可用的纹理块，无法在不改动邻图的前提下替换。");
            }
            return new Texture(subTextures);
        }

        private static Texture EncodeYCbCrTexture(
            Bitmap bitmap,
            Texture original,
            Rectangle replacementRectangle,
            IReadOnlyList<Rectangle> protectedRectangles,
            CancellationToken cancellationToken)
        {
            if (original.MipMapCount != 2)
                throw new NotSupportedException("不能重编码此 YCbCr 纹理布局。");

            cancellationToken.ThrowIfCancellationRequested();
            var bgra = GetBgraBytes(bitmap);
            var fullWidth = bitmap.Width;
            var fullHeight = bitmap.Height;
            var chromaWidth = Math.Max(1, fullWidth >> 1);
            var chromaHeight = Math.Max(1, fullHeight >> 1);
            var luminancePixels = new byte[fullWidth * fullHeight * 4];
            var fullChroma = new float[fullWidth * fullHeight * 2];

            for (var index = 0; index < fullWidth * fullHeight; index++)
            {
                var source = index * 4;
                var blue = bgra[source] / 255f;
                var green = bgra[source + 1] / 255f;
                var red = bgra[source + 2] / 255f;
                var alpha = bgra[source + 3];
                var valueY = red * 0.212593317f + green * 0.715214610f + blue * 0.0721921176f;
                var valueCb = (red * -0.114568502f + green * -0.385435730f + blue * 0.5000042320f + 0.503929f) / 1.003922f;
                var valueCr = (red * 0.500004232f + green * -0.454162151f + blue * -0.0458420813f + 0.503929f) / 1.003922f;

                luminancePixels[source] = ClampToByte(valueY);
                luminancePixels[source + 1] = alpha;
                luminancePixels[source + 2] = 0;
                luminancePixels[source + 3] = 255;
                fullChroma[index * 2] = Math.Clamp(valueCb, 0f, 1f);
                fullChroma[index * 2 + 1] = Math.Clamp(valueCr, 0f, 1f);
            }

            var chromaPixels = new byte[chromaWidth * chromaHeight * 4];
            for (var y = 0; y < chromaHeight; y++)
            {
                for (var x = 0; x < chromaWidth; x++)
                {
                    var startX = x * fullWidth / chromaWidth;
                    var endX = Math.Max(startX + 1, (x + 1) * fullWidth / chromaWidth);
                    var startY = y * fullHeight / chromaHeight;
                    var endY = Math.Max(startY + 1, (y + 1) * fullHeight / chromaHeight);
                    var cb = 0f;
                    var cr = 0f;
                    var count = 0;
                    for (var sourceY = startY; sourceY < endY && sourceY < fullHeight; sourceY++)
                    {
                        for (var sourceX = startX; sourceX < endX && sourceX < fullWidth; sourceX++)
                        {
                            var source = (sourceY * fullWidth + sourceX) * 2;
                            cb += fullChroma[source];
                            cr += fullChroma[source + 1];
                            count++;
                        }
                    }

                    var target = (y * chromaWidth + x) * 4;
                    chromaPixels[target] = ClampToByte(cb / Math.Max(1, count));
                    chromaPixels[target + 1] = ClampToByte(cr / Math.Max(1, count));
                    chromaPixels[target + 2] = 0;
                    chromaPixels[target + 3] = 255;
                }
            }

            var encoder = new BcEncoder(CompressionFormat.Bc5);
            encoder.OutputOptions.GenerateMipMaps = false;
            encoder.OutputOptions.Quality = CompressionQuality.Balanced;
            var luminanceData = encoder.EncodeToRawBytes(
                luminancePixels,
                fullWidth,
                fullHeight,
                BcnPixelFormat.Rgba32)[0];
            var chromaData = encoder.EncodeToRawBytes(
                chromaPixels,
                chromaWidth,
                chromaHeight,
                BcnPixelFormat.Rgba32)[0];

            var luminance = CloneSubTexture(original[0, 0]);
            var chroma = CloneSubTexture(original[0, 1]);
            if (luminance.Width != fullWidth || luminance.Height != fullHeight ||
                chroma.Width != chromaWidth || chroma.Height != chromaHeight ||
                luminanceData.Length != luminance.Data.Length ||
                chromaData.Length != chroma.Data.Length)
            {
                throw new InvalidDataException("YCbCr 纹理编码大小不匹配。");
            }

            var changedLuminanceBlocks = MergeCompressedBlocks(
                luminance,
                luminanceData,
                (x, y, width, height) =>
                {
                    var block = new Rectangle(x, y, width, height);
                    return block.IntersectsWith(replacementRectangle) &&
                        !protectedRectangles.Any(block.IntersectsWith);
                });
            var changedChromaBlocks = MergeCompressedBlocks(
                chroma,
                chromaData,
                (x, y, width, height) =>
                {
                    var horizontalInfluence = GetSampleInfluence(
                        x,
                        width,
                        chromaWidth,
                        fullWidth);
                    var verticalInfluence = GetSampleInfluence(
                        y,
                        height,
                        chromaHeight,
                        fullHeight);
                    var influence = new Rectangle(
                        horizontalInfluence.Start,
                        verticalInfluence.Start,
                        horizontalInfluence.Length,
                        verticalInfluence.Length);
                    return influence.IntersectsWith(replacementRectangle) &&
                        !protectedRectangles.Any(influence.IntersectsWith);
                });

            if (changedLuminanceBlocks == 0 || changedChromaBlocks == 0)
            {
                throw new InvalidDataException(
                    "目标 Sprite 与邻图共享全部可用的 YCbCr 压缩块，无法在不改动邻图的前提下替换。");
            }

            var subTextures = new SubTexture[1, 2];
            subTextures[0, 0] = luminance;
            subTextures[0, 1] = chroma;
            return new Texture(subTextures);
        }

        private static SubTexture CloneSubTexture(SubTexture source)
        {
            var clone = new SubTexture(source.Width, source.Height, source.Format);
            if (clone.Data.Length != source.Data.Length)
                throw new InvalidDataException("原始纹理数据大小无效。");
            Buffer.BlockCopy(source.Data, 0, clone.Data, 0, source.Data.Length);
            return clone;
        }

        private static Rectangle ScaleRectangleToCoverage(
            Rectangle rectangle,
            int sourceWidth,
            int sourceHeight,
            int targetWidth,
            int targetHeight)
        {
            var left = (int)((long)rectangle.Left * targetWidth / sourceWidth);
            var top = (int)((long)rectangle.Top * targetHeight / sourceHeight);
            var right = DivideRoundUp((long)rectangle.Right * targetWidth, sourceWidth);
            var bottom = DivideRoundUp((long)rectangle.Bottom * targetHeight, sourceHeight);
            left = Math.Clamp(left, 0, targetWidth);
            top = Math.Clamp(top, 0, targetHeight);
            right = Math.Clamp(right, left, targetWidth);
            bottom = Math.Clamp(bottom, top, targetHeight);
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static int DivideRoundUp(long value, int divisor)
        {
            return (int)((value + divisor - 1) / divisor);
        }

        private static int MergeEncodedRegion(
            SubTexture target,
            byte[] encoded,
            Rectangle replacementRectangle,
            IReadOnlyList<Rectangle> protectedRectangles)
        {
            if (replacementRectangle.Width <= 0 || replacementRectangle.Height <= 0)
                return 0;
            if (TextureFormatUtilities.IsBlockCompressed(target.Format))
            {
                return MergeCompressedBlocks(
                    target,
                    encoded,
                    (x, y, width, height) =>
                    {
                        var block = new Rectangle(x, y, width, height);
                        return block.IntersectsWith(replacementRectangle) &&
                            !protectedRectangles.Any(block.IntersectsWith);
                    });
            }

            var bytesPerPixel = TextureFormatUtilities.CalculateDataSize(1, 1, target.Format);
            var changed = 0;
            for (var y = replacementRectangle.Top; y < replacementRectangle.Bottom; y++)
            {
                for (var x = replacementRectangle.Left; x < replacementRectangle.Right; x++)
                {
                    if (protectedRectangles.Any(rectangle => rectangle.Contains(x, y)))
                        continue;
                    var offset = (y * target.Width + x) * bytesPerPixel;
                    Buffer.BlockCopy(encoded, offset, target.Data, offset, bytesPerPixel);
                    changed++;
                }
            }
            return changed;
        }

        private static int MergeCompressedBlocks(
            SubTexture target,
            byte[] encoded,
            Func<int, int, int, int, bool> shouldReplace)
        {
            if (!TextureFormatUtilities.IsBlockCompressed(target.Format))
                throw new ArgumentException("目标纹理不是块压缩格式。", nameof(target));
            if (encoded.Length != target.Data.Length)
                throw new InvalidDataException("压缩纹理编码大小不匹配。");

            var encoder = new BcEncoder(ToCompressionFormat(target.Format));
            var blockSize = encoder.GetBlockSize();
            var blocksWide = (target.Width + 3) / 4;
            var blocksHigh = (target.Height + 3) / 4;
            var changed = 0;
            for (var blockY = 0; blockY < blocksHigh; blockY++)
            {
                var y = blockY * 4;
                var height = Math.Min(4, target.Height - y);
                for (var blockX = 0; blockX < blocksWide; blockX++)
                {
                    var x = blockX * 4;
                    var width = Math.Min(4, target.Width - x);
                    if (!shouldReplace(x, y, width, height))
                        continue;

                    var offset = (blockY * blocksWide + blockX) * blockSize;
                    Buffer.BlockCopy(encoded, offset, target.Data, offset, blockSize);
                    changed++;
                }
            }
            return changed;
        }

        private static (int Start, int Length) GetSampleInfluence(
            int sampleStart,
            int sampleLength,
            int sampleCount,
            int targetCount)
        {
            var sampleEnd = sampleStart + sampleLength;
            var firstAffected = targetCount;
            var lastAffected = -1;
            for (var target = 0; target < targetCount; target++)
            {
                var source = (target + 0.5f) * sampleCount / targetCount - 0.5f;
                var firstSample = Math.Clamp((int)Math.Floor(source), 0, sampleCount - 1);
                var secondSample = Math.Min(sampleCount - 1, firstSample + 1);
                if ((firstSample >= sampleStart && firstSample < sampleEnd) ||
                    (secondSample >= sampleStart && secondSample < sampleEnd))
                {
                    firstAffected = Math.Min(firstAffected, target);
                    lastAffected = target;
                }
            }

            return lastAffected < firstAffected
                ? (0, 0)
                : (firstAffected, lastAffected - firstAffected + 1);
        }

        private static byte[] EncodeBitmap(Bitmap bitmap, TextureFormat format)
        {
            var bgra = GetBgraBytes(bitmap);
            if (TextureFormatUtilities.IsBlockCompressed(format))
            {
                var encoder = new BcEncoder(ToCompressionFormat(format));
                encoder.OutputOptions.GenerateMipMaps = false;
                encoder.OutputOptions.Quality = CompressionQuality.Balanced;
                return encoder.EncodeToRawBytes(
                    bgra,
                    bitmap.Width,
                    bitmap.Height,
                    BcnPixelFormat.Bgra32)[0];
            }

            var pixelCount = bitmap.Width * bitmap.Height;
            var bytesPerPixel = TextureFormatUtilities.CalculateDataSize(1, 1, format);
            var output = new byte[TextureFormatUtilities.CalculateDataSize(bitmap.Width, bitmap.Height, format)];
            for (var index = 0; index < pixelCount; index++)
            {
                var source = index * 4;
                var b = bgra[source];
                var g = bgra[source + 1];
                var r = bgra[source + 2];
                var a = bgra[source + 3];
                var target = index * bytesPerPixel;
                switch (format)
                {
                    case TextureFormat.A8:
                        output[target] = a;
                        break;
                    case TextureFormat.L8:
                        output[target] = ToLuminance(r, g, b);
                        break;
                    case TextureFormat.RGB8:
                        output[target] = r;
                        output[target + 1] = g;
                        output[target + 2] = b;
                        break;
                    case TextureFormat.RGBA8:
                        output[target] = r;
                        output[target + 1] = g;
                        output[target + 2] = b;
                        output[target + 3] = a;
                        break;
                    case TextureFormat.RGB5:
                        WriteUInt16(output, target, (ushort)((r >> 3) | ((g >> 2) << 5) | ((b >> 3) << 11)));
                        break;
                    case TextureFormat.RGB5A1:
                        WriteUInt16(output, target, (ushort)((r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10) | ((a >= 128 ? 1 : 0) << 15)));
                        break;
                    case TextureFormat.RGBA4:
                        WriteUInt16(output, target, (ushort)((r >> 4) | ((g >> 4) << 4) | ((b >> 4) << 8) | ((a >> 4) << 12)));
                        break;
                    case TextureFormat.L8A8:
                        output[target] = ToLuminance(r, g, b);
                        output[target + 1] = a;
                        break;
                    default:
                        throw new NotSupportedException($"不支持纹理格式 {format}。");
                }
            }
            return output;
        }

        private static Bitmap LoadInputBitmap(string path)
        {
            using var image = Image.FromFile(path);
            var bitmap = new Bitmap(image.Width, image.Height, DrawingPixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImage(image, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
            return bitmap;
        }

        private static void DrawImageCover(Bitmap destination, Bitmap source, Rectangle target)
        {
            var targetAspect = target.Width / (float)target.Height;
            var sourceAspect = source.Width / (float)source.Height;
            RectangleF sourceRectangle;
            if (sourceAspect > targetAspect)
            {
                var width = source.Height * targetAspect;
                sourceRectangle = new RectangleF((source.Width - width) / 2f, 0, width, source.Height);
            }
            else
            {
                var height = source.Width / targetAspect;
                sourceRectangle = new RectangleF(0, (source.Height - height) / 2f, source.Width, height);
            }

            using var graphics = Graphics.FromImage(destination);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            using var imageAttributes = new ImageAttributes();
            imageAttributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(
                source,
                target,
                sourceRectangle.X,
                sourceRectangle.Y,
                sourceRectangle.Width,
                sourceRectangle.Height,
                GraphicsUnit.Pixel,
                imageAttributes);
        }

        private static void ExtendSpriteEdges(Bitmap bitmap, Rectangle target, int padding)
        {
            if (padding <= 0)
                return;

            var expanded = Rectangle.Intersect(
                new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                Rectangle.FromLTRB(
                    target.Left - padding,
                    target.Top - padding,
                    target.Right + padding,
                    target.Bottom + padding));
            var pixels = GetBgraBytes(bitmap);
            var original = (byte[])pixels.Clone();
            for (var y = expanded.Top; y < expanded.Bottom; y++)
            {
                for (var x = expanded.Left; x < expanded.Right; x++)
                {
                    if (target.Contains(x, y))
                        continue;
                    var sourceX = Math.Clamp(x, target.Left, target.Right - 1);
                    var sourceY = Math.Clamp(y, target.Top, target.Bottom - 1);
                    Buffer.BlockCopy(
                        original,
                        (sourceY * bitmap.Width + sourceX) * 4,
                        pixels,
                        (y * bitmap.Width + x) * 4,
                        4);
                }
            }
            SetBgraBytes(bitmap, pixels);
        }

        private static Bitmap ResizeBitmap(Bitmap source, int width, int height)
        {
            if (source.Width == width && source.Height == height)
                return source.Clone(new Rectangle(0, 0, width, height), DrawingPixelFormat.Format32bppArgb);

            var output = new Bitmap(width, height, DrawingPixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(output);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var imageAttributes = new ImageAttributes();
            imageAttributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(
                source,
                new Rectangle(0, 0, width, height),
                0,
                0,
                source.Width,
                source.Height,
                GraphicsUnit.Pixel,
                imageAttributes);
            return output;
        }

        private static byte[] GetBgraBytes(Bitmap bitmap)
        {
            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, DrawingPixelFormat.Format32bppArgb);
            try
            {
                var output = new byte[bitmap.Width * bitmap.Height * 4];
                var rowLength = bitmap.Width * 4;
                for (var y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), output, y * rowLength, rowLength);
                return output;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        private static void SetBgraBytes(Bitmap bitmap, byte[] pixels)
        {
            if (pixels.Length != bitmap.Width * bitmap.Height * 4)
                throw new ArgumentException("像素数据大小与位图不匹配。", nameof(pixels));

            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
            try
            {
                var rowLength = bitmap.Width * 4;
                for (var y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(pixels, y * rowLength, IntPtr.Add(data.Scan0, y * data.Stride), rowLength);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        private static CompressionFormat ToCompressionFormat(TextureFormat format)
        {
            return format switch
            {
                TextureFormat.DXT1 => CompressionFormat.Bc1,
                TextureFormat.DXT1a => CompressionFormat.Bc1WithAlpha,
                TextureFormat.DXT3 => CompressionFormat.Bc2,
                TextureFormat.DXT5 => CompressionFormat.Bc3,
                TextureFormat.ATI1 => CompressionFormat.Bc4,
                TextureFormat.ATI2 => CompressionFormat.Bc5,
                TextureFormat.BC7 => CompressionFormat.Bc7,
                _ => throw new NotSupportedException($"不支持压缩纹理格式 {format}。")
            };
        }

        private static void SampleChroma(
            BCnEncoder.Shared.ColorRgba32[] colors,
            int width,
            int height,
            int targetX,
            int targetY,
            int targetWidth,
            int targetHeight,
            out float cb,
            out float cr)
        {
            var sourceX = (targetX + 0.5f) * width / targetWidth - 0.5f;
            var sourceY = (targetY + 0.5f) * height / targetHeight - 0.5f;
            var left = Math.Clamp((int)Math.Floor(sourceX), 0, width - 1);
            var top = Math.Clamp((int)Math.Floor(sourceY), 0, height - 1);
            var right = Math.Min(width - 1, left + 1);
            var bottom = Math.Min(height - 1, top + 1);
            var amountX = Math.Clamp(sourceX - (float)Math.Floor(sourceX), 0f, 1f);
            var amountY = Math.Clamp(sourceY - (float)Math.Floor(sourceY), 0f, 1f);

            var topLeft = colors[top * width + left];
            var topRight = colors[top * width + right];
            var bottomLeft = colors[bottom * width + left];
            var bottomRight = colors[bottom * width + right];
            var topCb = Lerp(topLeft.r / 255f, topRight.r / 255f, amountX);
            var bottomCb = Lerp(bottomLeft.r / 255f, bottomRight.r / 255f, amountX);
            var topCr = Lerp(topLeft.g / 255f, topRight.g / 255f, amountX);
            var bottomCr = Lerp(bottomLeft.g / 255f, bottomRight.g / 255f, amountX);
            cb = Lerp(topCb, bottomCb, amountY);
            cr = Lerp(topCr, bottomCr, amountY);
        }

        private static float Lerp(float first, float second, float amount)
        {
            return first + (second - first) * amount;
        }

        private static byte ClampToByte(float value)
        {
            return (byte)Math.Clamp((int)Math.Round(value * 255f), 0, 255);
        }

        private static void CopyRgb(byte[] source, int sourceOffset, byte[] target, int targetOffset, bool hasAlpha)
        {
            target[targetOffset] = source[sourceOffset];
            target[targetOffset + 1] = source[sourceOffset + 1];
            target[targetOffset + 2] = source[sourceOffset + 2];
            target[targetOffset + 3] = hasAlpha ? source[sourceOffset + 3] : (byte)255;
        }

        private static void Decode16(
            byte[] source,
            int sourceOffset,
            byte[] target,
            int targetOffset,
            TextureFormat format)
        {
            var value = (ushort)(source[sourceOffset] | source[sourceOffset + 1] << 8);
            if (format == TextureFormat.RGB5)
            {
                target[targetOffset] = Expand5(value & 0x1F);
                target[targetOffset + 1] = Expand6((value >> 5) & 0x3F);
                target[targetOffset + 2] = Expand5((value >> 11) & 0x1F);
                target[targetOffset + 3] = 255;
            }
            else if (format == TextureFormat.RGB5A1)
            {
                target[targetOffset] = Expand5(value & 0x1F);
                target[targetOffset + 1] = Expand5((value >> 5) & 0x1F);
                target[targetOffset + 2] = Expand5((value >> 10) & 0x1F);
                target[targetOffset + 3] = (value & 0x8000) == 0 ? (byte)0 : (byte)255;
            }
            else
            {
                target[targetOffset] = Expand4(value & 0xF);
                target[targetOffset + 1] = Expand4((value >> 4) & 0xF);
                target[targetOffset + 2] = Expand4((value >> 8) & 0xF);
                target[targetOffset + 3] = Expand4((value >> 12) & 0xF);
            }
        }

        private static byte Expand4(int value) => (byte)(value | value << 4);
        private static byte Expand5(int value) => (byte)((value << 3) | (value >> 2));
        private static byte Expand6(int value) => (byte)((value << 2) | (value >> 4));

        private static void WriteUInt16(byte[] target, int offset, ushort value)
        {
            target[offset] = (byte)value;
            target[offset + 1] = (byte)(value >> 8);
        }

        private static byte ToLuminance(byte r, byte g, byte b)
        {
            return (byte)Math.Clamp((r * 299 + g * 587 + b * 114 + 500) / 1000, 0, 255);
        }

        internal static IReadOnlyList<string> GetRawIds(SongEntry song)
        {
            var ids = new List<string>();
            AddId(song.RawPvId);
            foreach (var rawId in song.RawPvIds)
                AddId(rawId);
            AddUnique(ids, song.PvId.ToString(CultureInfo.InvariantCulture));
            AddUnique(ids, song.PvId.ToString("D3", CultureInfo.InvariantCulture));
            return ids;

            void AddId(string raw)
            {
                if (raw is { Length: > 0 and <= 32 } && raw.All(c => c is >= '0' and <= '9') &&
                    Int32.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == song.PvId)
                    AddUnique(ids, raw);
            }
        }

        private static IEnumerable<string> EnumerateSpriteDatabases(string contentRoot)
        {
            var direct = Path.Combine(contentRoot ?? String.Empty, "rom", "2d", "mod_spr_db.bin");
            if (File.Exists(direct))
                yield return direct;
        }

        private static string GetContentRootFromDatabase(string databasePath)
        {
            var twoD = Directory.GetParent(databasePath);
            var rom = twoD?.Parent;
            return rom?.Parent?.FullName ?? String.Empty;
        }

        private string GetProviderName(string path)
        {
            if (!String.IsNullOrWhiteSpace(modsFolder) && IsPathUnder(modsFolder, path))
            {
                var relative = Path.GetRelativePath(modsFolder, path);
                var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (!String.IsNullOrWhiteSpace(first))
                    return first;
            }
            return Path.GetFileName(Path.GetDirectoryName(path)) ?? "未知模组";
        }

        private static bool IsSpriteSetFile(string path)
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".spr", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetTrailingId(string value, out int id)
        {
            id = 0;
            if (String.IsNullOrWhiteSpace(value))
                return false;
            var index = value.Length - 1;
            while (index >= 0 && Char.IsDigit(value[index]))
                index--;
            return index < value.Length - 1 && Int32.TryParse(
                value.Substring(index + 1),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out id);
        }

        private static bool IsThumbnailManagerPath(string path)
        {
            return !String.IsNullOrWhiteSpace(path) &&
                path.IndexOf("MegaMixThumbnailManager", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsPathUnder(string root, string path)
        {
            if (String.IsNullOrWhiteSpace(root) || String.IsNullOrWhiteSpace(path))
                return false;
            var normalizedRoot = NormalizePath(root) + Path.DirectorySeparatorChar;
            var normalizedPath = NormalizePath(path);
            return normalizedPath.Equals(normalizedRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathsEqual(string first, string second)
        {
            return NormalizePath(first).Equals(NormalizePath(second), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return String.Empty;
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return Convert.ToHexString(sha256.ComputeHash(stream));
        }

        private static FileStream OpenArchiveSource(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        private static FileStream OpenCoverArchive(string path)
        {
            var root = Directory.GetParent(path)?.Parent?.Parent?.FullName;
            if (root == null)
                throw new InvalidDataException("选歌图集目录无效。");
            SongEditService.ValidatePathUnderRoot(root, path);
            var input = OpenArchiveSource(path);
            try
            {
                Span<byte> header = stackalloc byte[28];
                if (input.Length is < 28 or > 134217728 || input.Read(header) != header.Length)
                    throw new InvalidDataException("选歌图集文件大小异常。");
                var size = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
                var signature = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (size > 1024 * 1024 || size + 8 > input.Length ||
                    signature == 0x46415243 && ((BinaryPrimitives.ReadUInt32BigEndian(header[8..]) & 4) != 0 ||
                        BinaryPrimitives.ReadUInt32BigEndian(header[20..]) > size ||
                        BinaryPrimitives.ReadUInt32BigEndian(header[24..]) > size))
                    throw new InvalidDataException("选歌图集头不支持列表预览。");
                input.Position = 0;
                return input;
            }
            catch { input.Dispose(); throw; }
        }

        private static void AddUnique(ICollection<string> values, string value)
        {
            if (!String.IsNullOrWhiteSpace(value) && !values.Contains(value, StringComparer.OrdinalIgnoreCase))
                values.Add(value);
        }

        private sealed class ArtworkLocation
        {
            public ArtworkLocation(
                SongArtworkKind kind,
                string archivePath,
                string internalFileName,
                int spriteIndex,
                string spriteName,
                string ownerContentRoot,
                string sourceDescription,
                bool canReplace)
            {
                Kind = kind;
                ArchivePath = archivePath;
                InternalFileName = internalFileName;
                SpriteIndex = spriteIndex;
                SpriteName = spriteName;
                OwnerContentRoot = ownerContentRoot;
                SourceDescription = sourceDescription;
                editable = canReplace;
            }

            public SongArtworkKind Kind { get; }
            public string ArchivePath { get; }
            public string InternalFileName { get; }
            public int SpriteIndex { get; }
            public string SpriteName { get; }
            public string OwnerContentRoot { get; }
            public string SourceDescription { get; }
            private readonly bool editable;
            public bool IndexMismatch { get; set; }
            public bool IndependentThumbnail { get; init; }
            public bool CanReplace => editable && !IndexMismatch;
        }

        private sealed class PreparedReplacement
        {
            public PreparedReplacement(ArtworkLocation location, string originalHash, byte[] archiveBytes)
            {
                Location = location;
                OriginalHash = originalHash;
                ArchiveBytes = archiveBytes;
            }

            public ArtworkLocation Location { get; }
            public string OriginalHash { get; }
            public byte[] ArchiveBytes { get; }
        }

        private sealed class SpriteDatabaseEntry
        {
            public SpriteDatabaseEntry(string name, string setFileName, int index, uint id, uint setId)
            {
                Name = name ?? String.Empty;
                SetFileName = setFileName ?? String.Empty;
                Index = index;
                Id = id;
                SetId = setId;
            }

            public uint Id { get; }
            public uint SetId { get; }
            public string Name { get; }
            public string SetFileName { get; }
            public int Index { get; }
        }

        private sealed class SpriteDatabaseSnapshot
        {
            private readonly IReadOnlyDictionary<ArtworkLookupKey, IReadOnlyList<SpriteDatabaseEntry>> lookup;

            public SpriteDatabaseSnapshot(IReadOnlyList<SpriteDatabaseEntry> entries)
            {
                Entries = entries;
                var mutableLookup = new Dictionary<ArtworkLookupKey, List<SpriteDatabaseEntry>>();
                foreach (var entry in entries)
                {
                    if (!TryCreateArtworkLookupKey(entry, out var key))
                        continue;
                    if (!mutableLookup.TryGetValue(key, out var matches))
                    {
                        matches = new List<SpriteDatabaseEntry>();
                        mutableLookup.Add(key, matches);
                    }
                    matches.Add(entry);
                }
                lookup = mutableLookup.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<SpriteDatabaseEntry>)pair.Value.ToArray());
                Keys = lookup.Keys.ToArray();
            }

            public IReadOnlyList<SpriteDatabaseEntry> Entries { get; }
            public IReadOnlyList<ArtworkLookupKey> Keys { get; }

            public IReadOnlyList<SpriteDatabaseEntry> Get(SongArtworkKind kind, int pvId)
            {
                return lookup.TryGetValue(new ArtworkLookupKey(kind, pvId), out var matches)
                    ? matches
                    : Array.Empty<SpriteDatabaseEntry>();
            }
        }

        private readonly struct ArtworkLookupKey : IEquatable<ArtworkLookupKey>
        {
            public ArtworkLookupKey(SongArtworkKind kind, int pvId)
            {
                Kind = kind;
                PvId = pvId;
            }

            public SongArtworkKind Kind { get; }
            public int PvId { get; }

            public bool Equals(ArtworkLookupKey other)
            {
                return Kind == other.Kind && PvId == other.PvId;
            }

            public override bool Equals(object obj)
            {
                return obj is ArtworkLookupKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine((int)Kind, PvId);
            }
        }

        private sealed class IndexedSpriteDatabase
        {
            public IndexedSpriteDatabase(string path, SpriteDatabaseSnapshot snapshot, int order)
            {
                Path = path;
                Snapshot = snapshot;
                Order = order;
            }

            public string Path { get; }
            public SpriteDatabaseSnapshot Snapshot { get; }
            public int Order { get; }
        }

        private sealed class GlobalSpriteDatabaseIndex
        {
            private readonly IReadOnlyDictionary<ArtworkLookupKey, IReadOnlyList<IndexedSpriteDatabase>> lookup;

            public GlobalSpriteDatabaseIndex(
                IReadOnlyDictionary<ArtworkLookupKey, IReadOnlyList<IndexedSpriteDatabase>> lookup)
            {
                this.lookup = lookup;
            }

            public IReadOnlyList<IndexedSpriteDatabase> Get(SongArtworkKind kind, int pvId)
            {
                return lookup.TryGetValue(new ArtworkLookupKey(kind, pvId), out var databases)
                    ? databases
                    : Array.Empty<IndexedSpriteDatabase>();
            }
        }

        private sealed class LooseArchiveLocation
        {
            public LooseArchiveLocation(string path, string contentRoot)
            {
                Path = path;
                ContentRoot = contentRoot;
            }

            public string Path { get; }
            public string ContentRoot { get; }
        }

        private sealed class GlobalLooseArchiveIndex
        {
            private readonly IReadOnlyDictionary<int, IReadOnlyList<LooseArchiveLocation>> lookup;

            public GlobalLooseArchiveIndex(
                IReadOnlyDictionary<int, IReadOnlyList<LooseArchiveLocation>> lookup)
            {
                this.lookup = lookup;
            }

            public IReadOnlyList<LooseArchiveLocation> Get(int pvId)
            {
                return lookup.TryGetValue(pvId, out var matches)
                    ? matches
                    : Array.Empty<LooseArchiveLocation>();
            }
        }

        private sealed class ArchiveStructureSnapshot
        {
            public static readonly ArchiveStructureSnapshot Empty = new ArchiveStructureSnapshot(
                Array.Empty<string>(),
                new Dictionary<string, SpriteSetStructureSnapshot>(StringComparer.OrdinalIgnoreCase));

            public IReadOnlyDictionary<string, SpriteSetStructureSnapshot> SpriteSets { get; }

            public ArchiveStructureSnapshot(
                IReadOnlyList<string> fileNames,
                IReadOnlyDictionary<string, SpriteSetStructureSnapshot> spriteSets)
            {
                FileNames = fileNames;
                SpriteSets = new Dictionary<string, SpriteSetStructureSnapshot>(spriteSets, StringComparer.OrdinalIgnoreCase);
            }

            public IReadOnlyList<string> FileNames { get; }
            public bool Complete => SpriteSets.Count > 0 && FileNames.Where(IsSpriteSetFile).All(SpriteSets.ContainsKey);

            public bool TryGetSpriteSet(string internalName, out SpriteSetStructureSnapshot spriteSet)
            {
                return SpriteSets.TryGetValue(internalName, out spriteSet);
            }
        }

        private sealed class SpriteSetStructureSnapshot
        {
            public SpriteSetStructureSnapshot(
                IReadOnlyList<SpriteStructureSnapshot> sprites,
                IReadOnlyList<TextureStructureSnapshot> textures)
            {
                Sprites = sprites;
                Textures = textures;
            }

            public IReadOnlyList<SpriteStructureSnapshot> Sprites { get; }
            public IReadOnlyList<TextureStructureSnapshot> Textures { get; }
        }

        private sealed class SpriteStructureSnapshot
        {
            public SpriteStructureSnapshot(
                string name,
                uint textureIndex,
                float x,
                float y,
                float width,
                float height)
            {
                Name = name ?? String.Empty;
                TextureIndex = textureIndex;
                X = x;
                Y = y;
                Width = width;
                Height = height;
            }

            public string Name { get; }
            public uint TextureIndex { get; }
            public float X { get; }
            public float Y { get; }
            public float Width { get; }
            public float Height { get; }
        }

        private sealed class TextureStructureSnapshot
        {
            public TextureStructureSnapshot(int width, int height)
            {
                Width = width;
                Height = height;
            }

            public int Width { get; }
            public int Height { get; }
        }

        private sealed class ArchiveCacheEntry
        {
            public ArchiveCacheEntry(FileInfo file, ArchiveStructureSnapshot snapshot)
            {
                Length = file.Length;
                LastWriteTimeUtc = file.LastWriteTimeUtc;
                Created = file.CreationTimeUtc;
                Snapshot = snapshot;
            }

            public bool Matches(FileInfo file) => Length == file.Length && LastWriteTimeUtc == file.LastWriteTimeUtc &&
                Created == file.CreationTimeUtc;
            public DateTime Created { get; }
            public long Length { get; }
            public DateTime LastWriteTimeUtc { get; }
            public ArchiveStructureSnapshot Snapshot { get; }
        }

        private sealed class DatabaseCacheEntry
        {
            public DatabaseCacheEntry(long length, DateTime lastWriteTimeUtc, SpriteDatabaseSnapshot snapshot)
            {
                Length = length;
                LastWriteTimeUtc = lastWriteTimeUtc;
                Snapshot = snapshot;
            }

            public long Length { get; }
            public DateTime LastWriteTimeUtc { get; }
            public SpriteDatabaseSnapshot Snapshot { get; }
        }
    }
}
