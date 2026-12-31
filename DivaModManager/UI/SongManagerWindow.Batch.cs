using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DivaModManager.UI
{
    public partial class SongManagerWindow
    {
        // ListBox selection drives song details and playback. The checkboxes
        // only define the batch, including rows currently virtualized away.
        private readonly HashSet<LibraryPack> listedPacks = new();
        private readonly HashSet<LibraryPack> checkedPacks = new();
        private readonly HashSet<CheckBox> realizedPackChecks = new();
        private readonly HashSet<Task> pendingArtworkReads = new();
        private bool syncingChecks;

        private void ReconcilePackChecks()
        {
            listedPacks.Clear();
            foreach (LibraryPack pack in PackList.Items)
            {
                // The queue takes folder names relative to this Mods directory.
                if (Path.GetDirectoryName(pack.Root.AsSpan()).Equals(library.Folder, StringComparison.OrdinalIgnoreCase))
                    listedPacks.Add(pack);
            }
            // A hidden check must never silently apply when a filter is removed.
            // A fresh scan creates new pack objects, so it clears stale checks too.
            checkedPacks.IntersectWith(listedPacks);
            UpdateBatchControls();
        }

        private void PackCheck_Loaded(object sender, RoutedEventArgs e)
        {
            var box = (CheckBox)sender;
            realizedPackChecks.Add(box);
            SetPackCheck(box);
        }

        private void PackCheck_Unloaded(object sender, RoutedEventArgs e) =>
            realizedPackChecks.Remove((CheckBox)sender);

        private void PackCheck_RowChanged(object sender, DependencyPropertyChangedEventArgs e) =>
            SetPackCheck((CheckBox)sender);

        private void SetPackCheck(CheckBox box)
        {
            var pack = box.DataContext as LibraryPack;
            box.IsEnabled = listedPacks.Contains(pack);
            SyncCheck(box, checkedPacks.Contains(pack));
        }

        private void SyncCheck(CheckBox box, bool? value)
        {
            if (box.IsChecked == value)
                return;
            // A recycled checkbox changing rows isn't a user selection.
            syncingChecks = true;
            try { box.IsChecked = value; }
            finally { syncingChecks = false; }
        }

        private void PackCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (syncingChecks || isBusy || sender is not CheckBox { DataContext: LibraryPack pack } box ||
                !listedPacks.Contains(pack))
                return;
            if (box.IsChecked == true)
                checkedPacks.Add(pack);
            else
                checkedPacks.Remove(pack);
            UpdateBatchControls();
        }

        private void SelectVisiblePacks_Click(object sender, RoutedEventArgs e)
        {
            if (syncingChecks || isBusy)
                return;
            if (sender == ClearPackChecks || sender == CheckAllPacks && checkedPacks.Count == listedPacks.Count)
                checkedPacks.Clear();
            else
                checkedPacks.UnionWith(listedPacks);
            UpdateBatchControls();
        }

        private void UpdateBatchControls()
        {
            var count = checkedPacks.Count;
            var total = listedPacks.Count;
            var current = SelectedPack;
            var enabled = !isBusy && total != 0;
            SyncCheck(CheckAllPacks, count == 0 ? false : count == total ? true : null);
            CheckAllPacks.IsEnabled = SelectVisiblePacks.IsEnabled = enabled;
            ClearPackChecks.IsEnabled = enabled && count > 0;
            foreach (var box in realizedPackChecks)
                SetPackCheck(box);

            var canRun = enabled && (count > 0 || current == null || listedPacks.Contains(current));
            BatchUpdateButton.IsEnabled = BatchRepairButton.IsEnabled = canRun;
            BatchScope.Foreground = (Brush)FindResource(count > 0 ? "Accent" : "Muted");
            BatchScope.Text = count > 0 ? $"已勾选 {count} / {total} 个曲包" :
                total == 0 ? isBusy ? "正在读取曲包…" : "当前列表没有可选曲包" :
                current == null ? $"未勾选 · 预览列表 {total} 个曲包" :
                listedPacks.Contains(current) ? "未勾选 · 预览当前曲包" : "当前曲包目录不可用";
            if (!canRun)
            {
                BatchScope.ToolTip = BatchUpdateButton.ToolTip = BatchRepairButton.ToolTip =
                    isBusy ? "请等待当前操作完成。" : "请选择左侧列表中的曲包，或调整搜索和筛选条件。";
                return;
            }
            var scope = count > 0 ? $"已勾选的 {count} 个曲包" :
                current == null ? $"左侧列表中的 {total} 个曲包" : $"「{current.Name}」";
            BatchScope.ToolTip = $"操作范围为{scope}。只按左侧曲包列表勾选，歌曲搜索和难度筛选不影响此范围。";
            BatchUpdateButton.ToolTip = count > 0 ? $"检查并更新{scope}" : $"先预览{scope}的可用更新";
            BatchRepairButton.ToolTip = count > 0 ? $"检查并修复{scope}" : $"先预览{scope}的修复方案";
        }

        private async void BatchPacks_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy || library == null)
                return;

            // Snapshot the current *filtered* view in display order. An empty
            // array must never reach a queue where it might mean “all”.
            ReconcilePackChecks();
            var current = SelectedPack;
            var hasExplicitChecks = checkedPacks.Count > 0;
            var folders = PackList.Items.Cast<LibraryPack>()
                .Where(pack => hasExplicitChecks ? checkedPacks.Contains(pack) :
                    listedPacks.Contains(pack) && (current == null || pack == current))
                .Select(pack => pack.Folder)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (folders.Length == 0)
                return;

            var stopped = Covers;
            SetBusyState(true);
            try
            {
                await AudioBar.StopAsync();
                CancelArtworkPreview();
                if (stopped != null)
                    await stopped.StopAsync();
                // LoadArtworkPreviewAsync handles any read error. Only wait
                // here so a package swap cannot race an open archive handle.
                if (pendingArtworkReads.Count > 0)
                    await Task.WhenAll(pendingArtworkReads).ConfigureAwait(
                        ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                if (!IsLoaded)
                    return;

                var main = Owner as MainWindow;
                var session = main?.GetRepairSession(modsFolder) ??
                    new SongPackSession(modsFolder, new SongPackStore(modsFolder));
                var queue = new BatchWindow(this, session, folders, repair: sender == BatchRepairButton,
                    runImmediately: hasExplicitChecks, packsOnly: true);
                var watcher = main?.RepairWatcher();
                if (watcher != null)
                    queue.ImportingChanged += watcher;
                try { queue.ShowDialog(); }
                finally
                {
                    if (watcher != null)
                    {
                        queue.ImportingChanged -= watcher;
                        watcher(false);
                    }
                    main?.AttachBatchSession(session);
                    if (queue.ModsChanged)
                    {
                        checkedPacks.Clear();
                        try { main?.Refresh(); }
                        finally
                        {
                            if (IsLoaded)
                                await ReloadSongsAsync(forceArtwork: true);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    StatusText.Text = UserErrorMessage.From(ex);
            }
            finally
            {
                if (IsLoaded)
                {
                    // A preview, cancellation or failed rescan keeps the old
                    // rows. Give them a working loader when scrolling resumes.
                    if (ReferenceEquals(Covers, stopped))
                    {
                        var artwork = library.Artwork;
                        Covers = new SongCoverLoader((entry, token) => artwork.LoadListCover(entry, true, token));
                        songsView.Refresh();
                    }
                    SetBusyState(false);
                }
            }
        }
    }
}
