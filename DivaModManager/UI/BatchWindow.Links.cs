using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using DivaModManager.Batch;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    internal partial class BatchWindow
    {
        private async void BatchLinks_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null || repair || !started)
                return;
            var scope = VisibleRows.Where(r => r.Result.CanLink)
                .Select(r => r.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (scope.Count == 0)
                return;
            using var current = new CancellationTokenSource();
            operation = current;
            Stop.Content = "取消匹配";
            Stop.IsEnabled = true;
            Search.IsEnabled = false;
            Progress.IsIndeterminate = true;
            UpdateSummary();
            Status.Text = "正在核对本地目录、作者和曲目编号…";
            try
            {
                var token = current.Token;
                var candidates = await session.BatchLinksAsync(scope, token);
                token.ThrowIfCancellationRequested();
                if (candidates.Length == 0)
                {
                    if (ManagerPrompt.Show(this,
                        "缓存中没有找到候选。要同步 GameBanana 和 Diva 云盘的完整曲包目录后再匹配吗？\n同步只读取发布信息，不会下载曲包或自动关联。",
                        "同步完整目录", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                    {
                        Status.Text = "未保存关联。也可以在曲包动态中手动填写发布页。";
                        return;
                    }
                    var progress = new Progress<string>(text =>
                    {
                        if (operation == current && !current.IsCancellationRequested)
                            Status.Text = text;
                    });
                    await session.SyncLinkCatalogAsync(progress, token);
                    candidates = await session.BatchLinksAsync(scope, token);
                    token.ThrowIfCancellationRequested();
                    if (candidates.Length == 0)
                    {
                        Status.Text = (String.IsNullOrWhiteSpace(session.Warning) ? "" : session.Warning + " ") +
                            "未找到候选，请在曲包动态中手动关联发布页。";
                        return;
                    }
                }
                var dialog = new PackLinkWindow(this, candidates, scope.Count, OpenRelease, session.PvNote);
                if (dialog.ShowDialog() != true || dialog.Selected.Length == 0)
                {
                    Status.Text = "未保存新的关联。";
                    return;
                }
                var chosen = dialog.Selected;
                await session.LinkManyAsync(chosen, token);
                foreach (var link in chosen)
                {
                    var row = table[link.Local.Folder];
                    var version = link.Local.Version ?? "未填版本";
                    row.Set(new BatchResult(BatchState.Linked,
                        $"{link.Release.Title}  ·  本地 {version}  ·  发布 {link.Release.VersionLabel}  ·  尚未更新"));
                }
                UpdateSummary();
                Search.Clear();
                ResultFilter.SelectedIndex = 7;
                var first = table[chosen[0].Local.Folder];
                Queue.SelectedItem = first;
                Queue.ScrollIntoView(first);
                Status.Text = $"已关联 {chosen.Length} 个目录，未修改曲包。点“更新已关联”可单独检查这些目录。";
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { Status.Text = "已取消匹配。"; }
            catch (Exception error) { Status.Text = UserErrorMessage.From(error); }
            finally
            {
                operation = null;
                Search.IsEnabled = true;
                Progress.IsIndeterminate = false;
                Render();
            }
        }

        private static bool OpenRelease(string address)
        {
            if (!PackPage.TryParseInput(address, out var id) || !PackPage.IsRemote(id))
                return false;
            try
            {
                Process.Start(new ProcessStartInfo(PackPage.Url(id)) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                Global.logger?.WriteLine("无法打开发布页。" + UserErrorMessage.From(ex), LoggerType.Warning);
                return false;
            }
        }
    }
}
