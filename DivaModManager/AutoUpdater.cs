using DivaModManager.UI;
using Onova;
using Onova.Models;
using Onova.Services;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    public class AutoUpdater
    {
        private static readonly Assembly ManagerAssembly = typeof(AutoUpdater).Assembly;
        private static readonly string Owner = Metadata("DmmUpdateOwner");
        private static readonly string Repository = Metadata("DmmUpdateRepository");
        private static int checking;

        internal static bool IsConfigured => !String.IsNullOrWhiteSpace(Owner) && !String.IsNullOrWhiteSpace(Repository);

        private static string Metadata(string key) => ManagerAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => key.Equals(attribute.Key, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

        // When hosted by 'dotnet xxx.dll', the process path points to the
        // system-wide runtime. An updater must never target that directory.
        internal static bool IsManagerExecutable(string location, string process) =>
            !String.IsNullOrWhiteSpace(location) && !String.IsNullOrWhiteSpace(process) &&
            Path.IsPathFullyQualified(process) && String.Equals(Path.GetFullPath(process),
                Path.GetFullPath(Path.Combine(location, "DivaModManager.exe")), StringComparison.OrdinalIgnoreCase);

        // This method is called only by the explicit manager update command.
        public static async Task<bool> CheckForDMMUpdate(CancellationTokenSource cancellationToken)
        {
            if (!IsConfigured)
            {
                Global.logger?.WriteLine("此版本未指定管理器更新仓库。", LoggerType.Info);
                return false;
            }
            if (Interlocked.Exchange(ref checking, 1) != 0)
            {
                Global.logger?.WriteLine("正在检查管理器更新，请稍后再试。", LoggerType.Info);
                return false;
            }

            try
            {
                var release = await LoaderSetupRelease.LatestAsync(Owner, Repository, cancellationToken.Token);
                var version = LoaderSetupRelease.ParseVersion(release.TagName);
                var preview = ManagerAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion.Split('+')[0].Contains('-') == true;
                if (!LoaderSetupRelease.IsNewer(version, ManagerAssembly.GetName().Version, preview))
                {
                    Global.logger?.WriteLine("模组管理器已是最新版本。", LoggerType.Info);
                    return false;
                }
                if (!IsManagerExecutable(Global.assemblyLocation, Environment.ProcessPath))
                    throw new InvalidDataException("请直接运行原目录中的 DivaModManager.exe 后再更新管理器。");
                var asset = release.Assets?.FirstOrDefault(a => LoaderSetupRelease.IsManagerArchive(a.Name)) ??
                    throw new InvalidDataException("发布页没有适用于 Windows x64 的管理器安装包。");
                var dialog = new ChangelogBox(release, "模组管理器",
                    $"是否安装模组管理器 {version}？下载完成后会重启管理器，请先保存更改。", null);
                dialog.ShowDialog();
                if (!dialog.YesNo)
                {
                    Global.logger?.WriteLine("已取消更新模组管理器。", LoggerType.Info);
                    return false;
                }

                await LoaderSetupRelease.UsePackageAsync(asset, version, Owner, Repository,
                    "更新模组管理器", cancellationToken, async (path, token) =>
                    {
                        using var manager = new UpdateManager(
                            AssemblyMetadata.FromAssembly(ManagerAssembly, Environment.ProcessPath),
                            new LocalPackageResolver(Path.GetDirectoryName(path), Path.GetFileName(path)),
                            new ZipExtractor());
                        await manager.PrepareUpdateAsync(version, cancellationToken: token);
                        token.ThrowIfCancellationRequested();
                        manager.LaunchUpdater(version);
                    }, release.Assets.FirstOrDefault(a =>
                        String.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)));
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Global.logger?.WriteLine("已取消更新模组管理器。", LoggerType.Info);
            }
            catch (Exception error)
            {
                Global.logger?.WriteLine($"管理器更新失败。{UserErrorMessage.From(error)}", LoggerType.Error);
            }
            finally
            {
                Interlocked.Exchange(ref checking, 0);
            }
            return false;
        }
    }
}
