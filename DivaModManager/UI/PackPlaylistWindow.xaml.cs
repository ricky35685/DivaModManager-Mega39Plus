using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.Audio;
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
            string installLabel = null, CloudSongPlayer onlinePlayer = null)
        {
            InitializeComponent();
            PackSearchInput.Attach(this, Query, Songs);
            Covers = new SongCoverLoader(playlist.ReadCover);
            this.onlinePlayer = onlinePlayer ?? (playlist.Published ? new CloudSongPlayer() : null);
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
            var online = playlist.Tracks.Count(t => t.Online);
            if (playlist.Published)
            {
                var local = playlist.Tracks.Count - online;
                Summary.Text = $"已识别 {playlist.Tracks.Count} 首" +
                    (local > 0 ? $"   ·   本地音轨 {local} 首" : "") +
                    (online > 0 ? $"   ·   在线匹配 {online} 首" : "") +
                    (added > 0 ? $"   ·   新增 PV {added} 个" : "");
                Notice.Text = online == 0 ? "以下歌曲均可用本地音轨试听。公开曲目可能不完整。" :
                    "公开曲目可能不完整。在线试听会先查网易云音乐，找不到时自动尝试其他平台。";
                Notice.Visibility = Visibility.Visible;
                if (playlist.Tracks.Count == 1)
                {
                    MinHeight = 326;
                    Height = playlist.Tracks[0].Online ? 345 : 424;
                    Width = Math.Min(Width, 716);
                    FilterPanel.Visibility = CloudPrevious.Visibility = CloudNext.Visibility = Visibility.Collapsed;
                    ContentRendered += PlaySingle;
                }
            }
            if (!playlist.Published && !String.IsNullOrWhiteSpace(installLabel) && !playlist.MultiplePacks)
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
            Hint.Text = online > 0 ? "点 ▶ 或按空格直接播放，无需下载曲包。在线歌曲会自动选择可用平台。" :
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
            CloudPrevious.IsEnabled = CloudNext.IsEnabled = Songs.Items.Count > 1;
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
            CancelMatch();
            var song = Songs.SelectedItem as PreviewTrack;
            Player.SetSongs(song?.Files, song?.Unavailable, song?.PreviewStart);
            Current.Visibility = song == null ? Visibility.Collapsed : Visibility.Visible;
            Player.Visibility = song == null || song.Online ? Visibility.Collapsed : Visibility.Visible;
            CloudPanel.Visibility = song?.Online == true ? Visibility.Visible : Visibility.Collapsed;
            if (song?.Online == true)
                SetCloudStatus("播放时自动匹配曲名和歌手");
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
                await ToggleTrackAsync();
                break;
            }
        }

        private async void Track_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PreviewTrack track })
            {
                Songs.SelectedItem = track;
                await ToggleTrackAsync();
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
                    await ToggleTrackAsync();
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
                await ToggleTrackAsync();
            }
        }

        private void Install_Click(object sender, RoutedEventArgs e) => DialogResult = true;
        private void Window_Closed(object sender, EventArgs e)
        {
            ContentRendered -= PlaySingle;
            CancelMatch();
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
