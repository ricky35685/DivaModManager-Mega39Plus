using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
        private readonly Func<PackDownloadClient> downloadClientFactory;

        private sealed class SourceItem
        {
            internal SourceItem(PackSource source, SongPackRow row)
            {
                Source = source;
                Link = PackDownloadLink.From(source, row.Release);
                var partial = DriveLink.LooksPartial(source.Label);
                CanDownload = row.Locals.Length <= 1 && Link != null;
                Action = Link?.Drive?.IsFolder == true ? "选择文件" : InstallAction(row);
                Provider = source.Provider + (Link?.Drive?.IsFolder == true ? "  ·  文件夹" :
                    source.IsSmallFile ? "  ·  小文件，请查看作者说明" : partial ? "  ·  疑似补丁" : "") +
                    (source.OlderThan(row.Release) && !String.IsNullOrWhiteSpace(source.SourceVersion)
                        ? "  ·  " + source.SourceVersion : "") +
                    (source.SourceUpdated > 0 ? "  ·  " + SongPackRelease.FormatDate(source.SourceUpdated) : "");
                Label = source.IsSmallFile && source.FileName != null ? source.FileName :
                    source.DisplayLabel.Equals(source.Provider, StringComparison.OrdinalIgnoreCase) ? "" : source.DisplayLabel;
                DownloadTip = row.Installed
                    ? $"下载完整包并替换「{row.Local?.Folder}」。将保留启用状态，旧目录与本地改动会完整备份。"
                    : "下载并安装这个完整曲包。请只选择可信的来源。";
            }

            public PackSource Source { get; }
            public PackDownloadLink Link { get; }
            public string Label { get; }
            public string Provider { get; }
            public string Action { get; }
            public string BrowserTip => "用浏览器打开并加入待导入\n" + Source.Url;
            public string DownloadTip { get; }
            public bool CanDownload { get; }
            public Visibility LabelVisibility => Show(!String.IsNullOrWhiteSpace(Label));
            public Visibility DownloadVisibility => Show(CanDownload);
        }

        private static string InstallAction(SongPackRow row) => !row.Installed ? "下载并安装" :
            row.Release.MatchesStamp(row.Receipt?.Revision.Stamp) ? "重新安装" : "下载并更新";

        private async void Download_Click(object sender, RoutedEventArgs e) => await DownloadAsync(sender, preview: false);
        private async void DownloadPreview_Click(object sender, RoutedEventArgs e) => await DownloadAsync(sender, preview: true);

        private async Task DownloadAsync(object sender, bool preview)
        {
            if (!CanImport() || sender is not Button { DataContext: SourceItem { CanDownload: true } item })
                return;
            var row = Selected;
            StartOperation(item.Link.Drive?.IsFolder == true ? "正在读取 Google Drive 公开文件夹…" : $"正在连接 {item.Provider}…");
            var current = operation;
            var token = current.Token;
            var transferring = true;
            try
            {
                using var client = downloadClientFactory();
                var file = item.Link.Drive?.IsFolder == true
                    ? new PackDownloadLink(await PickFileAsync(this, client, item.Link.Drive, token,
                        $"{row.Title}  ·  {row.RemoteText}", preview ? "下载试听" : InstallAction(row))) : item.Link;
                token.ThrowIfCancellationRequested();
                Status(preview ? $"正在连接 {file.Provider}，仅下载到临时目录供试听…" :
                    $"正在连接 {file.Provider}，完成后将自动核对完整包…");
                RefreshButton.Content = "取消下载";
                var progress = new Progress<PackTransferProgress>(value =>
                {
                    if (transferring && current == operation && !token.IsCancellationRequested)
                        ShowTransfer(value, preview);
                });
                using var archive = await client.DownloadAsync(file, session.ModsFolder,
                    description => Dispatcher.InvokeAsync(() => ConfirmDriveWarning(row, description, token, preview)).Task, progress, token);
                transferring = false;
                EndTransfer();
                token.ThrowIfCancellationRequested();
                if (preview && !await PreviewAsync(archive.FilePath, $"{file.Provider}  ·  {archive.Name}", row, true))
                    return;
                token.ThrowIfCancellationRequested();
                Status("正在解包、检查歌曲文件和 PV ID…");
                await InstallAsync(row, archive.FilePath, item.Source, archive.Name);
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                transferring = false;
                EndTransfer();
                EndOperation();
            }
        }

        private bool ConfirmDriveWarning(SongPackRow row, string description, CancellationToken token, bool preview)
        {
            token.ThrowIfCancellationRequested();
            var message = row.Title + (String.IsNullOrWhiteSpace(description) ? "" : "\n" + description) +
                "\n\nGoogle Drive 无法扫描此文件。请只继续下载你信任的完整包。" +
                (preview ? "\n仅下载到临时目录供试听。确认安装后才会改动 Mods。" :
                    row.Installed ? $"\n校验通过后将备份并更新「{row.Local.Folder}」。" : "\n校验通过后将自动安装。");
            var dialog = new SongPackDialog(this, "Google Drive 下载确认", message, "继续下载");
            dialog.Accept.IsDefault = false;
            return dialog.ShowDialog() == true;
        }

        internal static async Task<DriveLink> PickFileAsync(Window owner, PackDownloadClient client, DriveLink folder,
            CancellationToken token, string title, string action, Func<string, bool> accepts = null)
        {
            var parents = new Stack<(string Name, IReadOnlyList<DriveEntry> Items)>();
            var name = "Google Drive";
            var entries = await client.ListAsync(folder, token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var options = new List<PackOption>();
                if (parents.Count > 0)
                    options.Add(new PackOption("↑  上一级", parents.Peek().Name, "back", "返回"));
                foreach (var entry in entries)
                {
                    if (!entry.Link.IsFolder && accepts?.Invoke(entry.Name) == false)
                        continue;
                    options.Add(new PackOption(entry.Name, (entry.Link.IsFolder ? "文件夹" : "压缩包") +
                        (entry.Modified.Length > 0 ? "  ·  " + entry.Modified : ""), entry,
                        entry.Link.IsFolder ? "打开文件夹" : action));
                }
                if (options.Count == 0)
                    throw new InvalidDataException("文件夹未列出可安装的完整压缩包。请检查分享权限，或添加具体文件的分享链接。");
                var dialog = new SongPackDialog(owner, "选择完整曲包", $"{name}\n{title}\n" +
                    (!options.Any(item => item.Value is DriveEntry) ? "此目录中没有可用的完整包。" :
                    "仅列出公开子目录和 ZIP、7z、RAR，已隐藏明确标为补丁的文件。请按作者说明选择版本。"),
                    "选择文件", "", options, requireSelection: true, noMatches: "没有匹配的压缩包或子文件夹。");
                if (dialog.ShowDialog() != true)
                    throw new OperationCanceledException(token);
                if (dialog.Selected is not DriveEntry selected)
                {
                    (name, entries) = parents.Pop();
                    continue;
                }
                if (!selected.Link.IsFolder)
                    return selected.Link;
                parents.Push((name, entries));
                name = selected.Name;
                entries = await client.ListAsync(selected.Link, token);
            }
        }

        private void ShowTransfer(PackTransferProgress value, bool preview)
        {
            TransferPanel.Visibility = Visibility.Visible;
            TransferName.Text = value.Name;
            var received = StringConverters.FormatSize(value.Received);
            var speed = StringConverters.FormatSize((long)value.BytesPerSecond) + "/s";
            Activity.Width = 190;
            Activity.IsIndeterminate = value.Length is not > 0;
            if (value.Length is > 0)
            {
                var percent = value.Received * 100.0 / value.Length.Value;
                Activity.Value = percent;
                TransferStats.Text = $"{received} / {StringConverters.FormatSize(value.Length.Value)}    ·    {speed}    ·    {percent:F1}%";
            }
            else
                TransferStats.Text = $"{received}    ·    {speed}";
            Status(value.Retry > 0 ? $"连接中断，正在从上次进度继续下载（第 {value.Retry} 次）…" :
                preview ? "正在下载完整包供试听，尚未安装。" : "正在下载完整包，下载后自动检查并安装。");
        }

        private void EndTransfer()
        {
            TransferPanel.Visibility = Visibility.Collapsed;
            Activity.Width = 68;
            Activity.IsIndeterminate = true;
            RefreshButton.Content = "取消";
        }
    }
}
