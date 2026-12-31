using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DivaModManager.SongPacks;

namespace DivaModManager
{
    [Flags]
    internal enum SongConcern
    {
        None = 0,
        Artwork = 1,
        Visibility = 2,
        Selection = 4,
        Conflict = 8,
        Dependency = 16
    }

    // These describe symptoms to investigate, independently of the user's
    // run-status override. None of them constitute a runtime crash prediction.
    internal sealed record SongFinding(SongConcern Kind, string Title, string Advice, string Path = "", bool AudioFailure = false)
    {
        public bool Informational => Kind == SongConcern.None;
        public string Location => Path;
        public string LinkText => String.IsNullOrWhiteSpace(Path) ? "" : "定位  ·  " + System.IO.Path.GetFileName(Path);
        public bool HasLocation => !String.IsNullOrWhiteSpace(Path) && System.IO.Path.IsPathFullyQualified(Path);
        public string Summary => String.IsNullOrEmpty(Path) ? $"{Title}　{Advice}" : $"{Title}　{Advice}\n{Path}";
    }

    internal sealed class LibrarySong
    {
        internal LibrarySong(SongEntry entry, LibraryPack pack)
        {
            Entry = entry;
            Pack = pack;
        }

        internal SongEntry Entry { get; }
        internal LibraryPack Pack { get; }
        internal List<SongFinding> Findings { get; } = new();
        internal IReadOnlyList<PreviewAudioFile> Audio { get; set; } = Array.Empty<PreviewAudioFile>();
        internal string AudioSource { get; set; } = "";
        internal string LoadDetail { get; set; } = "";
        internal bool Shadowed { get; set; }
        internal bool AudioFailure => Findings.Any(f => f.AudioFailure);
        private string searchText;
        // Built on the first search, after the scan has resolved overrides
        // and alternate voices. Each refresh creates a new LibrarySong.
        internal string SearchText => searchText ??= String.Join("\n", new[]
        {
            Entry.SearchText, Pack.Folder, Pack.Author, Pack.Version, AudioSource, Badges, LoadDetail,
            Entry.DatabasePath, Entry.NewClassicsDatabasePath, Entry.AudioReference, Entry.MainVocalName
        }.Concat(Entry.AlternateVocalNames).Concat(Entry.AlternateAudioReferences)
            .Concat(Entry.VideoReferences).Concat(Entry.Difficulties.Select(d => d.ScriptReference))
            .Concat(Entry.ReferencedAssetPaths).Concat(Audio.Select(a => a.Label + " " + a.Path))
            .Concat(Entry.RunStatusReasons).Concat(Findings.Select(f => f.Summary)));

        internal bool Has(SongConcern filter)
        {
            if (filter == SongConcern.None)
                return true;
            foreach (var finding in Findings)
                if ((finding.Kind & filter) != 0)
                    return true;
            return false;
        }
        internal void Add(SongConcern kind, string title, string advice, string path = "", bool audioFailure = false)
        {
            var finding = new SongFinding(kind, title, advice, path, audioFailure);
            if (!Findings.Contains(finding))
                Findings.Add(finding);
        }

        internal string Badges => String.Join("  ·  ", new[]
        {
            Has(SongConcern.Conflict) ? "覆盖" : null,
            AudioFailure ? "音频解码失败" : null,
            Has(SongConcern.Selection) ? "选歌风险" : null,
            Has(SongConcern.Visibility) && !Shadowed ? "未显示" : null,
            Has(SongConcern.Dependency) ? "依赖" : null,
            Has(SongConcern.Artwork) ? "缺图" : null
        }.Where(label => label != null));
    }

    internal sealed class LibraryPack
    {
        internal LibraryPack(string root, string name, string version, string author, bool active, int priority)
        {
            Root = root;
            Name = name;
            Version = version;
            Author = author;
            Active = active;
            Priority = priority;
        }

        public string Root { get; }
        public string Name { get; }
        public string Version { get; }
        public string Author { get; }
        public string Folder => Path.GetFileName(Root);
        public bool Active { get; }
        public int Priority { get; }
        public string Order => !Active ? "未加载" : $"顺序 {Priority}";
        public string Caption => String.Join("  ·  ", new[] { Order,
            String.IsNullOrWhiteSpace(Version) ? null : "版本 " + Version, Author }.Where(s => !String.IsNullOrWhiteSpace(s)));
        public string Details => $"{Folder}\n{Caption}\n{Root}";
        public int Count { get; private set; }
        public string CountText => Count > 0 ? $"{Count} 首" : "未识别";
        public bool HasWarnings => Notices.Count > 0;
        public string NoticeText => String.Join("\n", Notices.Select(issue => issue.Summary));
        public string Status { get; private set; }
        internal List<LibrarySong> Songs { get; } = new();
        internal List<SongFinding> Notices { get; } = new();
        internal List<string> UnmountedRoots { get; } = new();
        internal bool Matches(string query)
        {
            if (String.IsNullOrWhiteSpace(query))
                return true;
            var text = query.Trim();
            return Name?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
                Folder?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
                Author?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
                Version?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        }
        internal bool Has(SongConcern kind) => kind == SongConcern.None ||
            Notices.Any(f => (f.Kind & kind) != 0) || Songs.Any(song => song.Has(kind));

        internal void Summarize()
        {
            Count = Songs.Where(song => !song.Entry.IsOrphanResourceEntry && !song.Entry.IsMetadataFragment)
                .Select(song => song.Entry.PvId).Distinct().Count();
            var checks = Songs.Count(song => song.Has(SongConcern.Selection));
            var failures = Songs.Count(song => song.AudioFailure);
            var clashes = Songs.Count(song => song.Has(SongConcern.Conflict));
            var missing = Songs.Count(song => song.Has(SongConcern.Visibility));
            var artwork = Songs.Count(song => song.Has(SongConcern.Artwork));
            Status = !Active ? "未加载" :
                failures > 0 ? $"解码失败 {failures}" :
                Count == 0 || HasWarnings ? "检查目录" :
                checks > 0 ? $"选歌风险 {checks}" :
                clashes > 0 ? $"覆盖 {clashes}" :
                missing > 0 ? $"未显示 {missing}" :
                artwork > 0 ? $"图片 {artwork}" :
                Has(SongConcern.Dependency) ? "核对依赖" : "已扫描";
        }
    }

    internal sealed class SongLibrary
    {
        internal SongLibrary(string folder, SongEditService edit)
        {
            Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            Artwork = new SongArtworkService(Folder, edit);
        }

        internal string Folder { get; }
        internal SongArtworkService Artwork { get; }
        internal List<LibraryPack> Packs { get; } = new();
        internal IReadOnlyList<LibrarySong> Songs { get; set; } = Array.Empty<LibrarySong>();
        internal string OrderNote { get; set; }
        internal bool VerifiedAudio { get; init; }
        internal string VerifiedPack { get; set; }
        private DateTimeOffset ScanTime { get; } = DateTimeOffset.Now;
        internal int Problems(SongConcern kind) => Songs.Count(song => song.Has(kind)) +
            Packs.Count(p => p.Songs.Count == 0 && p.Has(kind));

        // Explicit, local export only. Include empty packs too, so double
        // folders and invalid TOML don't disappear from the troubleshooting list.
        internal string Report(LibraryPack selected = null)
        {
            var text = new StringBuilder();
            text.AppendLine("MEGA39+ 曲包检查报告");
            var scope = "常规检查，未解码选歌片段";
            if (VerifiedAudio)
                scope = "深度检查，含本地选歌片段静音解码";
            else if (VerifiedPack != null && selected == null)
                scope = $"仅「{Path.GetRelativePath(Folder, VerifiedPack)}」深度检查，含本地选歌片段静音解码。其余曲包为常规检查";
            else if (VerifiedPack != null && String.Equals(VerifiedPack, selected?.Root, StringComparison.OrdinalIgnoreCase))
                scope = "单包深度检查，含本地选歌片段静音解码";
            text.AppendLine($"{ScanTime:yyyy-MM-dd HH:mm:ss zzz}  ·  {scope}");
            text.AppendLine(OrderNote);
            text.AppendLine("只读静态检查。未运行游戏或插件，选歌风险需要在游戏中复核。报告含本地路径。");
            foreach (var pack in Packs.Where(p => selected == null || p == selected))
            {
                text.AppendLine().AppendLine($"## {pack.Name}  ·  {pack.Caption}  ·  {pack.CountText}").AppendLine(pack.Root);
                foreach (var finding in pack.Notices)
                    text.AppendLine(finding.Summary);
                foreach (var song in pack.Songs)
                {
                    var entry = song.Entry;
                    text.AppendLine($"PV {entry.PvId}　{entry.SongName}　{song.Badges}");
                    text.AppendLine("  " + song.LoadDetail);
                    foreach (var db in new[] { entry.DatabasePath, entry.NewClassicsDatabasePath }.Where(path => !String.IsNullOrWhiteSpace(path)))
                        text.AppendLine($"  数据库  ·  {db}");
                    if (song.AudioSource.Length > 0)
                        text.AppendLine("  " + song.AudioSource);
                    foreach (var file in song.Audio)
                        text.AppendLine($"  {file.Label}  ·  {file.Path}");
                    if (!String.IsNullOrWhiteSpace(entry.PreviewStart) || !String.IsNullOrWhiteSpace(entry.PreviewLength))
                        text.AppendLine($"  选歌片段  ·  sabi.start_time={entry.PreviewStart}  sabi.play_time={entry.PreviewLength}");
                    foreach (var finding in song.Findings.Except(pack.Notices))
                        text.AppendLine("  " + finding.Summary);
                    foreach (var reason in entry.RunStatusReasons)
                        text.AppendLine("  " + reason);
                }
            }
            return text.ToString();
        }
    }
}
