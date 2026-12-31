using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class PackPlaylistWindow : Window
    {
        private readonly ICollectionView tracks;
        private readonly int added;
        private bool onlyAdded;
        private bool filtering;
        private string search = String.Empty;
        internal SongCoverLoader Covers { get; }

        internal PackPlaylistWindow(Window owner, PackPlaylist playlist, string origin,
            string installLabel = null, bool temporaryDownload = false)
        {
            InitializeComponent();
            PackSearchInput.Attach(this, Query, Songs);
            Covers = new SongCoverLoader(playlist.ReadCover);
            Owner = owner;
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
            Origin.Text = origin;
            Heading.Text = playlist.Title + (String.IsNullOrWhiteSpace(playlist.Version) ? "" : "  ·  " + playlist.Version);
            Title = "曲目与试听 · " + playlist.Title;
            added = playlist.Tracks.Count(track => track.Added);
            Summary.Text = $"共 {playlist.Tracks.Count} 首   ·   可试听 {playlist.Tracks.Count(t => t.CanPlay)} 首" +
                (playlist.Compared ? $"   ·   比已装版新增 {added} 首" +
                    (playlist.Incomplete ? "" : $"   ·   移除 {playlist.Removed} 首") : "");
            if (!String.IsNullOrWhiteSpace(installLabel) && !playlist.MultiplePacks)
            {
                Install.Content = installLabel;
                Install.Visibility = Visibility.Visible;
            }
            if (playlist.MultiplePacks || playlist.Incomplete)
            {
                Notice.Text = playlist.MultiplePacks ? "压缩包内有多个模组，可分别试听。安装时请先解压并选择单个完整曲包。" :
                    "部分配置或数据库未能读取，仅显示已识别的曲目。";
                Notice.Visibility = Visibility.Visible;
            }
            Hint.Text = temporaryDownload ? "当前为临时试听。直接关闭会清理下载，不改动已安装的曲包。" :
                "选中歌曲后按空格播放或暂停，双击曲名也可试听。";
            AddedFilter.Visibility = added > 0 ? Visibility.Visible : Visibility.Collapsed;
            AddedFilter.Content = $"只看新增  {added}";
            Player.Step += Step;
            Player.Changed += () => Songs.Tag = Player.Playing ? "Playing" : null;
            tracks = CollectionViewSource.GetDefaultView(playlist.Tracks);
            tracks.Filter = value => value is PreviewTrack track && (!onlyAdded || track.Added) && track.Matches(search);
            Songs.ItemsSource = tracks;
            RefreshList();
        }

        private void RefreshList()
        {
            if (tracks == null)
                return;
            var selected = Songs.SelectedItem;
            // Refresh can temporarily clear WPF selection. Resetting the player
            // then would interrupt a song that is still in the filtered list.
            filtering = true;
            try
            {
                search = Query.Text.Trim();
                tracks.Refresh();
                Songs.SelectedItem = selected != null && tracks.Contains(selected) ? selected :
                    Songs.Items.OfType<PreviewTrack>().FirstOrDefault(t => t.CanPlay) ??
                    Songs.Items.OfType<PreviewTrack>().FirstOrDefault();
            }
            finally { filtering = false; }
            if (!ReferenceEquals(Songs.SelectedItem, selected) || selected == null)
                UpdatePlayer();
            if (Songs.SelectedItem != null)
                Songs.ScrollIntoView(Songs.SelectedItem);
            Count.Text = $"{Songs.Items.Count} 首";
            Empty.Visibility = Songs.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Player.EnableSteps(Songs.Items.OfType<PreviewTrack>().Where(t => t.CanPlay).Skip(1).Any());
            Clear.Visibility = Query.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Placeholder.Visibility = Query.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Added_Click(object sender, RoutedEventArgs e)
        {
            onlyAdded = !onlyAdded;
            AddedFilter.Content = onlyAdded ? "显示全部" : $"只看新增  {added}";
            AddedFilter.Style = (Style)FindResource(onlyAdded ? "Primary" : typeof(Button));
            RefreshList();
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) => RefreshList();
        private void Clear_Click(object sender, RoutedEventArgs e) => Query.Clear();

        private void Songs_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!filtering)
                UpdatePlayer();
        }

        private void UpdatePlayer()
        {
            var song = Songs.SelectedItem as PreviewTrack;
            Player.SetSongs(song?.Files, song?.Unavailable, song?.PreviewStart);
            Current.Visibility = Player.Visibility = song == null ? Visibility.Collapsed : Visibility.Visible;
            TrackName.Text = song?.Title;
            Levels.Text = song?.Difficulties;
        }

        private async void Step(int delta)
        {
            var count = Songs.Items.Count;
            for (var step = 1; step < count; step++)
            {
                var index = (Songs.SelectedIndex + delta * step + count) % count;
                if (Songs.Items[index] is not PreviewTrack { CanPlay: true } next)
                    continue;
                Songs.SelectedItem = next;
                Songs.ScrollIntoView(next);
                await Player.ToggleAsync();
                break;
            }
        }

        private async void Track_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PreviewTrack track })
            {
                Songs.SelectedItem = track;
                await Player.ToggleAsync();
            }
        }

        private async void Songs_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
                return;
            for (var node = e.OriginalSource as Visual; node != null; node = VisualTreeHelper.GetParent(node) as Visual)
            {
                if (node is Button || node == Songs)
                    break;
                if (node is ListBoxItem { DataContext: PreviewTrack track })
                {
                    e.Handled = true;
                    Songs.SelectedItem = track;
                    await Player.ToggleAsync();
                    break;
                }
            }
        }

        private async void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (Player.Voice.IsDropDownOpen)
                return;
            if (e.Key == Key.Escape)
            {
                if (!String.IsNullOrEmpty(Query.Text))
                    Query.Clear();
                else
                    Close();
                e.Handled = true;
            }
            else if ((e.Key == Key.Space || e.Key == Key.Enter) && !e.IsRepeat &&
                (Songs.IsKeyboardFocusWithin || Keyboard.FocusedElement == this || Query.IsKeyboardFocusWithin && e.Key == Key.Enter)
                && Keyboard.FocusedElement is not Button)
            {
                e.Handled = true;
                await Player.ToggleAsync();
            }
        }

        private void Install_Click(object sender, RoutedEventArgs e) => DialogResult = true;
        private void Window_Closed(object sender, EventArgs e)
        {
            _ = Player.StopAsync();
            _ = Covers.StopAsync();
        }

        internal async Task<bool> ShowPreviewAsync()
        {
            try { return ShowDialog() == true; }
            finally { await Task.WhenAll(Player.StopAsync(), Covers.StopAsync()); }
        }
    }
}
