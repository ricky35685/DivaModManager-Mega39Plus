using System;
using System.Text.RegularExpressions;
using System.Web;

namespace DivaModManager.SongPacks
{
    // Never request an arbitrary URL from a post. Only the item ID and its share key
    // are needed to build a fresh public Google Drive request.
    internal sealed record DriveLink(string Id, string ResourceKey, bool IsFolder)
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
        private static readonly Regex FilePath = new(
            @"^/file/(?:u/[0-9]+/)?d/([\w-]+)(?:/view|/preview|/edit)?/?$", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex FolderPath = new(
            @"^/(?:drive/)?(?:u/[0-9]+/)?folders/([\w-]+)/?$", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex Token = new(@"^[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex PartialPack = new(
            @"(?:^|[^a-z])(?:patch(?:es)?|hot[ _-]?fix|delta|incremental|updater|update[ _-]+(?:package|only|from|files?|patch)|(?:update[ _-]+)?v?\d+(?:\.\d+)+[ _-]+to[ _-]+v?\d+)(?:$|[^a-z])|增量|补丁|補丁|更新[包檔]|差分",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

        internal static bool LooksPartial(string label) => !String.IsNullOrEmpty(label) && PartialPack.IsMatch(label);

        internal static bool IsDriveHost(string host) =>
            host is "drive.google.com" or "drive.usercontent.google.com" or "docs.google.com";

        internal static DriveLink Parse(string address)
        {
            if (!PackSource.TryParse(address, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                !url.IsDefaultPort || !IsDriveHost(url.IdnHost))
                return null;
            var query = HttpUtility.ParseQueryString(url.Query);
            var key = query["resourcekey"];
            if (key != null && !Token.IsMatch(key))
                return null;

            var path = url.AbsolutePath;
            var folder = false;
            string id;
            if (url.IdnHost == "drive.usercontent.google.com")
            {
                if (path != "/download")
                    return null;
                id = query["id"];
            }
            else if (path is "/uc" or "/open" or "/folderview" or "/embeddedfolderview")
            {
                folder = path is "/folderview" or "/embeddedfolderview";
                id = query["id"];
            }
            else
            {
                var match = FilePath.Match(path);
                if (!match.Success)
                {
                    folder = true;
                    match = FolderPath.Match(path);
                }
                if (!match.Success || query["id"] != null)
                    return null;
                id = match.Groups[1].Value;
            }
            return id != null && Token.IsMatch(id) ? new DriveLink(id, key, folder) : null;
        }

        internal Uri RequestUri => new Uri((IsFolder
            ? $"https://drive.google.com/embeddedfolderview?id={Id}"
            : $"https://drive.usercontent.google.com/download?id={Id}&export=download") +
            (ResourceKey == null ? "" : "&resourcekey=" + ResourceKey));
    }
}
