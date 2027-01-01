using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    // A release is identified by its source and post number, not by its mutable title.
    internal sealed record SongPackRelease
    {
        internal const int GameId = 16522;
        internal const int CategoryId = 17345;
        public int Id { get; init; }
        public string Title { get; init; }
        public string Author { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Studio { get; init; }
        public string[] Credits { get; init; } = Array.Empty<string>();
        public string Category { get; init; }
        public long Published { get; init; }
        public long Updated { get; init; }
        public string Version { get; init; }
        public string Description { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string TrackNotes { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string TrackSheet { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Uri Cover { get; init; }
        public string UpdateTitle { get; init; }
        public string Changes { get; init; }
        public PackRevision Previous { get; init; }
        public PackSource[] Sources { get; init; } = Array.Empty<PackSource>();
        public int LinkedGameBananaId { get; init; }
        public bool DivaChanged { get; init; }

        [JsonIgnore] public int MirrorId { get; init; }
        [JsonIgnore] public string MirrorTitle { get; init; }
        [JsonIgnore] public string MirrorAuthor { get; init; }
        [JsonIgnore] public string OriginalStamp { get; init; }
        [JsonIgnore] public bool MirrorIsNewer { get; init; }
        [JsonIgnore] public string CombinedStamp { get; init; }
        [JsonIgnore] public bool? BananaUpdated { get; init; }
        [JsonIgnore] public long MirrorDivaTime { get; init; }
        [JsonIgnore] public long DivaTime => MirrorId != 0 ? MirrorDivaTime : Id < 0 ? Updated : 0;
        [JsonIgnore] public string Page => PackPage.Url(Id);
        [JsonIgnore] public bool HasDiva => Id < 0 || MirrorId < 0;
        internal bool MatchesId(int key) => key != 0 && (Id == key || MirrorId == key);
        internal bool MatchesStamp(string stamp) => stamp != null &&
            (stamp == Stamp || !MirrorIsNewer && stamp == OriginalStamp);
        [JsonIgnore] public bool HasUpdate => DivaChanged || (BananaUpdated ?? (Published > 0 && Updated > Published));
        [JsonIgnore] public string VersionLabel => String.IsNullOrWhiteSpace(Version) ? FormatDate(Updated) : Version;

        // Sorting, edits to descriptions and live download counters don't constitute a new release.
        [JsonIgnore] public string Stamp => CombinedStamp ?? String.Join("\n", new[] { Updated.ToString(CultureInfo.InvariantCulture), Version }
            .Concat(Sources.Select(s => s.IsDiva && s.OnSite ? $"{s.Url}|{s.FileName}|{s.Size}" : s.Url)
                .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)));

        internal static string FormatDate(long seconds) =>
            seconds > 0 && seconds <= 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd")
                : "未知日期";

        internal static bool TryGetId(string value, out int id)
        {
            id = 0;
            if (String.IsNullOrWhiteSpace(value))
                return false;
            var text = value.Trim();
            if (text.StartsWith("gamebanana.com/", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("www.gamebanana.com/", StringComparison.OrdinalIgnoreCase))
                text = "https://" + text;
            if (Uri.TryCreate(text, UriKind.Absolute, out var url))
            {
                if (!PackSource.IsWebUrl(url) || !url.IsDefaultPort ||
                    (url.Host != "gamebanana.com" && url.Host != "www.gamebanana.com"))
                    return false;
                var parts = url.AbsolutePath.Trim('/').Split('/');
                if (parts.Length != 2 || !parts[0].Equals("mods", StringComparison.OrdinalIgnoreCase))
                    return false;
                text = parts[1];
            }
            return Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
        }
    }

    internal sealed record PackSource(string Label, string Url, bool OnSite = false, string FileName = null, long? Size = null)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool InDescription { get; init; }
        private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);
        // The first preview cached GB file sizes as localized, rounded text only.
        // A few hundred bytes often means a "download from Drive" note inside a ZIP.
        private static readonly Regex OldSmallSize = new(
            @"^(?:[0-9]+(?:[,.][0-9]+)? (?:Bytes|字节)|(?:[0-3](?:[,.][0-9]+)?|4[,.][01]) KB)$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);
        private static readonly Regex Links = new Regex(
            @"https?://[^\s<>""'\x60，。！？、【】（）]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex Tags = new Regex(@"<[^>]*>", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex Breaks = new Regex(@"<\s*(?:br\b|/p\b|/li\b|/h[1-6]\b)[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

        [JsonIgnore] public string Host => TryParse(Url, out var url) ? url.IdnHost : String.Empty;
        [JsonIgnore] public bool IsDrive => Host is "drive.google.com" or "drive.usercontent.google.com" ||
            Host == "docs.google.com" && DriveLink.Parse(Url) != null;
        [JsonIgnore] public bool IsDiva => Host is "divamodarchive.com" or "www.divamodarchive.com";
        [JsonIgnore] public long SourceUpdated { get; init; }
        [JsonIgnore] public string SourceVersion { get; init; }
        internal bool OlderThan(SongPackRelease release) => SourceUpdated > 0 && SourceUpdated < release.Updated &&
            SongPackRelease.FormatDate(SourceUpdated) != SongPackRelease.FormatDate(release.Updated);
        [JsonIgnore] public string Provider => IsDrive ? "Google Drive" : IsDiva ? "Diva 云盘" : OnSite ? "GameBanana" : Host;
        [JsonIgnore]
        public string DisplayLabel
        {
            get
            {
                if (String.IsNullOrWhiteSpace(Label))
                    return Provider;
                // Only the generated size field in old labels needs translating.
                // Leave the archived name and the author's description untouched.
                if (!OnSite || !Label.Contains(" Bytes", StringComparison.OrdinalIgnoreCase))
                    return Label;
                var fields = Label.Split("  ·  ", 4);
                int size = Label.StartsWith("小文件", StringComparison.Ordinal) ? 2 : 1;
                if (size >= fields.Length || !OldSmallSize.IsMatch(fields[size]) ||
                    !fields[size].EndsWith(" Bytes", StringComparison.OrdinalIgnoreCase))
                    return Label;
                fields[size] = fields[size][..^5] + "字节";
                return String.Join("  ·  ", fields);
            }
        }
        [JsonIgnore] public bool IsSmallFile => OnSite && !IsDiva && (Size is < 4096 ||
            Size == null && Label != null && (Label.StartsWith("小文件", StringComparison.Ordinal) ||
                Label.Split("  ·  ", 3) is { Length: >= 2 } fields && OldSmallSize.IsMatch(fields[1])));

        internal static bool IsWebUrl(Uri url) =>
            url is { IsAbsoluteUri: true } && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp) &&
            !String.IsNullOrEmpty(url.Host) && String.IsNullOrEmpty(url.UserInfo) && !url.IsLoopback;

        internal static bool TryParse(string text, out Uri url)
        {
            url = null;
            return !String.IsNullOrWhiteSpace(text) && text.Length <= 4096 &&
                text.IndexOfAny(new[] { '\\', '\r', '\n', '\0' }) < 0 &&
                Uri.TryCreate(text, UriKind.Absolute, out url) && IsWebUrl(url);
        }

        // Only auto-suggest file hosts in free text. An author's explicit mirrors may use any web host.
        internal static IEnumerable<PackSource> FromText(string html, string label)
        {
            if (String.IsNullOrWhiteSpace(html))
                yield break;
            foreach (Match match in Links.Matches(WebUtility.HtmlDecode(html)))
            {
                var raw = match.Value.TrimEnd('.', ',', ';', ')', ']', '}', '!', ':');
                if (!TryParse(raw, out var url))
                    continue;
                var host = url.Host;
                if (host is "drive.google.com" or "drive.usercontent.google.com" or "mega.nz" or "mega.co.nz"
                    or "1drv.ms" or "onedrive.live.com" or "pan.baidu.com" or "pan.quark.cn" or "divamodarchive.com"
                    or "mediafire.com" or "www.mediafire.com" or "dropbox.com" or "www.dropbox.com"
                    or "gofile.io" or "pixeldrain.com" or "www.123pan.com" or "share.weiyun.com"
                    || host == "docs.google.com" && url.AbsolutePath.StartsWith("/file/", StringComparison.OrdinalIgnoreCase))
                    yield return new PackSource(label, url.AbsoluteUri) { InDescription = true };
            }
        }

        internal static string PlainText(string html, int limit = 2400)
        {
            if (String.IsNullOrWhiteSpace(html))
                return String.Empty;
            var clean = WebUtility.HtmlDecode(Tags.Replace(Breaks.Replace(html, "\n"), String.Empty));
            clean = String.Join("\n", clean.Replace('\u00a0', ' ').Split('\n')
                .Select(line => line.Trim()).Where(line => !String.IsNullOrEmpty(line)));
            return clean.Length <= limit ? clean : clean.Substring(0, limit) + "…";
        }
    }
}
