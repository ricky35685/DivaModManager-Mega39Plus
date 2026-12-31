using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using DragDrop = GongSolutions.Wpf.DragDrop.DragDrop;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private bool Filtered => StatusFilter.SelectedIndex > 0 || !String.IsNullOrWhiteSpace(ModSearch.Text);

        private Mod[] SelectedRows() => ModGrid.SelectedItems.OfType<Mod>().ToArray();

        private void DisplayNoLibrary()
        {
            if (displayed != null)
                displayed.CollectionChanged -= OrderChanged;
            displayed = null;
            ModGrid.ItemsSource = null;
            sizeSummary = "";
            statsCancellation?.Cancel();
            UpdateStats();
            UpdateSelectionTools();
            ShowMetadata(null);
        }

        internal static bool MatchesFilter(Mod mod, int state, IReadOnlyList<string> keywords)
        {
            if ((state == 1 && !mod.enabled) || (state == 2 && mod.enabled) || (state == 3 && mod.ValidConfig))
                return false;
            foreach (string term in keywords)
                if (mod.name?.Contains(term, StringComparison.OrdinalIgnoreCase) != true &&
                    mod.Author?.Contains(term, StringComparison.OrdinalIgnoreCase) != true &&
                    mod.Version?.Contains(term, StringComparison.OrdinalIgnoreCase) != true)
                    return false;
            return true;
        }

        private void ApplyFilter()
        {
            bool filter = Filtered;
            SearchHint.Visibility = ModSearch.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            ResetSearch.Visibility = ModSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            // A partial view must never replace the loader's complete priority array.
            DragDrop.SetIsDragSource(ModGrid, !filter);
            DragDrop.SetIsDropTarget(ModGrid, !filter);
            if (displayed != null)
            {
                var words = ModSearch.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                var state = StatusFilter.SelectedIndex;
                var view = CollectionViewSource.GetDefaultView(displayed);
                view.Filter = filter ? item => MatchesFilter((Mod)item, state, words) : null;
            }
            UpdateSelectionTools();
        }

        private void UpdateSelectionTools()
        {
            if (ListSummary == null)
                return;
            int visible = ModGrid.Items.Count;
            var selection = SelectedRows();
            bool any = selection.Length > 0;
            bool filtered = Filtered;
            EnableSelection.IsEnabled = selection.Any(m => !m.enabled);
            DisableSelection.IsEnabled = selection.Any(m => m.enabled);
            MoveUp.IsEnabled = !filtered && any && selection.Max(m => m.LoadIndex) > selection.Length;
            MoveDown.IsEnabled = !filtered && any && selection.Min(m => m.LoadIndex) <= visible - selection.Length;
            DetailTools.Visibility = selection.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
            UpdateBatchTools(selection.Length, visible);
            ListSummary.Text = any ? $"已选 {selection.Length} / {visible} 项" :
                filtered ? $"筛选出 {visible} 项" :
                visible == 0 ? "可拖入模组" : $"共 {visible} 项    ·    勾选可批量处理";
            ListSummary.ToolTip = any ? "空格切换所选模组的开关，Ctrl + ↑ / ↓ 移动所选模组。" :
                filtered ? "清除筛选后可调整加载顺序。" : "拖动可调整加载顺序，右键查看更多操作。";
            EmptyMods.Visibility = visible > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (visible == 0)
            {
                bool notReady = displayed == null;
                EmptyTitle.Text = notReady ? "连接你的游戏" : filtered ? "没有符合条件的模组" : "还没有安装模组";
                EmptyHint.Text = notReady ? "选择 DivaMegaMix.exe，读取已有模组和加载方案。" :
                    filtered ? "试试其他关键词或清除筛选。" : "从本地导入，也可以前往 GameBanana 或 Diva 云盘。";
                EmptyAction.Content = notReady ? "游戏设置" : filtered ? "清除筛选" : "本地导入";
            }
        }

        private void ModFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (initialized) ApplyFilter();
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            ModSearch.Clear();
            ModSearch.Focus();
        }

        private void EmptyAction_Click(object sender, RoutedEventArgs e)
        {
            if (displayed == null)
                Setup_Click(sender, e);
            else if (Filtered)
            {
                StatusFilter.SelectedIndex = 0;
                ClearSearch_Click(sender, e);
            }
            else
                Import_Click(sender, e);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireFolder())
                return;
            await RunExclusiveAsync(async () =>
            {
                if (ModsWatcher == null)
                    await StartWatchingAsync();
                else
                    await ReadRowsAsync();
                Global.logger.WriteLine("已重新读取本地模组。", LoggerType.Info);
            });
        }

        private void ModGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e) =>
            e.Handled = ModGrid.SelectedItems.Count == 0;

        private void ModGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateSelectionTools();
            ShowMetadata(ModGrid.SelectedItems.Count == 1 ? (ModGrid.SelectedItem as Mod)?.name : null);
        }

        private void ModGrid_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource == SelectAllMods)
                return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
            {
                e.Handled = true;
                MoveSelection(e.Key == Key.Down);
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.None || ModGrid.SelectedItems.Count == 0)
                return;
            switch (e.Key)
            {
                case Key.Space:
                    if (!e.IsRepeat) SetEnabled(SelectedRows());
                    break;
                case Key.Delete:
                    if (!e.IsRepeat) DeleteItem_Click(sender, e);
                    break;
                case Key.F2:
                    if (!e.IsRepeat) EditItem_Click(sender, e);
                    break;
                case Key.Enter:
                    if (!e.IsRepeat) OpenItem_Click(sender, e);
                    break;
                default: return;
            }
            e.Handled = true;
        }

        private void Enable_Click(object sender, RoutedEventArgs e) => SetEnabled(SelectedRows(), true);
        private void Disable_Click(object sender, RoutedEventArgs e) => SetEnabled(SelectedRows(), false);
        private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelection(false);
        private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelection(true);

        // Adjacent swaps preserve the order of both the selected and unselected rows.
        internal static bool MoveRows(IList<Mod> rows, HashSet<Mod> selected, bool down)
        {
            bool changed = false;
            int step = down ? -1 : 1;
            for (int i = down ? rows.Count - 2 : 1; i >= 0 && i < rows.Count; i += step)
            {
                if (selected.Contains(rows[i]) && !selected.Contains(rows[i - step]))
                {
                    (rows[i], rows[i - step]) = (rows[i - step], rows[i]);
                    changed = true;
                }
            }
            return changed;
        }

        private void MoveSelection(bool down)
        {
            if (Filtered || displayed == null || ModGrid.SelectedItems.Count == 0)
                return;
            var rows = displayed.ToList();
            if (!MoveRows(rows, SelectedRows().ToHashSet(), down))
                return;
            SaveRows(Array.Empty<Mod>(), reordered: new(rows));
            if (ModGrid.SelectedItem != null)
                ModGrid.ScrollIntoView(ModGrid.SelectedItem);
        }

        private void SortColumn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not DataGridColumnHeader header || displayed == null || displayed.Count < 2)
                return;
            e.Handled = true;
            if (Filtered)
            {
                Global.logger.WriteLine("请先清除搜索和状态筛选，再调整整个列表的加载顺序。", LoggerType.Warning);
                return;
            }
            var sorted = header.Column.SortMemberPath switch
            {
                nameof(Mod.enabled) => displayed.OrderByDescending(m => m.enabled),
                nameof(Mod.name) => displayed.OrderBy(m => m.name, new NaturalSort()),
                _ => null
            };
            if (sorted == null)
                return;
            var rows = new ObservableCollection<Mod>(sorted);
            if (rows.SequenceEqual(displayed))
                return;
            SaveRows(Array.Empty<Mod>(), reordered: rows);
        }
    }
}
