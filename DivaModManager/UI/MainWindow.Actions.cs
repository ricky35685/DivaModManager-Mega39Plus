using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.SongPacks;
using DivaModManager.UI;
using Microsoft.Win32;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private sealed record RemovedBatch(ModRemoval Files, string Loadout, Mod[] Rows);
        private RemovedBatch lastRemoval;

        private bool RequireFolder()
        {
            if (HasDirectory)
                return true;
            ManagerPrompt.Show(this, "请先在“游戏设置”中选择 MEGA39+ 的游戏目录。", "设置游戏目录");
            return false;
        }

        private static void OpenFolder(string folder)
        {
            if (!Directory.Exists(folder))
            {
                Global.logger.WriteLine("找不到所选目录，请刷新列表后重试。", LoggerType.Warning);
                return;
            }
            try { Process.Start(new ProcessStartInfo(Path.GetFullPath(folder)) { UseShellExecute = true }); }
            catch (Exception ex) { Global.logger.WriteLine($"无法打开目录。{UserErrorMessage.From(ex)}", LoggerType.Warning); }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (RequireFolder()) OpenFolder(CurrentGame.ModsFolder);
        }

        private void OpenItem_Click(object sender, RoutedEventArgs e)
        {
            foreach (var row in SelectedRows())
                OpenFolder(Path.Combine(CurrentGame.ModsFolder, row.name));
        }

        private async void DeleteItem_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectedRows();
            if (selected.Length == 0 || !RequireFolder())
                return;
            var names = selected.Select(m => m.name).ToArray();
            string selection = names.Length == 1 ? $"“{names[0]}”" : $"选中的 {names.Length} 个模组";
            string location = Path.Combine(Directory.GetParent(CurrentGame.ModsFolder).FullName,
                ".DivaModManager-Backups", "RemovedMods");
            if (ManagerPrompt.Show(this, $"将{selection}移出模组目录？\n\n本次移除可在操作记录栏撤销。文件会保留在\n{location}",
                "移除模组", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            await ChangeFoldersAsync(async folder =>
            {
                var removed = await Task.Run(() => ModRemoval.MoveToBackup(folder, names));
                lastRemoval = new(removed, CurrentGame.CurrentLoadout, selected);
                UndoRemoval.Visibility = Visibility.Visible;
                UndoRemoval.ToolTip = $"恢复{selection}";
                Global.logger.WriteLine($"已移除{selection}。备份位置为 {removed.Backup}", LoggerType.Info);
            });
        }

        private async void UndoRemoval_Click(object sender, RoutedEventArgs e)
        {
            if (lastRemoval == null || !RequireFolder())
                return;
            await ChangeFoldersAsync(async folder =>
            {
                var batch = lastRemoval;
                await Task.Run(() => batch.Files.Restore(folder));
                if (batch.Loadout == CurrentGame.CurrentLoadout)
                    Global.ModList = new(RestorePositions(Global.ModList, batch.Rows));
                lastRemoval = null;
                UndoRemoval.Visibility = Visibility.Collapsed;
                Global.logger.WriteLine("已将上次移除的模组还原到原目录。", LoggerType.Info);
            });
        }

        // Reinsert removed rows without reverting newer edits to surviving rows.
        // ReadRowsAsync still takes enabled state and active priorities from disk.
        internal static List<Mod> RestorePositions(IEnumerable<Mod> current, IEnumerable<Mod> restored)
        {
            var result = current.ToList();
            var present = result.Select(m => m.name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in restored.OrderBy(m => m.LoadIndex))
                if (present.Add(mod.name))
                    result.Insert(Math.Clamp(mod.LoadIndex - 1, 0, result.Count), mod);
            return result;
        }

        private Task ChangeFoldersAsync(Func<string, Task> change) => RunExclusiveAsync(async () =>
        {
            var watch = RepairWatcher();
            watch(true);
            try { await change(CurrentGame.ModsFolder); }
            finally
            {
                watch(false);
                await ReadRowsAsync();
            }
        });

        private async void EditItem_Click(object sender, RoutedEventArgs e)
        {
            var rows = SelectedRows();
            if (rows.Length == 0)
                return;
            await ChangeFoldersAsync(folder =>
            {
                foreach (var row in rows)
                {
                    var previous = row.name;
                    new EditWindow(previous, true) { Owner = this }.ShowDialog();
                    if (previous == row.name)
                        continue;
                    try { GetPackSession(folder, false)?.RenameFolder(previous, row.name); }
                    catch (Exception ex)
                    {
                        Global.logger.WriteLine($"曲包关联未更新。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                    }
                }
                Global.UpdateConfig();
                return Task.CompletedTask;
            });
        }

        private async void ConfigureModItem_Click(object sender, RoutedEventArgs e)
        {
            var rows = SelectedRows();
            if (rows.Length == 0)
                return;
            await RunExclusiveAsync(async () =>
            {
                foreach (var row in rows)
                    new ConfigureModWindow(row) { Owner = this }.ShowDialog();
                await ReadRowsAsync();
            });
        }

        private void FetchItem_Click(object sender, RoutedEventArgs e)
        {
            foreach (var row in SelectedRows())
            {
                var dialog = new FetchWindow(row) { Owner = this };
                dialog.ShowDialog();
                if (dialog.success && ModGrid.SelectedItem == row)
                    ShowMetadata(row.name);
            }
        }

        private async void CreateMod_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireFolder())
                return;
            await ChangeFoldersAsync(_ =>
            {
                new CreateModWindow { Owner = this }.ShowDialog();
                return Task.CompletedTask;
            });
        }

        private async void ManageSongsItem_Click(object sender, RoutedEventArgs e)
        {
            if (busy || !RequireFolder())
                return;
            string folder = CurrentGame.ModsFolder;
            string focus = sender is MenuItem && ModGrid.SelectedItems.Count == 1 && ModGrid.SelectedItem is Mod mod
                ? Path.Combine(folder, mod.name) : null;
            var manager = new SongManagerWindow(folder, focus)
            {
                Owner = this, ArchiveCache = songArchives,
                ArtworkCachePath = new SongPackStore(folder).ArtworkPath
            };
            manager.ShowDialog();
            songArchives = manager.ArchiveCache;
            await RunExclusiveAsync(ReadRowsAsync);
        }

        private void Add_Enter(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;
            e.Handled = true;
            e.Effects = busy ? DragDropEffects.None : DragDropEffects.Copy;
            if (!busy)
                DropBox.Visibility = Visibility.Visible;
        }

        private void Add_Leave(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                DropBox.Visibility = Visibility.Collapsed;
        }

        private async void Add_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop, false) is not string[] files)
                return;
            e.Handled = true;
            e.Effects = DragDropEffects.Copy;
            DropBox.Visibility = Visibility.Collapsed;
            if (RequireFolder())
                await ImportFilesAsync(files);
        }

        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireFolder())
                return;
            var picker = new OpenFileDialog
            {
                Title = "导入本地模组",
                Filter = "模组压缩包（ZIP、7z、RAR）|*.zip;*.7z;*.rar",
                Multiselect = true
            };
            if (picker.ShowDialog(this) == true)
                await ImportFilesAsync(picker.FileNames);
        }

        internal async Task ImportFilesAsync(string[] files)
        {
            if (busy || files.Length == 0)
                return;
            await ChangeFoldersAsync(async folder =>
            {
                using var cancel = new CancellationTokenSource();
                var progress = new ProgressBox(cancel) { Owner = this, Title = "本地导入" };
                progress.BeginProcessing("正在检查并导入模组…", $"已选择 {files.Length} 项，保留原文件");
                progress.Show();
                try
                {
                    var installed = await Task.Run(() => ModTransferInstaller.Install(files, folder, cancel.Token));
                    Global.logger.WriteLine($"已导入 {installed.Length} 个模组。{String.Join("、", installed.Select(Path.GetFileName))}", LoggerType.Info);
                    ModSearch.Clear();
                    StatusFilter.SelectedIndex = 0;
                }
                finally { progress.Complete(); }
            });
        }
    }
}
