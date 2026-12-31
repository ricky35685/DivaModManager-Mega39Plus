using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    // GameBanana Mod IDs are stable across title, author and version changes.
    internal sealed record SongPackRelease
    {
        internal const int GameId = 16522;
        internal const int CategoryId = 17345;
        public int Id { get; init; }
        public string Title { get; init; }
        public string Author { get; init; }
        public string Category { get; init; }
        public long Published { get; init; }
        public long Updated { get; init; }
        public string Version { get; init; }
        public string Description { get; init; }
        public string UpdateTitle { get; init; }
        public string Changes { get; init; }
        public PackRevision Previous { get; init; }
        public PackSource[] Sources { get; init; } = Array.Empty<PackSource>();

        [JsonIgnore] public string Page => $"https://gamebanana.com/mods/{Id}";
        [JsonIgnore] public bool HasUpdate => Updated > Published;
        [JsonIgnore] public string VersionLabel => String.IsNullOrWhiteSpace(Version) ? FormatDate(Updated) : Version;

        // Sorting, edits to descriptions and live download counters don't constitute a new release.
        [JsonIgnore] public string Stamp => String.Join("\n", new[] { Updated.ToString(CultureInfo.InvariantCulture), Version }
            .Concat(Sources.Select(s => s.Url).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)));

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

    internal sealed record PackSource(string Label, string Url, bool OnSite = false)
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);
        private static readonly Regex Links = new Regex(
            @"https?://[^\s<>""'\x60，。！？、【】（）]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex Tags = new Regex(@"<[^>]*>", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex Breaks = new Regex(@"<\s*(?:br\b|/p\b|/li\b|/h[1-6]\b)[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

        [JsonIgnore] public string Host => TryParse(Url, out var url) ? url.IdnHost : String.Empty;
        [JsonIgnore] public bool IsDrive => Host == "drive.google.com" || Host == "drive.usercontent.google.com";
        [JsonIgnore] public string Provider => IsDrive ? "Google Drive" : OnSite ? "GameBanana" : Host;
        [JsonIgnore] public string DisplayLabel => String.IsNullOrWhiteSpace(Label) ? Provider : Label;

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
                    yield return new PackSource(label, url.AbsoluteUri);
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
