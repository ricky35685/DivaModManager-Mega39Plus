using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
        private enum PreferenceAction { Follow, Ignore, Restore, Read }

        private bool changingChecks;
        private bool batchOpen;
        private bool BatchBusy => loading || session.Refreshing || operation != null || batchOpen;
        private ListItem[] VisibleItems => Packs.ItemsSource as ListItem[] ?? Array.Empty<ListItem>();

        // The highlighted detail row is independent from the checked batch.
        // Count and change the data items, including rows outside the viewport.
        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (changingChecks || orderedItems == null)
                return;
            var visible = VisibleItems;
            SetChecked(visible, visible.Any(i => !i.Checked));
        }

        private void ClearChecks_Click(object sender, RoutedEventArgs e) => SetChecked(VisibleItems, false);

        private void ReconcileChecks(ListItem[] visible)
        {
            // A filtered-out check must not suddenly reappear on clearing search.
            if (!ReferenceEquals(visible, orderedItems) && orderedItems.Any(i => i.Checked))
            {
                var keep = visible.ToHashSet();
                SetChecked(orderedItems.Where(i => i.Checked && !keep.Contains(i)), false);
            }
            else
                RefreshBatchBar();
        }

        private void SetChecked(IEnumerable<ListItem> items, bool value)
        {
            changingChecks = true;
            try
            {
                foreach (var item in items)
                    item.Checked = value;
            }
            finally
            {
                changingChecks = false;
                RefreshBatchBar();
            }
        }

        private static bool CanApply(SongPackRow row, PreferenceAction action) =>
            PackPage.IsRemote(row.Id) && action switch
            {
                PreferenceAction.Follow => !row.Following && !row.Preference.Ignored && row.Release != null && !row.Unavailable,
                PreferenceAction.Read => row.IsNew,
                PreferenceAction.Ignore => !row.Preference.Ignored,
                PreferenceAction.Restore => row.Preference.Ignored,
                _ => false
            };

        private SongPackRow[] MatchTargets()
        {
            var visible = VisibleItems;
            if (visible.Any(i => i.Checked))
                return visible.Where(i => i.Checked).Select(i => i.Row).ToArray();
            return String.IsNullOrWhiteSpace(Search.Text)
                ? session.Rows.Where(r => r.Local != null).ToArray()
                : visible.Select(i => i.Row).ToArray();
        }

        private void RefreshBatchBar()
        {
            if (changingChecks || orderedItems == null)
                return;

            var visible = VisibleItems;
            var selected = visible.Count(i => i.Checked);
            var targets = MatchTargets();
            var unlinked = targets.Count(r => r.Id == 0 && r.Local != null);
            MatchButton.Visibility = Show(unlinked > 0 || targets.Any(r => r.Local != null && r.Preference.AutoLinkReason != null));
            MatchButton.Content = unlinked > 0 ? $"自动匹配  {unlinked}" : "匹配记录";
            MatchButton.ToolTip = unlinked == 0 ? "查看已保存的自动关联，不执行匹配。" :
                (selected > 0 ? "仅检查已勾选的目录。" : String.IsNullOrWhiteSpace(Search.Text)
                    ? "检查全部未关联的本地目录。" : "仅检查搜索结果中的本地目录。") +
                    "可靠匹配将自动保存，其他候选等你确认。不会下载或更改曲包。";
            var all = selected > 0 && selected == visible.Length;
            changingChecks = true;
            try { SelectAllCheck.IsChecked = all ? true : selected == 0 ? false : null; }
            finally { changingChecks = false; }
            SelectAllLabel.Content = all ? "取消全选" : "全选";
            SelectAllLabel.IsEnabled = SelectAllCheck.IsEnabled = visible.Length > 0;
            BatchCount.Text = $"已选 {selected} / {visible.Length}";
            ClearChecksButton.Visibility = Show(selected > 0 && !all);
            ReadAllButton.Visibility = Show(view == PackView.New && visible.Length > 0 && selected == 0);

            bool Eligible(PreferenceAction action) => selected > 0 && visible.Any(i => i.Checked && CanApply(i.Row, action));
            var restore = view == PackView.Ignored;
            BatchReadButton.Visibility = Show(Eligible(PreferenceAction.Read));
            BatchFollowButton.Visibility = Show(Eligible(PreferenceAction.Follow));
            BatchIgnoreButton.Visibility = Show(Eligible(restore ? PreferenceAction.Restore : PreferenceAction.Ignore));
            BatchIgnoreButton.Content = restore ? "恢复显示" : "忽略";
            BatchIgnoreButton.ToolTip = restore ? "恢复勾选曲包的显示与更新提醒" : "忽略勾选的曲包发布页，可在“已忽略”中恢复";

            BatchInstallPanel.Visibility = Show(!restore && visible.Any(i => i.Row.Installed));
            var folders = restore ? 0 : visible.Where(i => selected == 0 || i.Checked).Sum(i => i.Row.Locals.Length);
            BatchUpdateButton.IsEnabled = BatchRepairButton.IsEnabled = folders > 0;
            BatchScopeText.Text = selected == 0 ? $"先预览 {folders} 个本地目录" :
                folders > 0 ? $"立即处理 {folders} 个本地目录" : "请勾选已安装曲包";
            var scope = selected == 0 ? "先预览当前筛选结果中已安装的曲包，确认后再执行。" :
                folders > 0 ? "立即处理当前筛选结果中勾选的本地目录。未安装的曲包不会加入任务。" :
                "勾选的曲包尚未安装。请勾选已安装曲包。";
            BatchUpdateButton.ToolTip = "检查并更新已安装曲包。" + scope;
            BatchRepairButton.ToolTip = "检查并修复已安装曲包。" + scope;
        }

        private void BatchFollow_Click(object sender, RoutedEventArgs e) => ChangeChecked(PreferenceAction.Follow);
        private void BatchRead_Click(object sender, RoutedEventArgs e) => ChangeChecked(PreferenceAction.Read);
        private void BatchIgnore_Click(object sender, RoutedEventArgs e) =>
            ChangeChecked(view == PackView.Ignored ? PreferenceAction.Restore : PreferenceAction.Ignore);

        private void ChangeChecked(PreferenceAction action)
        {
            if (BatchBusy)
                return;
            var rows = VisibleItems.Where(i => i.Checked && CanApply(i.Row, action))
                .Select(i => i.Row).DistinctBy(row => row.Id).ToDictionary(row => row.Id);
            if (rows.Count == 0)
                return;

            var label = action switch
            {
                PreferenceAction.Follow => "关注",
                PreferenceAction.Ignore => "忽略",
                PreferenceAction.Restore => "恢复显示",
                _ => "标为已读"
            };
            var snapshot = session.Rows;
            if (action == PreferenceAction.Read && ManagerPrompt.Show(this,
                $"将当前筛选结果中勾选的 {rows.Count} 个新发布标为已读？\n其余曲包、安装记录和更新提醒不会改变。",
                "标为已读", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            if (BatchBusy || !ReferenceEquals(snapshot, session.Rows))
            {
                Status("曲包信息已刷新，请重新核对勾选项。", true);
                return;
            }

            try
            {
                session.Change(rows.Keys, (id, preference) => action switch
                {
                    PreferenceAction.Follow => preference.Follow(rows[id].Release),
                    PreferenceAction.Read => preference with { Seen = true },
                    _ => preference with { Ignored = action == PreferenceAction.Ignore }
                });
                SetChecked(orderedItems.Where(i => rows.ContainsKey(i.Row.Id)), false);
                Status(action == PreferenceAction.Read ? $"已将 {rows.Count} 个新发布标为已读。" :
                    $"已{label} {rows.Count} 个曲包。" + (action == PreferenceAction.Ignore ? "可在“已忽略”中恢复。" : ""));
            }
            catch (Exception ex) { Report(ex); }
        }

        private void BatchUpdate_Click(object sender, RoutedEventArgs e) => OpenBatch(repair: false);
        private void BatchRepair_Click(object sender, RoutedEventArgs e) => OpenBatch(repair: true);

        private void OpenBatch(bool repair)
        {
            if (BatchBusy || view == PackView.Ignored)
                return;

            var visible = VisibleItems;
            // Decide "explicit" before excluding uninstalled rows. Checking only
            // a new release must never fall back to all installed packs.
            var hasExplicitChecks = visible.Any(i => i.Checked);
            var folders = visible.Where(i => !hasExplicitChecks || i.Checked)
                .SelectMany(i => i.Row.Locals).Select(local => local.Folder)
                .Where(folder => !String.IsNullOrWhiteSpace(folder)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (folders.Length == 0)
                return;

            batchOpen = true;
            StartOperation(repair ? "正在检查曲包修复任务…" : "正在检查曲包更新任务…");
            try
            {
                var queue = new BatchWindow(this, session, folders, repair: repair, runImmediately: hasExplicitChecks,
                    packsOnly: true, clients: downloadClientFactory);
                queue.ImportingChanged += writing => ImportingChanged?.Invoke(writing);
                try { queue.ShowDialog(); }
                finally { ModsChanged |= queue.ModsChanged; }
                ShowSummary();
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                batchOpen = false;
                EndOperation();
            }
        }
    }
}
