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

        internal static bool IsRemote(int key) => key != 0 && key != Int32.MinValue;

        internal static string Url(int key) => key < 0
            ? $"https://divamodarchive.com/post/{-key}" : $"https://gamebanana.com/mods/{key}";

        internal static string Label(int key) => key < 0 ? $"DMA #{-key}" : $"GameBanana #{key}";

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
}
