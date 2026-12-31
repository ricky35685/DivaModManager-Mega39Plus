using DivaModManager.SongPacks;
using DivaModManager.UI;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    // An ordinary mod may be smaller than a song or have "patch" in its title.
    // Share the Drive transfer client, but apply mod-specific checks to site files.
    internal sealed class ModTransferArchive : IDisposable
    {
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(60) };
        private readonly PackArchive driveArchive;
        internal string FilePath { get; private set; }
        internal string Name { get; }
        internal string ReportedName { get; private init; }

        private ModTransferArchive(string path, string name, PackArchive driveArchive = null)
        {
            FilePath = path;
            Name = name;
            this.driveArchive = driveArchive;
        }

        internal static async Task<ModTransferArchive> DownloadAsync(TransferFile file, string mods,
            Metadata metadata, ProgressBox box, CancellationToken token)
        {
            var drive = DriveLink.Parse(file.FileUrl.AbsoluteUri);
            if (drive == null)
                return await DownloadDirectAsync(Client, file, mods, metadata, box, token);

            using var client = new PackDownloadClient();
            if (drive.IsFolder)
                drive = await SongPackWindow.PickFileAsync(box, client, drive, token, file.FileName, "下载并安装");
            token.ThrowIfCancellationRequested();
            var progress = new Progress<PackTransferProgress>(p =>
                box.Report(new DownloadProgress(p.Length is > 0 ? (float)p.Received / p.Length.Value : 0,
                    p.Received, p.Length ?? 0, p.Name)));
            var archive = await client.DownloadAsync(new PackDownloadLink(drive), mods,
                text => box.Dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var dialog = new SongPackDialog(box, "确认下载", text + "\n\nGoogle Drive 无法扫描此文件。请仅下载可信的完整模组。",
                        "继续下载");
                    dialog.Accept.IsDefault = false;
                    return dialog.ShowDialog() == true;
                }).Task, progress, token);
            return new ModTransferArchive(archive.FilePath, archive.Name, archive);
        }

        private static bool IsAllowed(Uri uri, Metadata metadata, Uri original)
        {
            if (!PackSource.IsWebUrl(uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort)
                return false;
            if (metadata.id is > 0)
            {
                if (uri.IdnHost == "pixeldrain.com")
                    return uri.AbsolutePath.StartsWith("/api/file/", StringComparison.Ordinal) ||
                        uri.AbsolutePath.StartsWith("/api/filesystem/", StringComparison.Ordinal);
                return uri.IdnHost == "divamodarchive.com" && uri.AbsolutePath == original.AbsolutePath &&
                    uri.AbsolutePath.Contains("/download/", StringComparison.Ordinal) &&
                    PackPage.TryParse(uri.AbsoluteUri, out var key) && key == -metadata.id;
            }
            return uri.IdnHost == "files.gamebanana.com" ||
                ModTransferPage.BananaFileId(uri) > 0 && uri.AbsolutePath == original.AbsolutePath;
        }

        internal static async Task<ModTransferArchive> DownloadDirectAsync(HttpClient client, TransferFile file,
            string mods, Metadata metadata, IProgress<DownloadProgress> progress, CancellationToken token)
        {
            client ??= Client;
            var parent = Path.GetDirectoryName(ModTransferInstaller.ModsPath(mods));
            var url = file.FileUrl;
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsAllowed(url, metadata, file.FileUrl))
                    throw new InvalidDataException("下载地址与发布站点不符，请从发布页核对文件。");
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.RedirectKeepVerb or
                    HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
                {
                    if (response.Headers.Location == null || !Uri.TryCreate(url, response.Headers.Location, out url))
                        throw new InvalidDataException("下载站点未提供有效的跳转地址。");
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length &&
                    Path.GetPathRoot(parent) is string drive && !drive.StartsWith(@"\\") &&
                    new DriveInfo(drive).AvailableFreeSpace < length)
                    throw new IOException("模组所在磁盘空间不足，无法下载完整文件。");

                // A remote name is just a label. The path and suffix are determined locally.
                var temporary = Path.Combine(parent, ".dmm-mod-download-" + Guid.NewGuid().ToString("N"));
                var disposition = response.Content.Headers.ContentDisposition;
                var archive = new ModTransferArchive(temporary, file.FileName)
                {
                    ReportedName = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"')
                };
                var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    string extension;
                    await using (output)
                    {
                        await HttpClientExtensions.ReceiveAsync(response, output, file.FileName, progress, token,
                            PackArchive.MaximumBytes).ConfigureAwait(false);
                        output.Position = 0;
                        var header = new byte[8];
                        await output.ReadExactlyAsync(header, token).ConfigureAwait(false);
                        extension = PackArchive.Extension(header);
                    }
                    token.ThrowIfCancellationRequested();
                    var named = Path.GetExtension(file.FileName).ToLowerInvariant();
                    if (named is ".zip" or ".rar" or ".7z" && named != extension)
                        throw new InvalidDataException("下载文件的格式与扩展名不一致，请核对发布页。");
                    File.Move(temporary, temporary + extension);
                    archive.FilePath = temporary + extension;
                    return archive;
                }
                catch
                {
                    archive.Dispose();
                    throw;
                }
            }
            throw new InvalidDataException("下载跳转次数过多，请稍后重试。");
        }

        public void Dispose()
        {
            if (driveArchive != null)
                driveArchive.Dispose();
            else
            {
                try { File.Delete(FilePath); }
                catch (Exception ex) when (ModLoader.IsConfigError(ex))
                {
                    Global.logger?.WriteLine($"临时下载文件未能清理。{FilePath}", LoggerType.Warning);
                }
            }
        }
    }
}
