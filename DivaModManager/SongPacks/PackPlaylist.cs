using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivaModManager.SongPacks
{
    // A track is always backed by a declared file in the chosen local package.
    // The preview never opens an arbitrary URI or extracts audio from game CPKs.
    internal sealed record PreviewAudioFile(string Root, string Path, string Label, PreviewArchive Archive = null)
    {
        internal static bool Supports(string path) =>
            System.IO.Path.GetExtension(path)?.ToLowerInvariant() is ".ogg" or ".oga" or ".wav";

        internal Stream Open(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Supports(Path))
                throw new InvalidDataException("仅支持 Ogg Vorbis 和 WAV 音频。");
            SongEditService.ValidatePathUnderRoot(Root, Path);
            if (Archive?.IsIndexed(Path) == true)
                return Archive.OpenIndexed(Path, token);
            return new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }

        internal static IReadOnlyList<PreviewAudioFile> FromSongs(IEnumerable<SongEntry> songs,
            PreviewArchive archive = null, string library = null)
        {
            var files = new List<PreviewAudioFile>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var song in songs.Where(song => !song.IsOrphanResourceEntry && !song.IsMetadataFragment))
            {
                void Add(string path, string label)
                {
                    if (String.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) ||
                        !Supports(path) || !paths.Add(path))
                        return;
                    var root = song.ModRoot;
                    if (!Under(root, path) && !String.IsNullOrWhiteSpace(library) && Under(library, path))
                        root = library;
                    if (!Under(root, path))
                        return;
                    try
                    {
                        SongEditService.ValidatePathUnderRoot(root, path);
                        if (archive?.IsIndexed(path) == true || new FileInfo(path) is { Exists: true, Length: > 0 })
                            files.Add(new PreviewAudioFile(root, path, label, archive));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        // A missing or linked variant must not hide other playable versions.
                    }
                }

                Add(song.AudioPath, String.IsNullOrWhiteSpace(song.MainVocalName) ? "主音轨" : song.MainVocalName);
                for (var i = 0; i < song.AlternateAudioPaths.Count; i++)
                {
                    var path = song.AlternateAudioPaths[i];
                    var name = song.AlternateVocalNames.ElementAtOrDefault(i);
                    Add(path, String.IsNullOrWhiteSpace(name) ? $"版本 {i + 1} · {System.IO.Path.GetFileNameWithoutExtension(path)}" : name);
                }
            }
            return files;
        }

        private static bool Under(string root, string path) => !String.IsNullOrWhiteSpace(root) &&
            path.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class PreviewTrack
    {
        internal PreviewTrack(PublishedSong song, PreviewTrack local, bool compared)
        {
            Published = song;
            Id = song.Pv;
            Pv = Id > 0 ? $"PV {Id}" : "—";
            Title = song.Name;
            Entry = local?.Entry;
            Files = local?.Files ?? Array.Empty<PreviewAudioFile>();
            PreviewStart = local?.PreviewStart;
            Detail = String.Join("  ·  ", new[] { song.Artist, song.Names.Skip(1).FirstOrDefault(), song.Source }
                .Where(s => !String.IsNullOrWhiteSpace(s)));
            Difficulty = Online ? "网易云" : "本地音轨";
            Difficulties = Online ? "网易云音乐" : local.Difficulties;
            Added = compared && local == null && Id > 0;
            searchText = String.Join("\n", song.Names.Append(song.Artist).Append(Pv).Append(Difficulty)
                .Append(local?.searchText));
        }

        internal PreviewTrack(IEnumerable<SongEntry> entries, PreviewArchive archive, bool added, bool multiplePacks)
        {
            var songs = entries.OrderByDescending(s => !String.IsNullOrWhiteSpace(s.SongName)).ToArray();
            var song = songs[0];
            Entry = song;
            Id = song.PvId;
            Pv = $"PV {(String.IsNullOrWhiteSpace(song.RawPvId) ? Id.ToString() : song.RawPvId)}";
            Title = new[] { song.SongName, song.SongNameEnglish }.FirstOrDefault(s => !String.IsNullOrWhiteSpace(s)) ?? Pv;
            var author = songs.Select(s => s.AuthorSummary).FirstOrDefault(s => !String.IsNullOrWhiteSpace(s));
            var secondaryTitle = song.SongNameEnglish.Equals(Title, StringComparison.OrdinalIgnoreCase) ? null : song.SongNameEnglish;
            Detail = String.Join("  ·  ", new[] { multiplePacks ? song.ModName : null, author, secondaryTitle }
                .Where(s => !String.IsNullOrWhiteSpace(s)));
            if (Detail.Length == 0)
                Detail = song.FormatDisplayName;
            var difficulties = songs.SelectMany(s => s.Difficulties).ToArray();
            Difficulties = String.Join("  ·  ", difficulties.Select(d => d.DisplayName).Distinct());
            var maximum = difficulties.Max(d => d.NumericLevel);
            Difficulty = maximum.HasValue ? $"★ {maximum:0.#}" : difficulties.Length > 0 ? $"{difficulties.Length} 张谱面" : "—";
            Files = PreviewAudioFile.FromSongs(songs, archive);
            PreviewStart = song.PreviewStart;
            Added = added;
            Unavailable = ExplainMissing(song);
            searchText = String.Join("\n", songs.Select(s => s.SearchText)
                .Concat(Files.Select(file => file.Label + " " + Path.GetFileName(file.Path))).Append(Pv).Append(Difficulties));
        }

        private readonly string searchText;
        public int Id { get; }
        public SongEntry Entry { get; }
        public string Pv { get; }
        public string Title { get; }
        public string Detail { get; }
        public string Difficulty { get; }
        public string Difficulties { get; }
        internal string PreviewStart { get; }
        public bool Added { get; }
        internal PublishedSong Published { get; }
        public bool Online => Published != null && Files.Count == 0;
        public bool CanPlay => Files.Count > 0 || Online;
        public string Unavailable { get; }
        internal IReadOnlyList<PreviewAudioFile> Files { get; }
        internal bool Matches(string query) => String.IsNullOrWhiteSpace(query) ||
            searchText.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

        internal static string ExplainMissing(SongEntry song)
        {
            if (song.IsMetadataFragment)
                return "只有零散的歌曲字段，未声明音轨。";
            if (song.IsOrphanResourceEntry)
                return "废案资源不参与歌曲试听。";
            if (song.AudioPath.StartsWith("game://", StringComparison.OrdinalIgnoreCase) ||
                song.Format == SongFormat.AdditionalDifficulty || song.AudioExists && !File.Exists(song.AudioPath))
                return "沿用游戏或其他模组的音频，包内没有可试听文件。";
            if (!String.IsNullOrWhiteSpace(song.AudioReference) && !PreviewAudioFile.Supports(song.AudioReference))
                return "暂不支持该音频格式。可试听 Ogg Vorbis 或 WAV。";
            return "未找到包内声明的本地音频。";
        }
    }

    internal sealed class PackPlaylist : IDisposable
    {
        private PreviewArchive archive;
        // Keep this view scoped to the chosen package. A replacement in the
        // live mods folder may use the same PV number with different artwork.
        private readonly SongArtworkService artwork = SongArtworkService.ForPlaylist();
        internal SongArtworkPreview ReadCover(SongEntry song, CancellationToken token)
        {
            return artwork.LoadListCover(song, false, token, kind => archive?.PrepareCover(song, kind, token));
        }
        internal IReadOnlyList<PreviewTrack> Tracks { get; private set; }
        internal string Title { get; private set; }
        internal string Version { get; private set; }
        internal bool MultiplePacks { get; private set; }
        internal bool Compared { get; private set; }
        internal bool Incomplete { get; private set; }
        internal bool Published { get; private set; }
        internal int Removed { get; private set; }

        internal static PackPlaylist FromPublication(SongPackRelease release, IReadOnlyList<PublishedSong> songs,
            string installed, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var tracks = new List<PreviewTrack>();
            var local = new Dictionary<int, PreviewTrack>();
            var compared = false;
            if (songs.Count > 0 && !String.IsNullOrEmpty(installed) && Directory.Exists(installed))
            {
                try
                {
                    var scan = Scan(Path.GetFullPath(installed), token);
                    foreach (var group in scan.Entries.Where(e => !e.IsMetadataFragment && !e.IsOrphanResourceEntry)
                        .GroupBy(e => e.PvId))
                    {
                        token.ThrowIfCancellationRequested();
                        local.Add(group.Key, new PreviewTrack(group, null, false, false));
                    }
                    compared = scan.IsComplete && local.Count > 0;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    local.Clear(); // A broken install must not prevent an online preview.
                }
            }
            foreach (var song in songs)
            {
                token.ThrowIfCancellationRequested();
                // A reused PV number alone is not enough to play a local file.
                local.TryGetValue(song.Pv, out var prior);
                var match = prior != null && song.Names.Select(PublishedSong.Key).Intersect(
                    new[] { prior.Entry.SongName, prior.Entry.SongNameEnglish }.Select(PublishedSong.Key)).Any();
                tracks.Add(new PreviewTrack(song, match ? prior : null, compared && prior == null));
            }
            return new PackPlaylist
            {
                Published = true, Tracks = tracks, Title = release.Title, Version = release.Version, Compared = compared
            };
        }

        // A diagnostic view of explicitly identified, unmounted databases.
        // Do not activate these roots or combine their files with loaded mods.
        internal static PackPlaylist OpenUnmounted(LibraryPack pack, CancellationToken token)
        {
            var tracks = new List<PreviewTrack>();
            var result = new PackPlaylist { Title = pack.Name, Version = pack.Version };
            foreach (var root in pack.UnmountedRoots)
            {
                token.ThrowIfCancellationRequested();
                SongEditService.ValidatePathUnderRoot(pack.Root, Path.Combine(root, "rom", "mod_pv_db.txt"));
                var scan = SongCatalogService.ScanPackForPreview(root, token, directOnly: true);
                result.Incomplete |= !scan.IsComplete;
                foreach (var group in scan.Entries.Where(s => !s.IsMetadataFragment).GroupBy(s => s.PvId).OrderBy(g => g.Key))
                    tracks.Add(new PreviewTrack(group, null, false, true));
            }
            if (tracks.Count == 0)
                throw new InvalidDataException("这些子目录中没有可读取的曲目。请核对数据库格式。");
            result.Tracks = tracks;
            return result;
        }

        internal static PackPlaylist Open(string source, string modsFolder, string previous, CancellationToken token)
        {
            var result = new PackPlaylist();
            try
            {
                result.Load(source, modsFolder, previous, token);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private void Load(string source, string modsFolder, string previous, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var input = Path.GetFullPath(source);
            if (File.Exists(input))
            {
                archive = new PreviewArchive(input, modsFolder);
                archive.Read(token);
                input = archive.Workspace;
            }
            if (!Directory.Exists(input) || (File.GetAttributes(input) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("曲包目录已移走或是链接，请重新选择。");
            var roots = SongEditService.FindPackageRoots(input, token);
            if (roots.Count == 0)
                throw new InvalidDataException("没有找到曲包配置与歌曲数据库，请选择完整的 MEGA39+ 曲包。");
            MultiplePacks = roots.Count > 1;
            HashSet<int> existing = null;
            if (!MultiplePacks && !String.IsNullOrWhiteSpace(previous))
            {
                var installed = Scan(previous, token);
                if (installed.IsComplete && installed.Entries.Count > 0)
                    existing = installed.Entries.Where(s => !s.IsMetadataFragment).Select(s => s.PvId).ToHashSet();
            }

            var tracks = new List<PreviewTrack>();
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                var result = Scan(root, token, archive);
                Incomplete |= !result.IsComplete;
                var songs = result.Entries.Where(s => !s.IsMetadataFragment).ToArray();
                var first = songs.FirstOrDefault();
                if (first != null)
                {
                    Title = MultiplePacks ? $"{roots.Count} 个曲包" :
                        root == archive?.Workspace && first.ModName == Path.GetFileName(root)
                            ? Path.GetFileNameWithoutExtension(source) : first.ModName;
                    Version = MultiplePacks ? null : first.ModVersion;
                }
                foreach (var group in songs.GroupBy(s => s.PvId).OrderBy(group => group.Key))
                {
                    token.ThrowIfCancellationRequested();
                    tracks.Add(new PreviewTrack(group, archive, existing != null && !existing.Contains(group.Key), MultiplePacks));
                }
            }
            if (tracks.Count == 0)
                throw new InvalidDataException("数据库中没有可识别的 MEGA39+ 曲目。");
            Tracks = tracks;
            Compared = existing != null;
            Removed = existing?.Except(tracks.Select(t => t.Id)).Count() ?? 0;
        }

        private static SongModScanResult Scan(string root, CancellationToken token, PreviewArchive archive = null)
        {
            token.ThrowIfCancellationRequested();
            SongEditService.ValidatePathUnderRoot(root, Path.Combine(root, "config.toml"));
            SongEditService.ValidatePackageIncludes(root);
            return SongCatalogService.ScanPackForPreview(root, token, archive == null ? null : archive.IsIndexed);
        }

        public void Dispose() => archive?.Dispose();
    }
}
