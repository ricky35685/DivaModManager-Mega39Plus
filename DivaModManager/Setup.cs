using DivaModManager.UI;
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace DivaModManager
{
    public static class Setup
    {
        private const string Owner = "blueskythlikesclouds";
        private const string Repository = "DivaModLoader";
        private static int running;

        public static Task<bool> CheckForDMLUpdate(CancellationTokenSource cancellationToken) =>
            ConfigureAsync(null, null, false, cancellationToken);

        public static Task<bool> GenericAsync(string exe, string defaultPath) =>
            GenericAsync(exe, defaultPath, selectLocation: false);

        public static async Task<bool> GenericAsync(string exe, string defaultPath, bool selectLocation)
        {
            using var cancellation = new CancellationTokenSource();
            return await ConfigureAsync(exe, defaultPath, selectLocation, cancellation);
        }

        // Keep compatibility with callers of the old synchronous setup API. The
        // manager itself awaits GenericAsync and never blocks the WPF dispatcher.
        public static bool Generic(string exe, string defaultPath)
        {
            var setup = GenericAsync(exe, defaultPath);
            if (!setup.IsCompleted && Application.Current?.Dispatcher.CheckAccess() == true)
            {
                var frame = new DispatcherFrame();
                setup.GetAwaiter().OnCompleted(() => frame.Continue = false);
                Dispatcher.PushFrame(frame);
            }
            return setup.GetAwaiter().GetResult();
        }

        private static async Task<bool> ConfigureAsync(string exe, string defaultPath, bool selectLocation,
            CancellationTokenSource cancellation)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return await dispatcher.InvokeAsync(() => ConfigureAsync(exe, defaultPath, selectLocation, cancellation)).Task.Unwrap();

            if (Interlocked.Exchange(ref running, 1) != 0)
            {
                Global.logger?.WriteLine("已有加载器任务正在进行，请稍后再试。", LoggerType.Info);
                return false;
            }

            try
            {
                var token = cancellation.Token;
                token.ThrowIfCancellationRequested();
                var checking = exe == null;
                var game = Global.config.Configs[Global.config.CurrentGame];
                var launcher = checking ? game.Launcher : SelectLauncher(exe, defaultPath, game.Launcher, selectLocation);
                if (String.IsNullOrWhiteSpace(launcher))
                {
                    Global.logger?.WriteLine(checking ? "请先设置游戏目录。" : "已取消设置游戏目录。", LoggerType.Info);
                    return false;
                }

                var files = await Task.Run(() => new LoaderSetupFiles(launcher), token);
                var current = files.HasUsableLibrary && String.Equals(launcher, game.Launcher, StringComparison.OrdinalIgnoreCase)
                    ? game.ModLoaderVersion : null;
                string modsFolder = null;

                if (!checking && files.HasUsableLibrary && files.HasConfig)
                {
                    // An installed loader can be used offline, even when it was
                    // installed by hand and the manager doesn't know its version.
                    modsFolder = files.UseExisting();
                    Global.logger?.WriteLine("已读取本机的 DivaModLoader 和原有配置。", LoggerType.Info);
                }
                else
                {
                    var release = await LoaderSetupRelease.LatestAsync(Owner, Repository, token);
                    var version = LoaderSetupRelease.ParseVersion(release.TagName);
                    var installed = LoaderSetupRelease.ReadVersion(current);
                    if (files.HasConfig && installed != null && !LoaderSetupRelease.IsNewer(version, installed))
                    {
                        Global.logger?.WriteLine("DivaModLoader 已是最新版本。", LoggerType.Info);
                        return true;
                    }
                    var asset = release.Assets?.FirstOrDefault(a => LoaderSetupRelease.IsLoaderArchive(a.Name)) ??
                        throw new InvalidDataException("发布页未找到可用的 DivaModLoader 压缩包。");
                    if (files.HasLibrary)
                    {
                        var prompt = installed == null
                            ? $"无法确认现有 dinput8.dll 的版本。请先备份自定义文件。是否替换为 DivaModLoader {version}？"
                            : $"是否安装 DivaModLoader {version}？原有配置会保留。";
                        var dialog = new ChangelogBox(release, Repository, prompt, null, false, true);
                        dialog.ShowDialog();
                        if (!dialog.YesNo)
                        {
                            Global.logger?.WriteLine("已取消更新 DivaModLoader。", LoggerType.Info);
                            return false;
                        }
                    }

                    await LoaderSetupRelease.UsePackageAsync(asset, version, Owner, Repository,
                        "安装 DivaModLoader", cancellation, async (path, installToken) =>
                        {
                            modsFolder = await Task.Run(() => files.Install(path, installToken), installToken);
                        });
                    current = version.ToString();
                    Global.logger?.WriteLine($"已安装 DivaModLoader {current}。", LoggerType.Info);
                }

                // Record only successful installations, never a cancelled or
                // failed download. A manual update must not switch the library.
                if (!checking)
                {
                    game.Launcher = launcher;
                    game.ModsFolder = modsFolder;
                }
                game.ModLoaderVersion = current;
                Global.UpdateConfig();
                return true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Global.logger?.WriteLine("已取消安装 DivaModLoader。", LoggerType.Info);
                return false;
            }
            catch (Exception error)
            {
                Global.logger?.WriteLine($"无法完成加载器设置。{UserErrorMessage.From(error)}", LoggerType.Error);
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        }

        private static string FindLauncher(string exe, string defaultPath, string previous)
        {
            if (LoaderSetupFiles.IsLauncher(previous, exe))
                return previous;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 1761390");
                if (key?.GetValue("InstallLocation") is string folder)
                {
                    var registered = Path.Combine(folder, exe);
                    if (LoaderSetupFiles.IsLauncher(registered, exe))
                        return registered;
                }
            }
            catch (Exception error) when (ModLoader.IsConfigError(error))
            {
                Global.logger?.WriteLine($"无法从 Steam 注册信息读取游戏位置。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
            return LoaderSetupFiles.IsLauncher(defaultPath, exe) ? defaultPath : null;
        }

        private static string SelectLauncher(string exe, string defaultPath, string previous, bool selectLocation)
        {
            var candidate = FindLauncher(exe, defaultPath, previous);
            if (!selectLocation && candidate != null)
                return candidate;

            var dialog = new OpenFileDialog
            {
                DefaultExt = ".exe",
                Filter = $"游戏主程序 ({exe})|{exe}",
                Title = $"请在 Steam 游戏目录中选择 {exe}",
                InitialDirectory = candidate == null ? Global.assemblyLocation : Path.GetDirectoryName(candidate),
                FileName = exe,
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog() != true)
                return null;
            if (!LoaderSetupFiles.IsLauncher(dialog.FileName, exe))
                throw new InvalidDataException($"请选择正确的游戏主程序 {exe}。");
            return dialog.FileName;
        }
    }
}
