using Octokit;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    // Both update paths use GitHub releases. No network request is made until
    // setup needs a loader or the user explicitly asks to check for updates.
    internal static class LoaderSetupRelease
    {
        private static readonly GitHubClient GitHub = new(new ProductHeaderValue("DivaModManager"));
        private static readonly HttpClient Http = new();

        internal static async Task<Release> LatestAsync(string owner, string repo, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await GitHub.Repository.Release.GetLatest(owner, repo).WaitAsync(TimeSpan.FromSeconds(30), token);
            }
            catch (RateLimitExceededException error)
            {
                throw new HttpRequestException("已达到 GitHub 的请求上限。", error, HttpStatusCode.TooManyRequests);
            }
            catch (ApiException error)
            {
                throw new HttpRequestException("无法读取 GitHub 发布页。", error, error.StatusCode);
            }
        }

        internal static Version ParseVersion(string tag) =>
            ReadVersion(tag) ?? throw new InvalidDataException("无法识别发布版本号，请到发布页核对。");

        internal static Version ReadVersion(string tag)
        {
            var value = tag?.Trim();
            if (!String.IsNullOrEmpty(value) && value[0] is 'v' or 'V')
                value = value[1..];
            if (String.IsNullOrEmpty(value) || value.Any(c => !Char.IsAsciiDigit(c) && c != '.') ||
                !Version.TryParse(value, out var version))
                return null;
            return version;
        }

        internal static bool IsNewer(Version available, Version installed, bool installedPreview = false)
        {
            static Version Normalize(Version number) =>
                new(number.Major, number.Minor, Math.Max(0, number.Build), Math.Max(0, number.Revision));
            var difference = Normalize(available).CompareTo(Normalize(installed));
            return difference > 0 || difference == 0 && installedPreview;
        }

        internal static bool IsLoaderArchive(string name) =>
            name != null && (name.Equals("DivaModLoader.7z", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("DivaModLoader.zip", StringComparison.OrdinalIgnoreCase));

        internal static bool IsManagerArchive(string name) =>
            !String.IsNullOrEmpty(name) && name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("symbols", StringComparison.OrdinalIgnoreCase);

        internal static void CheckSource(string url, string owner, string repository)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                !uri.AbsolutePath.StartsWith($"/{owner}/{repository}/releases/download/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载地址与指定的 GitHub 发布仓库不符，已停止更新。");
        }

        internal static async Task UsePackageAsync(ReleaseAsset asset, Version version, string owner, string repo,
            string title, CancellationTokenSource cancellation, Func<string, CancellationToken, Task> install,
            ReleaseAsset checksums = null)
        {
            CheckSource(asset.BrowserDownloadUrl, owner, repo);
            if (checksums != null)
                CheckSource(checksums.BrowserDownloadUrl, owner, repo);
            var token = cancellation.Token;
            token.ThrowIfCancellationRequested();

            // A dedicated directory keeps partial downloads and older packages
            // out of Onova's version lookup, even if an earlier run crashed.
            var box = new ProgressBox(cancellation) { Title = title };
            var folder = Directory.CreateTempSubdirectory("DivaModManager-");
            string path = Path.Combine(folder.FullName, version + Path.GetExtension(asset.Name));
            try
            {
                box.Report(new DownloadProgress(0, 0, asset.Size, asset.Name));
                box.Show();
                await using (var file = new FileStream(path, System.IO.FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    using var response = await Http.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
                    await HttpClientExtensions.ReceiveAsync(response, file, asset.Name, box, token,
                        asset.Size > 0 ? asset.Size : 1024L * 1024 * 1024);
                    token.ThrowIfCancellationRequested();
                    if (file.Length == 0 || asset.Size > 0 && file.Length != asset.Size)
                        throw new InvalidDataException("下载的文件大小与发布页不符，请重新下载。");
                    if (checksums != null)
                    {
                        box.BeginProcessing("正在核对安装包的 SHA-256…", asset.Name);
                        using var manifest = new MemoryStream();
                        using var result = await Http.GetAsync(checksums.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
                        await HttpClientExtensions.ReceiveAsync(result, manifest, checksums.Name, null, token, 128 * 1024);
                        file.Position = 0;
                        await VerifyChecksumAsync(file, asset.Name, Encoding.UTF8.GetString(manifest.ToArray()), token);
                    }
                }
                box.BeginProcessing("正在检查并准备安装…", asset.Name);
                await install(path, token);
            }
            finally
            {
                box.Complete();
                try
                {
                    File.Delete(path);
                    folder.Delete();
                }
                catch (Exception error) when (ModLoader.IsConfigError(error))
                {
                    Global.logger?.WriteLine($"无法清理临时下载目录 {folder.FullName}。{UserErrorMessage.From(error)}", LoggerType.Warning);
                }
            }
        }

        internal static async Task VerifyChecksumAsync(Stream package, string name, string manifest, CancellationToken token)
        {
            string expected = null;
            foreach (var line in manifest.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries))
            {
                if (line.Length < 66 || !Char.IsWhiteSpace(line[64]) ||
                    !line[64..].TrimStart().TrimStart('*').Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (expected != null)
                    throw new InvalidDataException("发布页提供了重复的校验值，已停止更新。");
                expected = line[..64];
            }
            if (expected == null)
                throw new InvalidDataException("发布页的校验清单中没有当前安装包，已停止更新。");
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(package, token));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包与发布页的 SHA-256 校验值不一致，已停止更新。");
        }
    }
}
