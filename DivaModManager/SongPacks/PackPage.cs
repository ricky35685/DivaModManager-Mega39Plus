using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DivaModManager.SongPacks
{
    // Keep existing GameBanana keys and tracking.json files intact. Reserve zero
    // for unlinked local folders and negative keys for Diva Mod Archive posts.
    internal static class PackPage
    {
        private static readonly Regex DmaPath = new(@"^/(?:posts?|api/v1/posts)/([0-9]+)(?:/download/[0-9]+)?/?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        private static readonly Regex DmaNumber = new(@"^dma\s*[:#]?\s*([0-9]+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        private static readonly Regex InputNumber = new(
            @"^(?:(?<diva>diva\s*云盘|dma)|香蕉网|gamebanana|gb)\s*[:：#＃]?\s*(?<id>[0-9]+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        internal static bool IsRemote(int key) => key != 0 && key != Int32.MinValue;

        internal static string Url(int key) => key < 0
            ? $"https://divamodarchive.com/post/{-key}" : $"https://gamebanana.com/mods/{key}";

        internal static string Label(int key) => key < 0 ? $"DMA #{-key}" : $"GameBanana #{key}";

        // Localized aliases are for keyboard input only. Do not loosen the URL or
        // on-disk metadata parser used to decide which pack can be replaced.
        internal static bool TryParseInput(string text, out int key)
        {
            key = 0;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 4096)
                return false;
            text = text.Trim();
            var match = InputNumber.Match(text);
            if (!match.Success)
                return TryParse(text, out key);
            if (!Int32.TryParse(match.Groups["id"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) || number <= 0)
                return false;
            key = match.Groups["diva"].Success ? -number : number;
            return true;
        }

        internal static bool TryParse(string text, out int key)
        {
            if (SongPackRelease.TryGetId(text, out key))
                return true;
            key = 0;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 4096)
                return false;
            text = text.Trim();
            var match = DmaNumber.Match(text);
            if (!match.Success)
            {
                if (text.StartsWith("divamodarchive.com/", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("www.divamodarchive.com/", StringComparison.OrdinalIgnoreCase))
                    text = "https://" + text;
                if (!PackSource.TryParse(text, out var url) || !url.IsDefaultPort ||
                    url.IdnHost is not ("divamodarchive.com" or "www.divamodarchive.com"))
                    return false;
                match = DmaPath.Match(url.AbsolutePath);
            }
            if (!match.Success || !Int32.TryParse(match.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) || id <= 0)
                return false;
            key = -id;
            return true;
        }
    }

    // Parse the address once per keystroke, not for every visible release.
    internal readonly record struct PackQuery
    {
        internal string Text { get; }
        internal int PageId { get; }
        internal bool Empty => String.IsNullOrEmpty(Text);

        internal PackQuery(string value)
        {
            Text = value?.Trim() ?? String.Empty;
            PageId = PackPage.TryParseInput(Text, out var key) ? key : 0;
        }
    }
}
