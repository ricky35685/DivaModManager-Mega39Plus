using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.SongPacks;
using Microsoft.Win32;

namespace DivaModManager.UI
{
    public partial class PackRepairWindow
    {
        private IReadOnlyList<Item> backups = Array.Empty<Item>();
        private IReadOnlyList<RepairSource> candidates;
        private string origin;

        private IReadOnlyList<Item> ReadBackups(CancellationToken token)
        {
            var result = new List<Item>();
            void TryAdd(string path, string title)
            {
                try
                {
                    var config = Path.Combine(path, "config.toml");
                    RepairTarget.Guard(target.Parent, config);
                    if (File.Exists(config))
                        result.Add(new Item(title, path, path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
            if (latest?.Record.Whole == true)
                TryAdd(latest.Backup, "上次重装前的完整备份  ·  " + latest.Summary);
            var root = Path.Combine(target.Parent, ".DivaModManager-Backups", "SongPacks");
            if (!Directory.Exists(root))
                return result;
            try
            {
                RepairTarget.Guard(target.Parent, root);
                foreach (var folder in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.Name))
                {
                    token.ThrowIfCancellationRequested();
                    if (result.Count >= 10)
                        break;
                    if (!folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        TryAdd(Path.Combine(folder.FullName, target.Folder), $"本地安装备份  ·  {folder.CreationTime:yyyy-MM-dd HH:mm}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            return result;
        }

        private async void Sources_Click(object sender, RoutedEventArgs e)
        {
            var previous = review;
            var stopping = StopCoversAsync();
            review = null;
            ShowSources();
            if (previous != null || candidates == null)
                await RunAsync("正在整理本地来源…", async (token, progress) =>
                {
                    await stopping;
                    if (previous != null)
                        await Task.Run(previous.Dispose);
                    if (candidates == null)
                        await FindSourcesAsync(false, progress, token);
                    else
                        SetStatus("已清理上次比较的临时文件。");
                });
        }

        private async void Online_Click(object sender, RoutedEventArgs e) =>
            await RunAsync("正在查找 GameBanana 和 Diva 云盘的完整包…",
                (token, progress) => FindSourcesAsync(true, progress, token));

        private async Task FindSourcesAsync(bool online, IProgress<string> progress, CancellationToken token)
        {
            candidates = await session.FindRepairsAsync(pack, online, progress, token);
            token.ThrowIfCancellationRequested();
            ShowSources();
            var issue = online && !String.IsNullOrWhiteSpace(session.Warning);
            SetStatus((issue ? session.Warning + "\n" : "") + (online ? "已查找发布页" : "已读取本地缓存") +
                $"   ·   {candidates.Count} 个下载来源   ·   {backups.Count} 个本地备份。请核对作者和版本。", issue);
        }

        private void ShowSources()
        {
            SetPage(Page.Sources, "选择完整曲包",
                "优先选择已安装的同一版本。可粘贴 Google Drive 或发布页链接，也可拖入 ZIP、7z、RAR 或含 config.toml 的目录。",
                "下一步只检查文件。可先试听，再决定补齐单个文件或整包重装。");
            var rows = (candidates ?? Array.Empty<RepairSource>()).Select(c => new Item(c.Title, c.Detail, c))
                .Concat(backups).ToArray();
            SourceList.ItemsSource = rows;
            if (rows.Length == 0)
            {
                Empty.Text = "尚未找到可用的完整包\n可联网查找、粘贴公开的 Google Drive 链接，或选择本地文件。";
                Empty.Visibility = Visibility.Visible;
            }
            else if (rows.Length == 1 && rows[0].Value is not RepairSource { Linked: false })
                SourceList.SelectedIndex = 0;
            UpdateSource();
        }

        private void SourceList_Changed(object sender, SelectionChangedEventArgs e) => UpdateSource();

        private void UpdateSource()
        {
            var value = (SourceList.SelectedItem as Item)?.Value;
            Proceed.Content = value is string ? "检查备份" :
                value is RepairSource remote && DriveLink.Parse(remote.Source.Url)?.IsFolder == true ?
                    "选择网盘文件…" : "下载并检查";
            Proceed.IsEnabled = value != null;
        }

        private async Task InspectSelectedAsync()
        {
            if (SourceList.SelectedItem is not Item row)
                return;
            if (row.Value is string path)
                await InspectLocalAsync(path);
            else if (row.Value is RepairSource remote)
                await DownloadAsync(PackDownloadLink.From(remote.Source, remote.Release), remote);
        }

        private async void PasteLink_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SongPackDialog(this, "指定修复来源",
                "粘贴公开的 Google Drive 文件或文件夹链接，或输入 GameBanana、Diva 云盘的发布页地址或编号（如 DMA 158）。\n\n下载后先检查，确认修复前不改动已安装的曲包。", "继续", "");
            if (dialog.ShowDialog() != true)
                return;
            if (DriveLink.Parse(dialog.Answer) is DriveLink link)
            {
                await DownloadAsync(new PackDownloadLink(link), null);
                return;
            }
            if (!PackPage.TryParse(dialog.Answer, out var id))
            {
                SetStatus("请粘贴 Google Drive 分享链接或支持的曲包发布页。", true);
                return;
            }
            await RunAsync("正在查找指定的曲包发布页…", async (token, _) =>
            {
                if (!session.Catalog.Releases.ContainsKey(id) || session.Catalog.Unavailable.Contains(id))
                    await session.LookupAsync(id, token);
                await session.ScanAsync(token, trackLocal: false);
                var matches = RepairSources.Find(pack, session.Rows, null, token, page: id);
                if (matches.Count == 0)
                    throw new InvalidDataException("此发布页没有可用的直接下载来源。请核对关联及作者说明，或粘贴公开 Google Drive 链接。");
                candidates = matches;
                ShowSources();
                SetStatus($"已选择 {PackPage.Label(id)}。请核对发布者及版本，选择完整包。");
            });
        }

        private async Task DownloadAsync(PackDownloadLink link, RepairSource remote)
        {
            await RunAsync("正在连接下载来源…", async (token, progress) =>
            {
                if (link == null)
                    throw new InvalidDataException("该来源不能直接下载，请改用其他完整包。");
                using var client = createClient();
                if (link.Drive?.IsFolder == true)
                {
                    SetStatus("正在读取 Google Drive 公开目录…");
                    link = new PackDownloadLink(await SongPackWindow.PickFileAsync(this, client, link.Drive, token,
                        pack.Name + "  ·  " + pack.Version, "下载并检查", RepairSources.IsRepairArchive));
                }
                token.ThrowIfCancellationRequested();
                SetStatus($"正在从 {link.Provider} 下载临时副本…");
                var transferring = true;
                var transfer = new Progress<PackTransferProgress>(value =>
                {
                    if (!transferring || operation?.Token != token || token.IsCancellationRequested)
                        return;
                    Activity.IsIndeterminate = value.Length is not > 0;
                    var percent = "";
                    if (value.Length is > 0)
                    {
                        Activity.Value = value.Received * 100.0 / value.Length.Value;
                        percent = $" / {StringConverters.FormatSize(value.Length.Value)}  ·  {Activity.Value:F1}%";
                    }
                    SetStatus((value.Retry > 0 ? $"正在续传（第 {value.Retry} 次）  ·  " : "") +
                        $"{value.Name}  ·  {StringConverters.FormatSize(value.Received)}{percent}  ·  " +
                        StringConverters.FormatSize((long)value.BytesPerSecond) + "/s");
                });
                using var archive = await client.DownloadAsync(link, library.Folder, description =>
                    Dispatcher.InvokeAsync(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        return Confirm("Google Drive 下载确认", description +
                            "\n\nGoogle Drive 无法扫描此文件。请核实来源。下载后先检查，确认前不会安装。", "继续下载");
                    }).Task, transfer, token);
                transferring = false;
                Activity.IsIndeterminate = true;
                token.ThrowIfCancellationRequested();
                if (!RepairSources.IsRepairArchive(archive.Name))
                    throw new InvalidDataException("下载的文件可能是补丁或安装说明，请更换完整包。");
                await CompareAsync(archive.FilePath, link.Provider + "  ·  " + archive.Name, remote, progress, token);
            });
        }

        private async void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择完整曲包或目录中的 config.toml",
                CheckFileExists = true,
                Filter = "完整曲包或曲包配置|*.zip;*.7z;*.rar;config.toml|压缩包|*.zip;*.7z;*.rar|曲包目录中的配置|config.toml"
            };
            if (dialog.ShowDialog(this) == true)
                await InspectLocalAsync(dialog.FileName);
        }

        private bool CanDrop(IDataObject data) => page == Page.Sources && operation == null && mounts != null &&
            data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: 1 };

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = CanDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (CanDrop(e.Data))
                await InspectLocalAsync(((string[])e.Data.GetData(DataFormats.FileDrop))[0]);
        }

        private Task InspectLocalAsync(string path) => RunAsync("正在检查本地来源…", (token, progress) =>
        {
            if (File.Exists(path) && Path.GetFileName(path).Equals("config.toml", StringComparison.OrdinalIgnoreCase))
                path = Path.GetDirectoryName(path);
            if (File.Exists(path) && !RepairSources.IsRepairArchive(Path.GetFileName(path)))
                throw new InvalidDataException("请选择完整的 ZIP、7z、RAR，或目录中的 config.toml。请勿使用补丁或下载说明。");
            return CompareAsync(path, Path.GetFileName(path), null, progress, token);
        });

        private async Task CompareAsync(string path, string label, RepairSource remote, IProgress<string> progress, CancellationToken token)
        {
            var comparison = await Task.Run(() => SongEditService.CompareRepairPack(target, pack, path, remote, progress, token), token);
            if (token.IsCancellationRequested)
            {
                comparison.Dispose();
                token.ThrowIfCancellationRequested();
            }
            origin = label;
            review = comparison;
            SetPage(Page.Compare, review.Incoming.Name + "  ·  " + review.Version,
                review.Delta + "\n" + origin,
                "预览图取自来源包。补齐仅处理勾选的文件，整包重装会替换本地改动。", review.Review());
            Reinstall.IsEnabled = review.CanReplace;
            Reinstall.ToolTip = review.CanReplace ? "将完整备份原曲包，确认后才替换。" : review.Blocked;
            SetItems(review.Assets.Select(asset => new Item($"PV {asset.PvId}    {SongName(asset.PvId)}    ·    {asset.Reason}",
                asset.RelativePath, asset, asset.PvId)), review.SameVersion ?
                    "没有确认可以单独补齐的文件。" : "版本不一致或未填写，无法单独补齐文件。");
            ShowTracks.Visibility = Show(review.Assets.Count > 0);
            ShowComparison(review.Assets.Count == 0);
            SetStatus("检查完成。仍未修改已安装的曲包。");
        }

        private void ShowTracks_Click(object sender, RoutedEventArgs e) =>
            ShowComparison(Differences.Visibility != Visibility.Visible);

        private void ShowComparison(bool tracks)
        {
            if (tracks && Differences.ItemsSource == null)
                Differences.ItemsSource = review.Tracks();
            ShowTracks.Content = tracks ? "返回补齐清单" : "重装差异";
            Empty.Visibility = Visibility.Collapsed;
            Differences.Visibility = Show(tracks);
            Changes.Visibility = ChoiceTools.Visibility = Proceed.Visibility = Show(!tracks);
            RuleText.Text = tracks
                ? "按 PV 对照重装前后曲目。将移除的歌曲显示本地图，其他显示来源图。"
                : "预览图取自来源包。补齐仅处理勾选的文件，整包重装会替换本地改动。";
        }

        private async void Listen_Click(object sender, RoutedEventArgs e)
        {
            await RunAsync("正在读取来源曲目…", async (token, _) =>
            {
                using var playlist = await Task.Run(() => PackPlaylist.Open(review.Incoming.Root, library.Folder, pack.Root, token), token);
                token.ThrowIfCancellationRequested();
                await new PackPlaylistWindow(this, playlist, origin).ShowPreviewAsync();
                SetStatus("已结束来源试听。仍未修改已安装的曲包。");
            });
        }
    }
}
