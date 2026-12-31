using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DivaModManager.SongPacks;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private bool syncingModHeader;

        private void SelectAllMods_Click(object sender, RoutedEventArgs e)
        {
            if (syncingModHeader)
                return;
            if (ModGrid.SelectedItems.Count == ModGrid.Items.Count)
                ModGrid.UnselectAll();
            else
                ModGrid.SelectAll();
            UpdateSelectionTools();
        }

        // Handle check marks before DataGrid or the drag handler can collapse
        // an extended selection. Normal row clicks and Ctrl/Shift stay native.
        private void ModCheck_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not CheckBox { DataContext: Mod item } || !ModGrid.Items.Contains(item))
                return;
            e.Handled = true;
            if (ModGrid.SelectedItems.Contains(item))
                ModGrid.SelectedItems.Remove(item);
            else
                ModGrid.SelectedItems.Add(item);
        }

        private void UpdateBatchTools(int count, int visible)
        {
            if (SelectAllMods == null || BatchUpdateButton == null || BatchRepairButton == null)
                return;
            SelectAllMods.IsEnabled = visible > 0;
            syncingModHeader = true;
            try { SelectAllMods.IsChecked = count == 0 ? false : count == visible ? true : null; }
            finally { syncingModHeader = false; }
            BatchUpdateButton.IsEnabled = BatchRepairButton.IsEnabled = visible > 0;
            var scope = count > 0 ? $"直接处理已选的 {count} 个目录。" : $"先预览当前列表中的 {visible} 个目录。";
            BatchUpdateButton.ToolTip = scope + "仅更新来源和版本可确认的完整包，替换前先备份。";
            BatchRepairButton.ToolTip = scope + "检查曲库和文件，优先用同版备份，必要时下载同版曲包补齐资源。";
        }

        private async void Batch_Click(object sender, RoutedEventArgs e)
        {
            if (busy || !RequireFolder())
                return;
            var marked = SelectedRows().ToHashSet();
            var folders = ModGrid.Items.OfType<Mod>().Where(row => marked.Count == 0 || marked.Contains(row))
                .Select(row => row.name).ToArray();
            if (folders.Length == 0)
                return;
            var repair = sender == BatchRepairButton || sender == BatchRepairMenu;
            await RunExclusiveAsync(async () =>
            {
                var path = CurrentGame.ModsFolder;
                var session = GetRepairSession(path);
                var queue = new BatchWindow(this, session, folders, repair, runImmediately: marked.Count != 0, packsOnly: false);
                var watch = RepairWatcher();
                queue.ImportingChanged += watch;
                try { queue.ShowDialog(); }
                finally
                {
                    queue.ImportingChanged -= watch;
                    watch(false);
                    if (queue.ModsChanged)
                    {
                        songArchives = null;
                        await ReadRowsAsync();
                    }
                    AttachBatchSession(session);
                }
            });
        }

        internal void AttachBatchSession(SongPackSession session)
        {
            if (packSession == null && session.TrackingEnabled &&
                String.Equals(session.ModsFolder, CurrentGame.ModsFolder, StringComparison.OrdinalIgnoreCase))
            {
                packSession = session;
                session.Changed += PackSession_Changed;
            }
            if (packSession == session)
                UpdatePackBadge(session);
        }
    }
}
