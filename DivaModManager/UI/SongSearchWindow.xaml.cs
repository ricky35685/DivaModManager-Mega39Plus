using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongSearchWindow : Window
    {
        private readonly SongPackSession session;
        private readonly Func<SongSearchResult, CancellationToken, Task> downloadSong;
        private readonly Func<SongSearchResult, CancellationToken, Task> downloadPack;
        private readonly CancellationTokenSource lifetime = new();
        private SongSearchResult[] all = Array.Empty<SongSearchResult>();
        private bool loading;

        internal SongSearchWindow(SongPackSession session,
            Func<SongSearchResult, CancellationToken, Task> downloadSong = null,
            Func<SongSearchResult, CancellationToken, Task> downloadPack = null)
        {
            InitializeComponent();
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            this.downloadSong = downloadSong;
            this.downloadPack = downloadPack;
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 30);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 30);
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e) => await RefreshAsync();

        private void Window_Closed(object sender, EventArgs e)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }

        private async Task RefreshAsync()
        {
            if (loading)
                return;
            loading = true;
            RefreshButton.IsEnabled = false;
            Search.IsEnabled = false;
            StatusText.Text = "正在读取本地歌曲和已缓存的发布页…";
            try
            {
                var token = lifetime.Token;
                all = (await session.SearchSongsAsync(refreshRemote: false, token)).ToArray();
                Render();
                StatusText.Text = "索引已更新。结果会标注本地、GameBanana 或 Diva 云盘来源。";
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                StatusText.Text = "读取歌曲索引失败：" + UserErrorMessage.From(ex);
                Results.ItemsSource = Array.Empty<SongSearchResult>();
            }
            finally
            {
                loading = false;
                RefreshButton.IsEnabled = true;
                Search.IsEnabled = true;
            }
        }

        private void Render()
        {
            var query = Search.Text?.Trim();
            var filtered = SongSearchIndex.Filter(all, query).ToArray();
            Results.ItemsSource = filtered;
            CountText.Text = String.IsNullOrWhiteSpace(query) ? $"共 {all.Length} 首" : $"找到 {filtered.Length} 首 / {all.Length}";
            SearchHint.Visibility = String.IsNullOrWhiteSpace(query) ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.Visibility = String.IsNullOrWhiteSpace(query) ? Visibility.Collapsed : Visibility.Visible;
            if (filtered.Length == 0)
                ShowDetails(null);
            else if (Results.SelectedIndex < 0)
                Results.SelectedIndex = 0;
        }

        private void Search_Changed(object sender, TextChangedEventArgs e) { if (!loading) Render(); }
        private void Search_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { Search.Clear(); e.Handled = true; }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        }
        private void Clear_Click(object sender, RoutedEventArgs e) => Search.Clear();
        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void Results_Changed(object sender, SelectionChangedEventArgs e) => ShowDetails(Results.SelectedItem as SongSearchResult);

        private void ShowDetails(SongSearchResult result)
        {
            DetailTitle.Text = result?.Title ?? "选择歌曲";
            DetailMeta.Text = result == null ? "" : String.Join("  ·  ", new[] { result.PvLabel, result.Artist, result.SourceLabel }.Where(value => !String.IsNullOrWhiteSpace(value)));
            PackText.Text = result?.PackLabel ?? "—";
            AuthorText.Text = result == null || String.IsNullOrWhiteSpace(result.PackAuthor) ? "" : $"作者  {result.PackAuthor}";
            SingleButton.IsEnabled = result?.Release != null && downloadSong != null;
            PackButton.IsEnabled = result?.Release != null && downloadPack != null;
            ActionHint.Text = result == null ? "" : result.LocalEntry != null
                ? "这首歌已在本地曲包中。可以继续下载远程版本，或从右侧选择整包安装。"
                : "单曲下载会在临时目录展开完整包，筛选当前歌曲及其相关资源后再安装，不会把其他歌曲写入本地。";
            if (result != null && downloadSong == null && downloadPack == null)
                ActionHint.Text += " 下载操作将在曲包动态窗口中完成。";
        }

        private async void Single_Click(object sender, RoutedEventArgs e) => await RunDownload(downloadSong, "正在下载并筛选歌曲资源…");
        private async void Pack_Click(object sender, RoutedEventArgs e) => await RunDownload(downloadPack, "正在下载完整曲包…");
        private async Task RunDownload(Func<SongSearchResult, CancellationToken, Task> action, string message)
        {
            if (action == null || Results.SelectedItem is not SongSearchResult result)
                return;
            SingleButton.IsEnabled = PackButton.IsEnabled = false;
            StatusText.Text = message;
            try { await action(result, lifetime.Token); StatusText.Text = "下载并安装完成。"; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { StatusText.Text = "已取消下载。"; }
            catch (Exception ex) { StatusText.Text = "下载失败：" + UserErrorMessage.From(ex); }
            finally { ShowDetails(result); }
        }
    }
}
