using DivaModManager.SongPacks;
using DivaModManager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace DivaModManager
{
    public class ModDownloader
    {
        // Retain the original event entry points. The main window awaits the Task
        // variants so its busy state covers the download, validation and commit.
        public async void BrowserDownload(string game, GameBananaRecord record) => await BrowserDownloadAsync(game, record);
        public async void DMABrowserDownload(string game, DivaModArchivePost post) => await DMABrowserDownloadAsync(game, post);

        public Task BrowserDownloadAsync(string game, GameBananaRecord record) => RunAsync(async (main, mods) =>
        {
            if (record.IsSongPack && SongPackRelease.TryGetId(record.Link?.ToString(), out var id))
            {
                main.ShowSongPacks(id);
                return;
            }
            if (!Confirm(new DownloadWindow(record)))
                return;
            var metadata = ModTransferMetadata.From(record);
            var selected = ChooseBanana(main, record.AllFiles, record.AlternateFileSources, record.Title, metadata, false);
            if (selected != null)
                await TransferAsync(main, selected, mods, record.Title, metadata);
        });

        public Task DMABrowserDownloadAsync(string game, DivaModArchivePost post) => RunAsync(async (main, mods) =>
        {
            if (post.IsSongPack)
            {
                main.ShowSongPacks(-post.ID);
                return;
            }
            if (!Confirm(new DownloadWindow(post)))
                return;
            var selected = ChooseDiva(post);
            if (selected != null)
                await TransferAsync(main, selected, mods, post.Name, ModTransferMetadata.From(post));
        });

        public async void Download(string line, bool running)
        {
            try { await DownloadAsync(line); }
            finally { if (running) Application.Current?.Shutdown(); }
        }

        public Task DownloadAsync(string line) => RunAsync(async (main, mods) =>
        {
            var (page, fileId) = ModTransferPage.ParseProtocol(line);
            using var cancellation = new CancellationTokenSource();
            var wait = new ProgressBox(cancellation) { Title = "一键安装" };
            ModTransferResult result;
            try
            {
                wait.BeginProcessing("正在读取模组资料…", page.Label);
                wait.Show();
                var rows = await new ModTransferCatalog().LookupAsync([page], cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                result = rows[page];
            }
            finally { wait.Complete(); }

            if (result.Error != null)
                throw new InvalidDataException(result.Error);
            if (result.IsSongPack)
            {
                main.ShowSongPacks(page.PackKey);
                return;
            }
            if (result.Diva != null)
            {
                if (!Confirm(new DownloadWindow(result.Diva)))
                    return;
                var selected = ChooseDiva(result.Diva);
                if (selected != null)
                    await TransferAsync(main, selected, mods, result.Diva.Name, ModTransferMetadata.From(result.Diva));
                return;
            }

            var item = result.Banana;
            var requested = TransferDialog.FilesFor(item.Files)
                .FirstOrDefault(f => ModTransferPage.BananaFileId(f.FileUrl) == fileId)
                ?? throw new InvalidDataException("发布页已不提供所请求的文件，请重新选择下载。");
            if (Confirm(new DownloadWindow(item)))
                await TransferAsync(main, requested, mods, item.Title, ModTransferMetadata.From(item));
        });

        private static bool Confirm(DownloadWindow prompt)
        {
            prompt.ShowDialog();
            return prompt.YesNo;
        }

        private static string CurrentMods()
        {
            if (Global.config?.CurrentGame is string key && Global.config.Configs?.TryGetValue(key, out var game) == true &&
                Directory.Exists(game?.ModsFolder))
                return ModTransferInstaller.ModsPath(game.ModsFolder);
            throw new DirectoryNotFoundException("请先在「游戏设置」中指定游戏与模组目录。");
        }

        private static async Task RunAsync(Func<MainWindow, string, Task> operation)
        {
            try
            {
                var mods = CurrentMods();
                if (Application.Current?.MainWindow is MainWindow main)
                    await operation(main, mods);
            }
            catch (OperationCanceledException)
            {
                Global.logger?.WriteLine("已取消模组安装。", LoggerType.Info);
            }
            catch (Exception error)
            {
                ReportFailure(error, "安装模组失败");
            }
        }

        internal static void ReportFailure(Exception error, string caption)
        {
            var reason = UserErrorMessage.From(error);
            Global.logger?.WriteLine($"{caption}。{reason}", LoggerType.Error);
            ManagerPrompt.Show(reason, caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        internal static TransferFile ChooseDiva(DivaModArchivePost post)
        {
            var files = TransferDialog.FilesFor(post);
            if (files.Count == 0)
                throw new InvalidDataException("Diva 云盘未提供可下载的文件，请查看发布页。");
            if (files.Count == 1)
                return files[0];
            var picker = new UpdateFileBoxDMA(post);
            picker.ShowDialog();
            return files.FirstOrDefault(f => f.FileUrl == picker.chosenFileUrl && f.FileName == picker.chosenFileName);
        }

        internal static TransferFile ChooseBanana(MainWindow main, List<GameBananaItemFile> files,
            List<GameBananaAlternateFileSource> alternatives, string title, Metadata metadata, bool updating)
        {
            var direct = TransferDialog.FilesFor(files);
            var mirrors = alternatives?.Where(f => PackSource.IsWebUrl(f?.Url)).ToList() ?? [];
            if (mirrors.Count == 0)
            {
                if (direct.Count == 0)
                    throw new InvalidDataException("GameBanana 未提供可下载的文件，请查看发布页。");
                if (direct.Count == 1)
                    return direct[0];
                var picker = new UpdateFileBox(files, title);
                picker.ShowDialog();
                return direct.FirstOrDefault(f => f.FileUrl.AbsoluteUri == picker.chosenFileUrl && f.FileName == picker.chosenFileName);
            }

            var choices = direct.Select(f => new PackOption(f.FileName,
                String.Join("  ·  ", new[] { "GameBanana", f.Info, f.Description, f.ContainsExe ? "包含可执行文件" : null }
                    .Where(value => !String.IsNullOrWhiteSpace(value))), f)).ToList();
            foreach (var source in mirrors)
            {
                if (DriveLink.Parse(source.Url.AbsoluteUri) is DriveLink drive)
                    choices.Add(new PackOption(source.DisplayDescription, drive.IsFolder ? "Google Drive 文件夹" : "Google Drive 文件",
                        new TransferFile(title, source.Url), drive.IsFolder ? "选择文件" : "下载"));
            }
            choices.Add(new PackOption("查看所有备用地址", "在浏览器中查看作者提供的其他下载方式", null, "查看地址"));
            var dialog = new SongPackDialog(main, "选择模组来源", title, updating ? "下载并更新" : "下载并安装",
                options: choices, requireSelection: true);
            if (dialog.ShowDialog() != true)
                return null;
            if (dialog.Selected is TransferFile file)
                return file;
            new AltLinkWindow(mirrors, title, Global.config.CurrentGame, metadata.homepage?.AbsoluteUri, updating).ShowDialog();
            return null;
        }

        internal static async Task TransferAsync(MainWindow main, TransferFile file, string mods,
            string title, Metadata metadata, string target = null, byte[] previous = null)
        {
            using var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var progress = new ProgressBox(cancellation) { Title = target == null ? "安装模组" : "更新模组" };
            try
            {
                progress.Report(new DownloadProgress(0, 0, 0, file.FileName));
                progress.Show();
                using var archive = await ModTransferArchive.DownloadAsync(file, mods, metadata, progress, token);
                token.ThrowIfCancellationRequested();
                progress.BeginProcessing("正在解压并检查模组…", archive.Name);
                var stage = await Task.Run(() => ModTransferInstaller.Prepare([archive.FilePath], mods, title, token), token);
                try
                {
                    var hasPrograms = file.ContainsExe || await Task.Run(() => stage.ContainsPrograms(token), token);
                    token.ThrowIfCancellationRequested();
                    if (hasPrograms && ManagerPrompt.Show(progress,
                        $"「{archive.Name}」包含插件、可执行文件或脚本。加载模组时可能运行其中的代码。请只安装可信来源的文件。\n\n是否继续？",
                        "确认模组来源", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        Global.logger?.WriteLine("已取消安装，未改动本地模组。", LoggerType.Info);
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    if (!String.Equals(CurrentMods(), mods, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("模组目录已切换，请核对设置后重新安装。");
                    var watch = main.RepairWatcher();
                    progress.BeginProcessing(target == null ? "正在安装模组…" : "正在备份并更新模组…", title);
                    watch(true);
                    try
                    {
                        if (target == null)
                        {
                            var added = await Task.Run(() => stage.InstallNew(metadata, token), token);
                            Global.logger?.WriteLine("已安装模组 " + String.Join("、", added.Select(Path.GetFileName)), LoggerType.Info);
                        }
                        else
                        {
                            var backup = await Task.Run(() => stage.Replace(target, previous, metadata, token), token);
                            Global.logger?.WriteLine($"已更新「{title}」，原模组已备份至 {backup}。", LoggerType.Info);
                        }
                    }
                    finally
                    {
                        watch(false);
                        try { await main.ReadRowsAsync(); }
                        catch (Exception error) when (ModLoader.IsConfigError(error))
                        {
                            Global.logger?.WriteLine($"无法刷新本地模组列表。{UserErrorMessage.From(error)}", LoggerType.Warning);
                        }
                    }
                }
                finally { await Task.Run(stage.Dispose); }
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested && ex is TaskCanceledException)
            {
                throw new IOException("下载服务器长时间没有响应，请稍后重试。", ex);
            }
            finally { progress.Complete(); }
        }
    }
}
