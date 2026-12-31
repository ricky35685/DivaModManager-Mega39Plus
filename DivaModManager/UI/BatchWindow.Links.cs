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
            var automatic = 0;
            var manual = 0;
            string Saved() => automatic + manual == 0 ? "" :
                $"已保留自动关联 {automatic} 个、手动关联 {manual} 个。可切换到“已关联”查看。";
            try
            {
                var token = current.Token;
                var progress = new Progress<string>(text =>
                {
                    if (operation == current && !token.IsCancellationRequested)
                        Status.Text = text;
                });
                var review = await session.MatchAndLinkAsync(scope, progress, token);
                automatic = review.Automatic.Length;
                void MarkLinked(PackLinkSuggestion link)
                {
                    var row = table[link.Local.Folder];
                    var version = link.Local.Version ?? "未填版本";
                    row.Set(new BatchResult(BatchState.Linked,
                        $"{link.Release.Title}  ·  本地 {version}  ·  发布 {link.Release.VersionLabel}  ·  尚未更新"));
                }
                foreach (var link in review.Automatic)
                    MarkLinked(link);
                token.ThrowIfCancellationRequested();
                var dialog = new PackLinkWindow(this, review, session, OpenRelease, scope);
                var chosen = dialog.ShowDialog() == true ? dialog.Selected : Array.Empty<PackLinkSuggestion>();
                if (chosen.Length > 0)
                {
                    Status.Text = "正在复查手动选择的发布页…";
                    await session.LinkManyAsync(chosen, token);
                    manual = chosen.Length;
                    foreach (var link in chosen)
                        MarkLinked(link);
                }
                var linked = chosen.Concat(review.Automatic).ToArray();
                if (linked.Length == 0)
                {
                    Status.Text = "未新增关联，可稍后继续核对。";
                    return;
                }
                UpdateSummary();
                ResultFilter.SelectedIndex = 7;
                var first = table[linked[0].Local.Folder];
                Render();
                if (Queue.Items.Contains(first))
                {
                    Queue.SelectedItem = first;
                    Queue.ScrollIntoView(first);
                }
                Status.Text = $"本次自动关联 {automatic} 个，手动确认 {manual} 个。“更新已关联”会检查当前列表中所有可见的已关联项。";
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { Status.Text = "已取消后续匹配。" + Saved(); }
            catch (Exception error)
            {
                Status.Text = automatic > 0 && manual == 0 ? Saved() + "手动选择未保存，请重新核对。" :
                    Saved() + UserErrorMessage.From(error);
            }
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
