using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Web;

namespace DivaModManager.SongPacks
{
    internal sealed class PackDownloadLink
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
        private static readonly Regex BananaFile = new(@"^/dl/[0-9]+$", RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex DivaFile = new(@"^/api/v1/posts/[0-9]+/download/[0-9]+$",
            RegexOptions.CultureInvariant, Timeout);
        private static readonly Regex PixelFile = new(@"^/api/(?:file|filesystem)/[A-Za-z0-9_-]+/?$",
            RegexOptions.CultureInvariant, Timeout);

        internal DriveLink Drive { get; }
        internal Uri Address { get; }
        internal string Provider => Drive != null ? "Google Drive" : IsDiva ? "Diva 云盘" : "GameBanana";
        internal bool IsDiva => Address.IdnHost == "divamodarchive.com";
        internal string FileName { get; }
        internal long? Size { get; }

        internal PackDownloadLink(DriveLink drive)
        {
            Drive = drive ?? throw new ArgumentNullException(nameof(drive));
            Address = drive.RequestUri;
        }

        private PackDownloadLink(Uri address, string name, long? size)
        {
            Address = address;
            FileName = name;
            Size = size;
        }

        internal static PackDownloadLink From(PackSource source, SongPackRelease release)
        {
            if (source == null || release == null || DriveLink.LooksPartial(source.Label))
                return null;
            if (DriveLink.Parse(source.Url) is DriveLink drive)
                return new PackDownloadLink(drive);
            if (!source.OnSite || !PackSource.TryParse(source.Url, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.Query != "" || url.Fragment != "" ||
                source.IsSmallFile)
                return null;
            // Version 1.6 preview 1 stored the GB filename in the display label.
            var name = source.FileName ?? source.DisplayLabel.Split("  ·  ")[0];
            if (DriveLink.LooksPartial(name) || Path.GetExtension(name).ToLowerInvariant() is not (".zip" or ".7z" or ".rar"))
                return null;
            if (url.IdnHost == "gamebanana.com" && BananaFile.IsMatch(url.AbsolutePath) &&
                (release.Id > 0 || release.MirrorId > 0))
                return new PackDownloadLink(url, name, source.Size);
            if (url.IdnHost == "divamodarchive.com" && DivaFile.IsMatch(url.AbsolutePath) &&
                PackPage.TryParse(source.Url, out var id) && release.MatchesId(id))
                return new PackDownloadLink(url, name, source.Size);
            return null;
        }

        internal Uri Redirect(Uri origin, Uri location)
        {
            if (location == null || !Uri.TryCreate(origin, location, out var target) ||
                target.Scheme != Uri.UriSchemeHttps || !target.IsDefaultPort || target.UserInfo.Length != 0)
                throw new InvalidDataException("下载来源返回了不安全的跳转地址，已停止下载。");
            var host = target.IdnHost;
            bool allowed;
            if (Drive != null)
            {
                if (host is "accounts.google.com" or "consent.google.com")
                    throw new InvalidDataException(DrivePage.NoAccess);
                allowed = Drive.IsFolder
                    ? host == "drive.google.com" && target.AbsolutePath == "/embeddedfolderview"
                    : host == "drive.usercontent.google.com" && target.AbsolutePath == "/download" ||
                      host is "drive.google.com" or "docs.google.com" && target.AbsolutePath == "/uc" ||
                      host.EndsWith("-docs.googleusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                      host == "drive.googleusercontent.com";
                if (HttpUtility.ParseQueryString(target.Query)["id"] is string id && id != Drive.Id)
                    allowed = false;
            }
            else if (IsDiva)
                allowed = host == "pixeldrain.com" && PixelFile.IsMatch(target.AbsolutePath) ||
                    host == "divamodarchive.com" && target.AbsolutePath == Address.AbsolutePath;
            else
                allowed = host == "files.gamebanana.com" ||
                    host == "gamebanana.com" && target.AbsolutePath == Address.AbsolutePath;
            if (!allowed)
                throw new InvalidDataException("下载跳转目标与所选来源不符，已停止下载。请核对发布页。");
            return target;
        }
    }
}
