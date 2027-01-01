using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
        private async Task DownloadSearchSongAsync(SongSearchResult result, CancellationToken callerToken) =>
            await DownloadSearchResultAsync(result, singleSong: true, callerToken);

        private async Task DownloadSearchPackAsync(SongSearchResult result, CancellationToken callerToken) =>
            await DownloadSearchResultAsync(result, singleSong: false, callerToken);

        private async Task DownloadSearchResultAsync(SongSearchResult result, bool singleSong, CancellationToken callerToken)
        {
            if (result?.Release == null)
                throw new InvalidOperationException("这首歌曲没有可用的远程曲包来源。");
            var row = session.Rows.FirstOrDefault(item => item.MatchesPage(result.Release.Id)) ??
                session.Rows.FirstOrDefault(item => item.Release?.MatchesId(result.Release.Id) == true);
            if (row?.Release == null)
                throw new InvalidOperationException("曲包记录已变化，请刷新曲包动态后重试。");
            var source = GetSources(row).Select(item => new SourceItem(item, row))
                .FirstOrDefault(item => item.CanDownload);
            if (source == null)
                throw new InvalidOperationException("当前曲包没有可直接下载的文件链接。");

            StartOperation(singleSong ? "正在下载并筛选歌曲资源…" : "正在下载完整曲包…");
            using var cancellation = callerToken.Register(() => operation?.Cancel());
            try
            {
                var link = source.Link;
                using var client = downloadClientFactory();
                if (link.Drive?.IsFolder == true)
                    link = new PackDownloadLink(await PickFileAsync(this, client, link.Drive, operation.Token,
                        $"{row.Title}  ·  {row.RemoteText}", singleSong ? "选择包含这首歌的完整包" : InstallAction(row)));
                TransferName.Text = link.FileName ?? row.Title;
                TransferStats.Text = "正在等待服务器响应…";
                TransferPanel.Visibility = System.Windows.Visibility.Visible;
                Activity.Width = 190;
                Activity.IsIndeterminate = true;
                using var archive = await client.DownloadAsync(link, session.ModsFolder,
                    description => Dispatcher.InvokeAsync(() => ConfirmDriveWarning(row, description, operation.Token)).Task,
                    new Progress<PackTransferProgress>(ShowTransfer), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                await InstallAsync(row, archive.FilePath, source.Source, archive.Name, singleSong ? result.Pv : null);
            }
            finally { EndTransfer(); EndOperation(); }
        }
    }
}
