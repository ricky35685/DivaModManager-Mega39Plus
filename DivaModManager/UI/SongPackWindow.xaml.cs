using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.Audio;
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
            new(PackView.All, "全部曲包", "\uE8A9", "汇总两个站点和本地曲包。可输入发布页地址、“香蕉网 123”或“Diva 云盘 123”。",
                "本地目录为空。请刷新动态或同步完整目录。"),
            new(PackView.Ignored, "已忽略", "\uED1A", "忽略后不再提示或出现在其他列表。恢复后保留原有安装记录。",
                "没有忽略的曲包。")
        };

        private sealed class ListItem(SongPackRow row, PackView view, bool isChecked, Action checkedChanged) : INotifyPropertyChanged
        {
            public SongPackRow Row { get; } = row;
            public bool Checked
            {
                get => field;
                set
                {
                    if (field == value)
                        return;
                    field = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
                    checkedChanged();
                }
            } = isChecked;
            public event PropertyChangedEventHandler PropertyChanged;

            public string Line
            {
                get
                {
                    var version = Row.Installed ? (Row.NewerVersion ? $"{Row.VersionText} → {Row.RemoteText}" : Row.VersionText) : null;
                    var provider = Row.HasDrive ? "Google Drive" : null;
                    var site = Row.Release?.HasDiva == true ? Row.Release.MirrorId == 0 ? "Diva 云盘" : "双站" : null;
                    return String.Join("   ·   ", new[] { version, Row.Author, site, provider }.Where(s => !String.IsNullOrWhiteSpace(s)));
                }
            }
            public string Date => view switch
            {
                PackView.Pending => Row.Preference.Pending.Opened.ToLocalTime().ToString("MM-dd HH:mm"),
                PackView.Diva when Row.Release != null => SongPackRelease.FormatDate(Row.Release.DivaTime),
                PackView.New or PackView.All when Row.Release?.Published > 0 => Row.PublishedText,
                _ => Row.Release != null ? Row.UpdatedText : ""
            };
            public string BadgeBackground => Row.UpdateAvailable ? "#4A3424" : Row.IsNew ? "#164641" :
                Row.Preference.Pending != null ? "#34305C" : "#27394D";
            public string BadgeText => Row.UpdateAvailable ? "#FFCF91" : Row.IsNew ? "#85EFDD" :
                Row.Preference.Pending != null ? "#CBC5FF" : "#C1D1E6";
        }

        private readonly SongPackSession session;
        private readonly int initialId;
        private readonly string initialFolder;
        private readonly CancellationTokenSource lifetime = new();
        private CancellationTokenSource operation;
        private bool rendering;
        private bool loading;
        private bool closeAfterOperation;
        private bool cancellingRefresh;
        private readonly HashSet<int> coverLookupIds = new();
        private CancellationTokenSource coverCancellation;
        private int coverRequest;
        private PackView view = PackView.New;
        private IReadOnlyList<SongPackRow> displayedRows;
        private PackView displayedView;
        private ListItem[] orderedItems;
        private SongPackRow Selected => (Packs.SelectedItem as ListItem)?.Row;
        internal bool ModsChanged { get; private set; }
        internal event Action<bool> ImportingChanged;

        internal SongPackWindow(SongPackSession session, int id = 0, string folder = null,
            Func<PackDownloadClient> downloadClientFactory = null)
        {
            InitializeComponent();
            PackSearchInput.Attach(this, Search, Packs);
            this.session = session;
            OnlinePlayer = new CloudSongPlayer(preview: onlinePreview.Play, stopPreview: onlinePreview.Stop);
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
                // The user can already browse and search cached entries during a slow first scan.
                else if (view == PackView.New && Search.Text.Length == 0)
                {
                    if (session.Rows.Any(row => row.UpdateAvailable))
                        Navigate(PackView.Updates);
                    else if (session.Rows.Any(row => row.InView(PackView.Pending)))
                        Navigate(PackView.Pending);
                    else if (session.Catalog.Releases.Count > 0 && !session.Rows.Any(row => row.IsNew))
                        Navigate(PackView.Recent);
                }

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
            if (batchOpen)
            {
                e.Cancel = true;
                return;
            }
            if (operation != null)
            {
                closeAfterOperation = true;
                e.Cancel = true;
                Status("正在结束操作，完成后将关闭窗口…");
                CancelOperation();
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            session.Changed -= Session_Changed;
            session.ProgressChanged -= ShowProgress;
            lifetime.Cancel();
            coverCancellation?.Cancel();
            onlinePreview.Dispose();
        }

        private void Session_Changed()
        {
            if (!lifetime.IsCancellationRequested)
                Render(Selected?.Key);
        }

        private void Navigate(PackView next, string key = null, bool clear = true)
        {
            view = next;
            Render(key, clearSearch: clear);
        }

        private void Render(string key = null, bool clearSearch = false, bool filtering = false)
        {
            rendering = true;
            try
            {
                if (clearSearch)
                    Search.Clear();
                // A session rebuild replaces Rows. Typing in the search box doesn't
                // change the navigation counts, ordering, or the selected pack.
                if (!ReferenceEquals(displayedRows, session.Rows) || displayedView != view)
                    UpdateSection();
                var section = (Section)Navigation.SelectedItem;
                var query = new PackQuery(Search.Text);
                var visible = query.Empty ? orderedItems : orderedItems.Where(i => i.Row.Matches(query)).ToArray();
                if (!filtering || Packs.ItemsSource is not ListItem[] previous ||
                    !previous.AsSpan().SequenceEqual(visible))
                {
                    var oldIndex = filtering || key == null ? 0 : Packs.SelectedIndex;
                    var item = filtering && Packs.SelectedItem is ListItem selected
                        ? (visible.Contains(selected) ? selected : null)
                        : key == null ? null : visible.FirstOrDefault(i => i.Row.Key == key);
                    Packs.ItemsSource = visible;
                    if (visible.Length > 0)
                    {
                        Packs.SelectedItem = item ?? visible[Math.Clamp(oldIndex, 0, visible.Length - 1)];
                        Packs.ScrollIntoView(Packs.SelectedItem);
                    }
                    ReconcileChecks(visible);
                }
                ViewTitle.Text = query.Empty ? section.Title : $"{section.Title}  ·  {visible.Length}";
                SearchHint.Visibility = Show(query.Empty);
                ClearButton.Visibility = Show(!query.Empty);
                ReadAllButton.Content = query.Empty ? "全部标为已读" : "筛选结果标为已读";
                EmptyList.Visibility = Show(visible.Length == 0);
                EmptyText.Text = !query.Empty ? "当前列表中没有符合条件的曲包。" :
                    session.Refreshing || loading && session.Catalog.LastRefresh == null ? "正在读取曲包信息…" : section.Empty;
                SearchAllButton.Visibility = Show(!query.Empty && view != PackView.All);
            }
            finally { rendering = false; }
            if (!ReferenceEquals(Detail.DataContext, Selected))
                ShowDetails();
        }

        private void UpdateSection()
        {
            var rows = session.Rows;
            if (!ReferenceEquals(displayedRows, rows))
            {
                Navigation.ItemsSource = Sections.Select(section => section with
                {
                    Count = rows.Count(row => row.InView(section.View))
                }).ToArray();
                static string Synced(DateTimeOffset? date) => date?.ToLocalTime().ToString("MM-dd HH:mm") ?? "尚未刷新";
                LastSync.Text = $"香蕉网  {Synced(session.Catalog.LastRefresh)}    Diva 云盘  {Synced(session.Catalog.LastDivaRefresh)}";
            }
            var section = Navigation.Items.Cast<Section>().Single(s => s.View == view);
            Navigation.SelectedItem = section;
            ViewHint.Text = section.Hint;
            // Keep checks across a rescan in this category. Switching categories
            // starts a new selection, even if both views contain the same pack.
            var previouslyChecked = displayedView == view && orderedItems != null
                ? orderedItems.Where(i => i.Checked).Select(i => i.Row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            Action changed = RefreshBatchBar;
            orderedItems = SongPackLibrary.Filter(rows, view, null)
                .Select(row => new ListItem(row, view, previouslyChecked is { Count: > 0 } && previouslyChecked.Contains(row.Key), changed))
                .ToArray();
            displayedRows = rows;
            displayedView = view;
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

        private void SearchSongs_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null || loading || session.Refreshing)
                return;
            var window = new SongSearchWindow(session, DownloadSearchSongAsync, DownloadSearchPackAsync) { Owner = this };
            window.ShowDialog();
        }

        private void Search_Changed(object sender, TextChangedEventArgs e)
        {
            if (session != null && !rendering)
                Render(filtering: true);
        }

        private async void Search_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || e.IsRepeat)
                return;
            e.Handled = true;
            if (PackPage.TryParseInput(Search.Text, out var id))
            {
                if (operation == null && !loading && !session.Refreshing)
                    await LocateAsync(id, false);
                else
                    Status("正在处理其他操作，请稍后再查找发布页。");
            }
            else if (Selected != null)
                Packs.Focus();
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
            ResetPackCover(row);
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
            var canUnlink = !String.IsNullOrWhiteSpace(preference.LinkedFolder) &&
                (!row.Installed || row.Local?.PageId == 0 &&
                    String.Equals(preference.LinkedFolder, row.Local.Folder, StringComparison.OrdinalIgnoreCase));
            LinkButton.Visibility = Show(row.Id == 0 || canUnlink || SongPackSession.AvailableForLink(row));
            LinkButton.Content = row.Id == 0 ? "关联发布页" : canUnlink ? "解除关联" : "关联已有目录";
            RecordButton.Visibility = Show(usable && row.Local is { ManifestOnly: false });
            LocalButton.Visibility = Show(row.Local != null);
            PlaylistButton.Visibility = Show(row.Locals.Any(l => !l.ManifestOnly));
            PlaylistButton.Content = remote == null ? "▶  曲目与试听" : "▶  本地试听";
            OnlineButton.Visibility = Show(remote != null);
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
                    ? "在线试听无需下载曲包。↗ 在浏览器打开并加入待导入。"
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

        private void ResetPackCover(SongPackRow row)
        {
            coverRequest++;
            coverCancellation?.Cancel();
            PackCover.Source = null;
            PackCoverState.Text = row?.Release == null ? "" : "正在读取封面…";
            PackCoverState.Visibility = row?.Release == null ? Visibility.Collapsed : Visibility.Visible;
            PackCoverFrame.Visibility = row?.Release == null ? Visibility.Collapsed : Visibility.Visible;
            if (row?.Release is not { } release)
                return;
            if (release.Cover is Uri cover)
            {
                _ = LoadPackCoverAsync(coverRequest, cover);
                return;
            }
            _ = LookupPackCoverAsync(release, coverRequest);
        }

        private async Task LoadPackCoverAsync(int request, Uri cover)
        {
            coverCancellation?.Dispose();
            var current = coverCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            try
            {
                var image = await RemotePreview.LoadAsync(cover, 320, current.Token);
                if (request != coverRequest || current.IsCancellationRequested)
                    return;
                PackCover.Source = image;
                PackCoverState.Text = image == null ? "暂无封面" : "";
                PackCoverState.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (Exception ex) when (RemotePreview.IsImageError(ex) || ex is InvalidDataException)
            {
                if (request == coverRequest)
                {
                    PackCover.Source = null;
                    PackCoverState.Text = "封面暂不可用";
                    PackCoverState.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                if (ReferenceEquals(coverCancellation, current))
                {
                    coverCancellation = null;
                    current.Dispose();
                }
            }
        }

        private async Task LookupPackCoverAsync(SongPackRelease release, int request)
        {
            var ids = new[] { release.Id, release.MirrorId }.Where(PackPage.IsRemote).Distinct()
                .Where(coverLookupIds.Add).ToArray();
            foreach (var id in ids)
            {
                try { await session.LookupAsync(id, lifetime.Token); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (Exception) { }
                var current = session.Rows.FirstOrDefault(item => item.MatchesPage(release.Id))?.Release;
                if (current?.Cover is Uri cover)
                {
                    if (request == coverRequest)
                        _ = LoadPackCoverAsync(request, cover);
                    return;
                }
            }
            if (request == coverRequest && !lifetime.IsCancellationRequested &&
                session.Rows.FirstOrDefault(item => item.MatchesPage(release.Id))?.Release?.Cover == null)
            {
                PackCoverState.Text = "暂无封面";
                PackCoverState.Visibility = Visibility.Visible;
            }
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
            if (batchOpen)
                return;
            if (operation != null)
                CancelOperation();
            else if (session.Refreshing)
            {
                cancellingRefresh = true;
                ShowProgress();
                session.CancelRefresh();
            }
            else
                await RefreshFeedAsync(false);
        }

        private void CancelOperation()
        {
            if (operation == null || operation.IsCancellationRequested)
                return;
            RefreshButton.IsEnabled = false;
            RefreshButton.Content = "正在取消…";
            if (!closeAfterOperation)
                Status("正在取消并清理临时文件…");
            operation.Cancel();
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
            if (!session.Refreshing)
                cancellingRefresh = false;
            var cancelling = cancellingRefresh || operation?.IsCancellationRequested == true;
            Activity.Visibility = Show(busy);
            FullButton.IsEnabled = MatchButton.IsEnabled = AddPageButton.IsEnabled = !busy && !loading;
            PlaylistButton.IsEnabled = PreviewArchiveButton.IsEnabled = operation == null && (!loading || initialId == 0);
            OnlineButton.IsEnabled = PreviewImportButton.IsEnabled = !busy && !loading;
            RefreshButton.Content = batchOpen ? "批量处理中" : cancelling ? "正在取消…" : busy ? "取消" : "刷新动态";
            RefreshButton.IsEnabled = !batchOpen && !cancelling && (busy || !loading);
            BatchBar.IsEnabled = ReadAllButton.IsEnabled = !busy && !loading;
            Body.IsEnabled = operation == null;
            LinkButton.IsEnabled = RecordButton.IsEnabled = ImportButton.IsEnabled =
                Sources.IsEnabled = !busy && !loading;
            if (session.Refreshing && operation == null)
                Status(cancellingRefresh ? "正在取消刷新…" : session.Progress ?? "正在读取曲包信息…");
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
            Global.logger?.WriteLine("曲包动态 · " + message, LoggerType.Warning);
            if (ex is not System.Net.Http.HttpRequestException && ex is not TaskCanceledException)
                ManagerPrompt.Show(this, message, "曲包动态", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void Status(string message, bool warning = false)
        {
            StatusText.Text = message;
            StatusText.Foreground = warning ? Brushes.Wheat : (Brush)FindResource("Muted");
        }
    }
}
