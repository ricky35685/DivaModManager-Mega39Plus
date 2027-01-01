using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    /// <summary>
    /// One searchable song, with the pack and catalogue source kept beside it.
    /// The index deliberately stores references to the existing local or public
    /// objects. Download and preview code can therefore use the exact same
    /// package identity after a search result is selected.
    /// </summary>
    internal sealed record SongSearchResult(
        string Title,
        string[] Aliases,
        string Artist,
        int Pv,
        string PackTitle,
        string PackAuthor,
        string PackFolder,
        int PackId,
        SongSearchSource Source,
        SongEntry LocalEntry = null,
        PublishedSong Published = null,
        SongPackRelease Release = null)
    {
        public string SourceLabel => Source switch
        {
            SongSearchSource.Local => "本地",
            SongSearchSource.GameBanana => "GameBanana",
            SongSearchSource.DivaCloud => "Diva 云盘",
            SongSearchSource.GameBananaAndDiva => "GameBanana · Diva 云盘",
            _ => "未知来源"
        };

        public string PackLabel => String.IsNullOrWhiteSpace(PackFolder)
            ? PackTitle
            : String.IsNullOrWhiteSpace(PackTitle) || String.Equals(PackFolder, PackTitle, StringComparison.OrdinalIgnoreCase)
                ? PackFolder
                : $"{PackFolder} · {PackTitle}";

        public string PvLabel => Pv > 0 ? $"PV {Pv}" : "无 PV 编号";
        public bool IsRemote => Release != null;
        public bool CanDownload => Release?.Sources.Any(source => PackDownloadLink.From(source, Release) != null) == true;

        public string SearchText => String.Join("\n", new[]
        {
            Title, Artist, PackTitle, PackAuthor, PackFolder, PvLabel, Pv.ToString(), SourceLabel
        }.Concat(Aliases ?? Array.Empty<string>()).Where(value => !String.IsNullOrWhiteSpace(value)));

        internal bool Matches(string query) => String.IsNullOrWhiteSpace(query) ||
            SearchText.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal enum SongSearchSource
    {
        Local,
        GameBanana,
        DivaCloud,
        GameBananaAndDiva
    }

    /// <summary>
    /// Builds a single song-level view from the local library and the cached
    /// two-site pack catalogue. This class never performs network access. The
    /// caller can refresh the session first, then rebuild the index atomically.
    /// </summary>
    internal static class SongSearchIndex
    {
        internal static IReadOnlyList<SongSearchResult> FromLocal(SongLibrary library)
        {
            if (library == null)
                return Array.Empty<SongSearchResult>();
            return FromLocal(library.Packs.SelectMany(pack => pack.Songs));
        }

        internal static IReadOnlyList<SongSearchResult> FromLocal(IEnumerable<LibrarySong> songs)
        {
            var result = new List<SongSearchResult>();
            foreach (var song in songs ?? Enumerable.Empty<LibrarySong>())
            {
                var entry = song?.Entry;
                if (entry == null || entry.IsMetadataFragment || entry.IsOrphanResourceEntry)
                    continue;
                var title = FirstNonEmpty(entry.SongName, entry.SongNameEnglish, entry.SongNameReading,
                    entry.RawPvId is { Length: > 0 } ? $"PV {entry.RawPvId}" : null, $"PV {entry.PvId}");
                var aliases = new[] { entry.SongNameEnglish, entry.SongNameReading, entry.RawPvId }
                    .Where(value => !String.IsNullOrWhiteSpace(value) &&
                        !String.Equals(value, title, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                result.Add(new SongSearchResult(title, aliases, entry.AuthorSummary, entry.PvId,
                    song.Pack?.Name, song.Pack?.Author, song.Pack?.Folder, 0, SongSearchSource.Local, entry));
            }
            return result;
        }

        internal static IReadOnlyList<SongSearchResult> FromRemote(IEnumerable<SongPackRow> rows,
            PackPvIndex index = null)
        {
            var all = (rows ?? Enumerable.Empty<SongPackRow>()).Where(row => row != null).ToArray();
            var result = new List<SongSearchResult>();
            foreach (var row in all)
            {
                var release = row?.Release;
                if (release == null)
                    continue;
                var mirror = release.MirrorId == 0 ? null : release.Id == release.MirrorId
                    ? release : all.FirstOrDefault(item => item != row && item.Id == release.MirrorId)?.Release;
                IReadOnlyList<PublishedSong> songs;
                try { songs = PublishedSong.From(release, index, mirror); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or RegexMatchTimeoutException)
                {
                    continue;
                }
                var source = release.Id < 0 ? SongSearchSource.DivaCloud :
                    release.HasDiva ? SongSearchSource.GameBananaAndDiva : SongSearchSource.GameBanana;
                foreach (var song in songs)
                {
                    var title = song.Name;
                    if (String.IsNullOrWhiteSpace(title))
                        continue;
                    var aliases = (song.Names ?? Array.Empty<string>()).Skip(1)
                        .Where(value => !String.IsNullOrWhiteSpace(value))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    result.Add(new SongSearchResult(title, aliases, song.Artist, song.Pv,
                        release.Title, release.Author, "", release.Id, source, null, song, release));
                }
            }
            return result;
        }

        internal static IReadOnlyList<SongSearchResult> Build(SongLibrary local,
            IEnumerable<SongPackRow> rows, PackPvIndex index = null)
        {
            return FromLocal(local).Concat(FromRemote(rows, index)).ToArray();
        }

        internal static IReadOnlyList<SongSearchResult> Build(IEnumerable<SongEntry> local,
            IEnumerable<SongPackRow> rows, PackPvIndex index = null)
        {
            var entries = (local ?? Enumerable.Empty<SongEntry>())
                .Where(entry => entry != null && !entry.IsMetadataFragment && !entry.IsOrphanResourceEntry)
                .Select(entry => new LibrarySong(entry, new LibraryPack(entry.ModRoot, entry.ModName,
                    entry.ModVersion, entry.ModAuthor, entry.ModEnabled, 0)))
                .ToArray();
            return FromLocal(entries).Concat(FromRemote(rows, index)).ToArray();
        }
        internal static IReadOnlyList<SongSearchResult> Filter(IEnumerable<SongSearchResult> source, string query)
        {
            var text = query?.Trim();
            var results = (source ?? Enumerable.Empty<SongSearchResult>())
                .Where(item => item != null && item.Matches(text))
                .OrderBy(item => item.Source == SongSearchSource.Local ? 0 : 1)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(item => item.PackTitle, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(item => item.Pv)
                .ToArray();
            return results;
        }

        private static string FirstNonEmpty(params string[] values) =>
            values.FirstOrDefault(value => !String.IsNullOrWhiteSpace(value))?.Trim() ?? "未命名歌曲";
    }
}
