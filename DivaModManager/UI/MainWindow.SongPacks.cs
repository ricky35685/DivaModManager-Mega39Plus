using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.SongPacks;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private SongPackSession packSession;

        private SongPackSession GetPackSession(string path, bool enable)
        {
            if (packSession == null || !String.Equals(path, packSession.ModsFolder, StringComparison.OrdinalIgnoreCase))
            {
                if (packSession != null)
                {
                    packSession.Changed -= PackSession_Changed;
                    packSession.CancelRefresh();
                    packSession = null;
                }
                PackBadge.Visibility = Visibility.Collapsed;
                var store = new SongPackStore(path);
                if (!enable && !store.IsEnabled)
                    return null;
                packSession = new SongPackSession(path, store);
                packSession.Changed += PackSession_Changed;
            }
            if (enable)
                packSession.Enable();
            return packSession;
        }

        private void PackSession_Changed() => UpdatePackBadge(packSession);

        // Looking at a local repair should not opt the user into update checks.
        internal SongPackSession GetRepairSession(string path) =>
            GetPackSession(path, false) ?? new SongPackSession(path, new SongPackStore(path));

        internal void ShowRepair(PackRepairWindow window)
        {
            var watch = RepairWatcher();
            window.ImportingChanged += watch;
            try { window.ShowDialog(); }
            finally { watch(false); }
        }

        internal Action<bool> RepairWatcher()
        {
            var watcher = ModsWatcher;
            var watching = watcher?.EnableRaisingEvents == true;
            return writing =>
            {
                if (watching)
                    watcher.EnableRaisingEvents = !writing;
            };
        }

        private void RefreshPackBadge()
        {
            var path = Global.config.Configs[Global.config.CurrentGame].ModsFolder;
            if (!IsLoaded || !Directory.Exists(path))
                return;
            try
            {
                var session = GetPackSession(path, false);
                if (session != null)
                    _ = CheckPackFeedAsync(session, scan: true);
            }
            catch (Exception ex)
            {
                Global.logger.WriteLine($"读取曲包记录失败。{UserErrorMessage.From(ex)}", LoggerType.Warning);
            }
        }

        // The manual updater skips items already managed by the song pack window.
        internal async Task<HashSet<int>> BeginPackCheckAsync(string path)
        {
            try
            {
                var session = GetPackSession(path, true);
                if (session != null)
                {
                    await session.ScanAsync(CancellationToken.None);
                    UpdatePackBadge(session);
                    _ = CheckPackFeedAsync(session);
                    return session.Rows.Where(row => row.Id != 0 && (row.Installed || row.Preference.Ignored))
                        .SelectMany(row => new[] { row.Id, row.Release?.MirrorId ?? 0 }).Where(PackPage.IsRemote).ToHashSet();
                }
            }
            catch (Exception ex)
            {
                Global.logger.WriteLine($"读取曲包记录失败。{UserErrorMessage.From(ex)}", LoggerType.Warning);
            }
            return new HashSet<int>();
        }

        private async Task CheckPackFeedAsync(SongPackSession session, bool scan = false)
        {
            try
            {
                await session.RefreshAsync(scan: scan);
                if (session != packSession)
                    return;
                UpdatePackBadge(session);
                if (!String.IsNullOrEmpty(session.Warning))
                    Global.logger.WriteLine(session.Warning, LoggerType.Warning);
                Global.logger.WriteLine(SongPacksButton.ToolTip.ToString(), LoggerType.Info);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Global.logger.WriteLine($"检查曲包更新失败。{UserErrorMessage.From(ex)}", LoggerType.Warning);
            }
        }

        private void UpdatePackBadge(SongPackSession session)
        {
            var rows = session.Rows;
            var count = rows.Count(row => row.IsNew || row.UpdateAvailable || row.InView(PackView.Pending));
            PackBadgeText.Text = count.ToString();
            PackBadge.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            SongPacksButton.ToolTip = $"曲包动态  ·  新发布 {rows.Count(row => row.IsNew)}  ·  " +
                $"待更新 {rows.Count(row => row.UpdateAvailable)}  ·  待导入 {rows.Count(row => row.InView(PackView.Pending))}";
        }

        private void SongPacks_Click(object sender, RoutedEventArgs e) => ShowSongPacks();

        private void SongPacksForMod_Click(object sender, RoutedEventArgs e) =>
            ShowSongPacks(folder: (ModGrid.SelectedItem as Mod)?.name);

        private void TrackPack_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: GameBananaRecord item } &&
                SongPackRelease.TryGetId(item.Link?.ToString(), out var id))
                ShowSongPacks(id);
        }

        private void FeedAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: GameBananaRecord { IsSongPack: true } })
                TrackPack_Click(sender, e);
            else
                Download_Click(sender, e);
        }

        internal bool ShowSongPacks(int id = 0, string folder = null, Window parent = null)
        {
            if (!UpdateButton.IsEnabled)
                return false;

            var path = Global.config.Configs[Global.config.CurrentGame].ModsFolder;
            if (String.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                MessageBox.Show(this, "请先通过 Setup 设置 MEGA39+ 目录。", "曲包动态", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            try
            {
                var session = GetPackSession(path, true);
                var window = new SongPackWindow(session, id, folder) { Owner = parent ?? this };
                var watcher = ModsWatcher;
                var watching = watcher?.EnableRaisingEvents == true;
                // A folder swap must not look like two edits to the active loadout.
                window.ImportingChanged += importing =>
                {
                    if (watching)
                        watcher.EnableRaisingEvents = !importing;
                };
                try
                {
                    window.ShowDialog();
                }
                finally
                {
                    if (watching)
                        watcher.EnableRaisingEvents = true;
                    UpdatePackBadge(session);
                    if (window.ModsChanged)
                        Refresh();
                }
                return window.ModsChanged;
            }
            catch (Exception ex)
            {
                Global.logger.WriteLine(ex.ToString(), LoggerType.Error);
                MessageBox.Show(parent ?? this, UserErrorMessage.From(ex), "曲包动态", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
    }
}
