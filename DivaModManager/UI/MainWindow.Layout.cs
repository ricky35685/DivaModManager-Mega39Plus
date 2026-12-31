using System;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DivaModManager.UI;
using FontAwesome5;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private bool logCollapsed;
        private GridLength logHeight;

        private void RestoreLayout()
        {
            var saved = Global.config;
            if (saved.Height >= MinHeight)
                Height = Math.Min(saved.Height.Value, SystemParameters.WorkArea.Height);
            if (saved.Width >= MinWidth)
                Width = Math.Min(saved.Width.Value, SystemParameters.WorkArea.Width);
            if (saved.Maximized)
                WindowState = WindowState.Maximized;
            if (saved.TopGridHeight > 0 && saved.BottomGridHeight > 0)
            {
                MainGrid.RowDefinitions[1].Height = new(saved.TopGridHeight.Value, GridUnitType.Star);
                MainGrid.RowDefinitions[3].Height = new(saved.BottomGridHeight.Value, GridUnitType.Star);
            }
            if (saved.LeftGridWidth > 0 && saved.RightGridWidth > 0)
            {
                MiddleGrid.ColumnDefinitions[0].Width = new(saved.LeftGridWidth.Value, GridUnitType.Star);
                MiddleGrid.ColumnDefinitions[2].Width = new(saved.RightGridWidth.Value, GridUnitType.Star);
            }
            if (saved.LogCollapsed)
                SetLogCollapsed(true);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (busy)
            {
                e.Cancel = true;
                Global.logger.WriteLine("正在处理文件或下载，请完成或取消当前操作后再关闭。", LoggerType.Warning);
                return;
            }
            closing = true;
            activationTimer.Stop();
            packSession?.CancelRefresh();
            folderRefresh?.Stop();
            statsCancellation?.Cancel();
            metadataCancellationSource?.Cancel();
            ModsWatcher?.Dispose();
            BananaBrowser.Stop();
            DivaBrowser.Stop();
            if (displayed != null)
                displayed.CollectionChanged -= OrderChanged;

            var saved = Global.config;
            saved.Height = WindowState == WindowState.Normal ? Height : RestoreBounds.Height;
            saved.Width = WindowState == WindowState.Normal ? Width : RestoreBounds.Width;
            saved.Maximized = WindowState == WindowState.Maximized;
            saved.TopGridHeight = MainGrid.RowDefinitions[1].Height.Value;
            saved.BottomGridHeight = (logCollapsed ? logHeight : MainGrid.RowDefinitions[3].Height).Value;
            saved.LogCollapsed = logCollapsed;
            saved.LeftGridWidth = MiddleGrid.ColumnDefinitions[0].Width.Value;
            saved.RightGridWidth = MiddleGrid.ColumnDefinitions[2].Width.Value;
            Global.UpdateConfig();
        }

        private void SetLogCollapsed(bool hide)
        {
            logCollapsed = hide;
            var row = MainGrid.RowDefinitions[3];
            if (hide)
                logHeight = row.Height;
            row.MinHeight = hide ? 36 : 72;
            row.Height = hide ? new GridLength(36) : logHeight;
            ConsoleWindow.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
            LastMessage.Visibility = hide ? Visibility.Visible : Visibility.Collapsed;
            LogChevron.Icon = hide ? EFontAwesomeIcon.Solid_ChevronUp : EFontAwesomeIcon.Solid_ChevronDown;
            LogSplitter.IsEnabled = !hide;
            if (!hide)
                ConsoleWindow.ScrollToEnd();
        }

        private void ToggleLog_Click(object sender, RoutedEventArgs e) => SetLogCollapsed(!logCollapsed);
        private void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            Global.logger.Clear();
            LastMessage.Text = "";
        }

        private void Navigation_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source != Navigation || !initialized)
                return;
            if (Navigation.SelectedItem == GBModBrowser)
                BananaBrowser.ActivatePage();
            else if (Navigation.SelectedItem == DMAModBrowser)
                DivaBrowser.ActivatePage();
        }

        private void Discord_Click(object sender, RoutedEventArgs e) =>
            DisplayLinks.Open(new Uri("https://discord.gg/cvBVGDZ"));

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (busy || Navigation.SelectedItem != ModManager || !initialized)
                return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
            {
                ModSearch.Focus();
                ModSearch.SelectAll();
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
                Import_Click(sender, e);
            else if (e.Key == Key.F5)
                Refresh_Click(sender, e);
            else if (e.Key == Key.Escape && ModSearch.IsKeyboardFocusWithin)
                ClearSearch_Click(sender, e);
            else
                return;
            e.Handled = true;
        }
    }
}
