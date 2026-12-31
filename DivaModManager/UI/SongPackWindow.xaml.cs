using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow : Window
    {
        private sealed record Section(PackView View, string Title, string Icon, string Hint, string Empty)
        {
            public int Count { get; init; }
            public Thickness Margin => new Thickness(0, View is PackView.Installed or PackView.Recent ? 15 : 0, 0, 0);
        }

        private static readonly Section[] Sections =
        {
            new(PackView.New, "新发布", "\uE8B1", "按首次发布时间排序。已读或已安装的曲包不会因更新再次出现。",
                "没有未读的新发布。可以到“近期更新”看看作者最近发布的公告。"),
            new(PackView.Updates, "待更新", "\uE895", "只提醒已安装或关注的曲包。跳过本次后，下一版仍会提醒。",
                "暂未发现需要更新的曲包。已安装但未关联发布页的曲包可在“已安装”中关联。"),
            new(PackView.Pending, "待导入", "\uE896", "用浏览器打开的链接会留在这里。可拖入完整包，或直接从 Google Drive 安装。",
                "没有等待导入的曲包。通过浏览器下载时，这里会记住你选的版本。"),
            new(PackView.Following, "已关注", "\uE734", "未安装也能关注，后续更新会出现在“待更新”。",
                "尚未关注曲包。可在“新发布”选中曲包并点击关注。"),
            new(PackView.Installed, "已安装", "\uE8B7", "读取本地配置和安装记录。以前手动安装的曲包可以关联发布页。",
                "未找到本地 MEGA39+ 曲包。可从“新发布”选择曲包并导入。"),
            new(PackView.Recent, "近期更新", "\uE81C", "按更新公告时间排序，包含尚未关注的曲包。",
                "暂无更新公告。点击“刷新动态”重新检查。"),
            new(PackView.Diva, "Diva 云盘", "\uE753", "按云盘变动时间排序。首次同步建立基准，之后新增的编号才进入“新发布”。",
                "暂无 Diva 云盘曲包。点击“刷新动态”重新同步。"),
            new(PackView.All, "全部曲包", "\uE8A9", "汇总两个站点和本地曲包。可用发布页地址、香蕉网编号或 DMA:编号 查找。",
                "本地目录为空。请刷新动态或同步完整目录。"),
            new(PackView.Ignored, "已忽略", "\uED1A", "忽略后不再提示或出现在其他列表。恢复后保留原有安装记录。",
                "没有忽略的曲包。")
        };

        private sealed record ListItem(SongPackRow Row, PackView View)
        {
            public string Line
            {
                get
                {
                    var version = Row.Installed ? (Row.NewerVersion ? $"{Row.VersionText} → {Row.RemoteText}" : Row.VersionText) : null;
                    var provider = Row.HasDrive ? "Google Drive" : null;
                    var site = Row.Release?.HasDiva == true ? Row.Release.MirrorId == 0 ? "DMA" : "双站" : null;
                    return String.Join("   ·   ", new[] { version, Row.Author, site, provider }.Where(s => !String.IsNullOrWhiteSpace(s)));
                }
            }
            public string Date => View switch
            {
                PackView.Pending => Row.Preference.Pending.Opened.ToLocalTime().ToString("MM-dd HH:mm"),
                PackView.Diva when Row.Release != null => SongPackRelease.FormatDate(Row.Release.DivaTime),
                PackView.New or PackView.All when Row.Release?.Published > 0 => Row.PublishedText,
                _ => Row.Release != null ? Row.UpdatedText : ""
            };
            public string BadgeBackground => Row.UpdateAvailable ? "#4F3B21" : Row.IsNew ? "#174A42" :
                Row.Preference.Pending != null ? "#23455E" : "#344046";
            public string BadgeText => Row.UpdateAvailable ? "#FFD69B" : Row.IsNew ? "#93EEDC" :
                Row.Preference.Pending != null ? "#B5E1FA" : "#CBD8DD";
        }

        private readonly SongPackSession session;
        private readonly int initialId;
        private readonly string initialFolder;
        private readonly CancellationTokenSource lifetime = new();
        private CancellationTokenSource operation;
        private bool rendering;
        private bool loading;
        private bool closeAfterOperation;
        private PackView view = PackView.New;
        private SongPackRow Selected => (Packs.SelectedItem as ListItem)?.Row;
        internal bool ModsChanged { get; private set; }
        internal event Action<bool> ImportingChanged;

        internal SongPackWindow(SongPackSession session, int id = 0, string folder = null,
            Func<PackDownloadClient> downloadClientFactory = null)
        {
            InitializeComponent();
            this.session = session;
            this.downloadClientFactory = downloadClientFactory ?? (() => new PackDownloadClient());
            initialId = id;
            initialFolder = folder;
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            session.Changed += Session_Changed;
            session.ProgressChanged += ShowProgress;
            loading = true;
            try
            {
                Render();
                ShowProgress();
                var joiningRefresh = session.Refreshing;
                if (joiningRefresh)
                    await session.RefreshAsync();
                else
                    await session.ScanAsync(lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                if (initialId != 0)
                {
                    await LocateAsync(initialId, false);
                    return;
                }
                if (initialFolder != null)
                {
                    var row = session.Rows.FirstOrDefault(r => r.Locals.Any(l =>
                        l.Folder.Equals(initialFolder, StringComparison.OrdinalIgnoreCase)));
                    Navigate(row?.Preference.Ignored == true ? PackView.Ignored : PackView.Installed, row?.Key);
                    if (row == null)
                        Status("选中的模组未识别为 MEGA39+ 曲包。", true);
                }
                else if (session.Rows.Any(row => row.UpdateAvailable))
                    Navigate(PackView.Updates);
                else if (session.Rows.Any(row => row.InView(PackView.Pending)))
                    Navigate(PackView.Pending);
                else if (session.Catalog.Releases.Count > 0 && !session.Rows.Any(row => row.IsNew))
                    Navigate(PackView.Recent);

                if (!joiningRefresh && (session.Catalog.LastRefresh == null || session.Catalog.LastDivaRefresh == null ||
                    DateTimeOffset.UtcNow - session.Catalog.LastRefresh > TimeSpan.FromMinutes(10) ||
                    DateTimeOffset.UtcNow - session.Catalog.LastDivaRefresh > TimeSpan.FromMinutes(10) ||
                    session.Rows.Any(row => row.Id != 0 && row.Installed && row.Release == null && !row.Unavailable)))
                    await RefreshFeedAsync(false, scan: false);
                else
                    ShowSummary();
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                loading = false;
                if (!lifetime.IsCancellationRequested)
                {
                    ShowProgress();
                    Render(Selected?.Key);
                }
            }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (operation != null)
            {
                closeAfterOperation = true;
                operation.Cancel();
                e.Cancel = true;
                Status("正在结束操作，完成后将关闭窗口…");
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            session.Changed -= Session_Changed;
            session.ProgressChanged -= ShowProgress;
            lifetime.Cancel();
        }

        private void Session_Changed()
        {
            if (!lifetime.IsCancellationRequested)
                Render(Selected?.Key);
        }

        private void Navigate(PackView next, string key = null, bool clear = true)
        {
            view = next;
            rendering = true;
            if (clear)
                Search.Clear();
            Render(key);
        }

        private void Render(string key = null)
        {
            rendering = true;
            var sections = Sections.Select(section => section with
            {
                Count = session.Rows.Count(row => row.InView(section.View))
            }).ToArray();
            Navigation.ItemsSource = sections;
            Navigation.SelectedItem = sections.Single(s => s.View == view);
            var selected = (Section)Navigation.SelectedItem;
            ViewTitle.Text = selected.Title;
            ViewHint.Text = selected.Hint;
            var unlinked = session.Rows.Count(r => r.Id == 0 && r.Local != null);
            MatchButton.Visibility = Show(unlinked > 0);
            MatchButton.Content = $"批量关联  {unlinked}";
            var visible = SongPackLibrary.Filter(session.Rows, view, Search.Text)
                .Select(row => new ListItem(row, view)).ToArray();
            var oldIndex = Packs.SelectedIndex;
            Packs.ItemsSource = visible;
            var item = visible.FirstOrDefault(i => i.Row.Key == key);
            if (visible.Length > 0)
            {
                Packs.SelectedItem = item ?? visible[key == null ? 0 : Math.Clamp(oldIndex, 0, visible.Length - 1)];
                Packs.ScrollIntoView(Packs.SelectedItem);
            }
            var searching = !String.IsNullOrWhiteSpace(Search.Text);
            SearchHint.Visibility = Show(!searching);
            ClearButton.Visibility = Show(searching);
            ReadAllButton.Visibility = Show(view == PackView.New && visible.Length > 0);
            ReadAllButton.Content = searching ? "筛选结果标为已读" : "全部标为已读";
            EmptyList.Visibility = Show(visible.Length == 0);
            EmptyText.Text = searching ? "当前列表中没有符合条件的曲包。" :
                session.Refreshing || loading && session.Catalog.LastRefresh == null ? "正在读取曲包信息…" : selected.Empty;
            SearchAllButton.Visibility = Show(searching && view != PackView.All);
            static string Synced(DateTimeOffset? date) => date?.ToLocalTime().ToString("MM-dd HH:mm") ?? "尚未刷新";
            LastSync.Text = $"GB  {Synced(session.Catalog.LastRefresh)}    DMA  {Synced(session.Catalog.LastDivaRefresh)}";
            rendering = false;
            ShowDetails();
        }

        private static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

        private void Navigation_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!rendering && Navigation.SelectedItem is Section section)
            {
                Navigate(section.View);
                ShowSummary();
            }
        }

        private void Packs_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!rendering)
                ShowDetails();
        }

        private void Search_Changed(object sender, TextChangedEventArgs e)
        {
            if (session != null && !rendering)
                Render();
        }

        private async void Search_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
                Search.Clear();
            if (e.Key == Key.Enter && PackPage.TryParse(Search.Text, out var id) && operation == null)
                await LocateAsync(id, false);
        }

        private void Clear_Click(object sender, RoutedEventArgs e) => Search.Clear();
        private void SearchAll_Click(object sender, RoutedEventArgs e) => Navigate(PackView.All, clear: false);

        private void ShowDetails()
        {
            var row = Selected;
            Detail.Visibility = Show(row != null);
            NoDetail.Visibility = Show(row == null);
            Detail.DataContext = row;
            Scroll.ScrollToTop();
            if (row == null)
                return;

            var remote = row.Release;
            var preference = row.Preference;
            var usable = remote != null && !preference.Ignored && !row.Unavailable;
            Subtitle.Text = remote == null ? $"{row.Author}  ·  {row.Status}" :
                remote.Published == 0 ? $"{row.Author}  ·  云盘变动于 {row.UpdatedText}" :
                $"{row.Author}  ·  发布于 {row.PublishedText}  ·  更新于 {row.UpdatedText}";
            PageButton.Visibility = Show(row.Id != 0);
            PageButton.Content = row.Id < 0 ? "Diva 云盘 ↗" : "香蕉网 ↗";
            PageButton.ToolTip = PackPage.Label(row.Id);
            MirrorButton.Visibility = Show(remote?.MirrorId is not (null or 0));
            MirrorButton.Content = remote?.MirrorId < 0 ? "Diva 云盘 ↗" : "香蕉网 ↗";
            MirrorButton.ToolTip = PackPage.Label(remote?.MirrorId ?? 0);
            FollowButton.Visibility = Show(usable || row.Following && !preference.Ignored);
            FollowButton.Content = row.Following ? "取消关注" : "＋ 关注";
            SeenButton.Visibility = Show(row.IsNew);
            IgnoreButton.Visibility = Show(row.Id != 0);
            IgnoreButton.Content = preference.Ignored ? "恢复显示" : "忽略曲包";
            SkipButton.Visibility = Show(usable && (row.UpdateAvailable || row.Skipped));
            SkipButton.Content = row.Skipped ? "撤销跳过" : "跳过本次";
            LinkButton.Visibility = Show(!preference.Ignored && (row.Id == 0 || usable && (!row.Installed || row.Local?.PageId == 0)));
            LinkButton.Content = row.Id == 0 ? "关联发布页" : row.Installed ? "解除关联" : "关联已有目录";
            RecordButton.Visibility = Show(usable && row.Local is { ManifestOnly: false });
            LocalButton.Visibility = Show(row.Local != null);
            PlaylistButton.Visibility = Show(row.Locals.Any(l => !l.ManifestOnly));
            VersionHint.Text = DescribeLocal(row);
            PendingBox.Visibility = Show(preference.Pending != null && !preference.Ignored);
            if (preference.Pending is PendingPack pending)
                PendingText.Text = $"待导入 {pending.Revision.Label}  ·  {pending.Opened.ToLocalTime():MM-dd HH:mm}\n{pending.Source}" +
                    (remote != null && !remote.MatchesStamp(pending.Revision.Stamp) ? "\n作者已有新发布，请核对下载版本。" : "");
            SourcesPanel.Visibility = Show(usable);
            CustomButton.Content = preference.CustomUrl == null ? "添加网盘链接" : "编辑网盘链接";
            var sources = !usable ? Array.Empty<SourceItem>() : GetSources(row).Select(source => new SourceItem(source, row))
                .OrderByDescending(source => source.CanDownload)
                .ThenBy(source => source.Source.OlderThan(remote)).ToArray();
            Sources.ItemsSource = sources;
            SourcesHint.Text = sources.Length == 0 ? "未找到下载链接，请查看作者发布页，也可在这里保存网盘链接。" :
                sources.Any(item => item.CanDownload)
                    ? "下载试听会先保存完整包，听完再决定是否安装。↗ 可在浏览器打开。"
                    : "↗ 在浏览器打开并加入待导入。请勿将增量补丁作为完整包替换。";
            News.Visibility = Show(!String.IsNullOrWhiteSpace(remote?.Description) ||
                !String.IsNullOrWhiteSpace(remote?.Changes) || !String.IsNullOrWhiteSpace(remote?.UpdateTitle));
            NewsTitle.Text = String.IsNullOrWhiteSpace(remote?.UpdateTitle) ? "曲包简介" : remote.UpdateTitle;
            NewsText.Text = String.IsNullOrWhiteSpace(remote?.Changes) ? remote?.Description : remote.Changes;
            History.Visibility = Show(preference.History.Length > 0);
            HistoryText.Text = String.Join("\n", preference.History.Select(entry =>
                $"{entry.Recorded.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {entry.Revision.Label}  ·  {entry.Source}"));
            BackupButton.Visibility = Show(preference.History.Any(entry => entry.Backup != null));
            ImportPanel.Visibility = Show(usable && row.Locals.Length <= 1);
            ImportButton.Content = "从本地导入";
            ImportHint.Text = sources.Any(item => item.CanDownload)
                ? row.Installed ? "更新前会完整备份旧包" : "已有本地完整包？"
                : "已下载？可将完整包拖到此窗口";
        }

        private static string DescribeLocal(SongPackRow row)
        {
            var lines = new List<string>();
            if (row.Installed)
                lines.Add(row.LocalDetails);
            if (row.Local?.ManifestOnly == true)
                lines.Add("仅剩 config.toml 与 mod.json，未找到实际歌曲文件。请核对来源并重新安装完整包。");
            if (row.UpdateAvailable)
                lines.Add(row.UpdateReason);
            if (row.Unavailable)
                lines.Add("发布页已不可用，仅保留上次获取的信息。");
            else if (row.Locals.Length > 1)
                lines.Add("多个目录指向同一发布页，无法确定替换目标。请核对各自的 mod.json。");
            else if (row.Id == 0)
                lines.Add("未关联发布页，关联 GameBanana 或 Diva 云盘后可核对作者版本。");
            else if (row.Receipt != null)
                lines.Add($"记录于 {row.Receipt.Recorded.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {row.Receipt.Source}");
            else if (row.Local != null)
            {
                if (row.Local.LegacyDate > 0)
                    lines.Add($"旧版元数据日期 {SongPackRelease.FormatDate(row.Local.LegacyDate)}，仅供参考。");
                lines.Add("尚无确认过的安装记录。可核对配置并记录已装版本。");
            }
            else if (row.Following)
                lines.Add($"开始关注时的版本  {row.Preference.FollowedAt.Label}");
            else
                lines.Add("已手动安装过此包？请先关联已有目录，避免重复安装。");
            if (row.Skipped)
                lines.Add("已跳过本次提醒，本地版本不变。");
            return String.Join("\n", lines);
        }

        private static IEnumerable<PackSource> GetSources(SongPackRow row)
        {
            var sources = row.Release.Sources;
            PackSource pinned = null;
            if (PackSource.TryParse(row.Preference.CustomUrl, out var url))
            {
                // Pinning an existing link must preserve its version, size and patch warnings.
                pinned = sources.FirstOrDefault(source => source.Url == url.AbsoluteUri) ??
                    new PackSource("我的网盘链接", url.AbsoluteUri);
                yield return pinned;
            }
            foreach (var source in sources.Where(source => source.Url != pinned?.Url))
                yield return source;
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null)
                operation.Cancel();
            else if (session.Refreshing)
                session.CancelRefresh();
            else
                await RefreshFeedAsync(false);
        }

        private async void Full_Click(object sender, RoutedEventArgs e) => await RefreshFeedAsync(true);

        private async Task RefreshFeedAsync(bool full, bool scan = true)
        {
            try
            {
                var task = session.RefreshAsync(full, scan);
                ShowProgress();
                await task;
                if (!lifetime.IsCancellationRequested)
                    ShowSummary();
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                if (!lifetime.IsCancellationRequested)
                {
                    ShowProgress();
                    Render(Selected?.Key);
                }
            }
        }

        private void ShowSummary()
        {
            if (!String.IsNullOrWhiteSpace(session.Warning))
                Status(session.Warning, true);
            else
            {
                var unavailable = session.Rows.Count(row => row.Unavailable && (row.Installed || row.Following));
                Status($"已缓存 {session.Rows.Count(row => row.Release != null)} 个曲包  ·  本地 {session.Rows.Count(row => row.Installed)} 个" +
                    $"  ·  待更新 {session.Rows.Count(row => row.UpdateAvailable)} 个" +
                    (unavailable > 0 ? $"  ·  {unavailable} 个发布页不可用" : ""), unavailable > 0);
            }
        }

        private void ShowProgress()
        {
            var busy = session.Refreshing || operation != null;
            Activity.Visibility = Show(busy);
            FullButton.IsEnabled = MatchButton.IsEnabled = AddPageButton.IsEnabled = !busy && !loading;
            PlaylistButton.IsEnabled = PreviewArchiveButton.IsEnabled = operation == null && (!loading || initialId == 0);
            PreviewImportButton.IsEnabled = !busy && !loading;
            RefreshButton.Content = busy ? "取消" : "刷新动态";
            RefreshButton.IsEnabled = busy || !loading;
            Body.IsEnabled = operation == null;
            ImportButton.IsEnabled = !busy;
            Sources.IsEnabled = !busy && !loading;
            if (session.Refreshing && operation == null)
                Status(session.Progress ?? "正在读取曲包信息…");
        }

        private void Report(Exception ex)
        {
            if (lifetime.IsCancellationRequested)
                return;
            if (ex is OperationCanceledException && (operation == null || operation.IsCancellationRequested || ex is not TaskCanceledException))
            {
                Status("已取消，保留现有记录。");
                return;
            }
            var message = ex is System.Net.Http.HttpRequestException or TaskCanceledException
                ? "无法访问曲包来源，请检查网络后重试。仍可查看本地记录。" : UserErrorMessage.From(ex);
            Status(message, true);
            Global.logger?.WriteLine("曲包动态 · " + ex.Message, LoggerType.Warning);
            if (ex is not System.Net.Http.HttpRequestException && ex is not TaskCanceledException)
                MessageBox.Show(this, message, "曲包动态", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void Status(string message, bool warning = false)
        {
            StatusText.Text = message;
            StatusText.Foreground = warning ? Brushes.Wheat : (Brush)FindResource("Muted");
        }
    }
}
