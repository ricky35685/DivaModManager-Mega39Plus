using Microsoft.Win32;
using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DivaModManager.UI
{
    public partial class SongManagerWindow : Window
    {
        private SongRow[] songs = Array.Empty<SongRow>();
        private IReadOnlyList<InterruptedRepair> interrupted = Array.Empty<InterruptedRepair>();
        private readonly SongEditService editService = new SongEditService();
        private readonly SongRunStatusOverrideStore runStatusOverrideStore = new SongRunStatusOverrideStore();
        private readonly GameQuickSongJumpService quickSongJumpService = new GameQuickSongJumpService();
        private SongArtworkService artworkService;
        internal SongArtworkService.ArchiveCache ArchiveCache { get; set; }
        internal string ArtworkCachePath { get; set; }
        internal SongCoverLoader Covers { get; private set; }
        private readonly string modsFolder;
        private string selectedModRoot;

        private ListCollectionView songsView;
        private CancellationTokenSource scanCancellation;
        private CancellationTokenSource operationCancellation;
        private CancellationTokenSource artworkPreviewCancellation;
        private SongArtworkKind selectedArtworkKind = SongArtworkKind.Jacket;
        private bool initialized;
        private bool isBusy;
        private bool writeOperationInProgress;
        private bool closeRequested;
        private bool jumpInProgress;

        public SongManagerWindow()
            : this(GetConfiguredModsFolder(), null)
        {
        }

        public SongManagerWindow(string selectedModRoot)
            : this(GetConfiguredModsFolder(), selectedModRoot)
        {
        }

        public SongManagerWindow(string modsFolder, string selectedModRoot)
        {
            InitializeComponent();

            this.modsFolder = modsFolder ?? String.Empty;
            this.selectedModRoot = NormalizePath(selectedModRoot);
            artworkService = new SongArtworkService(this.modsFolder, editService);
            AudioBar.Step += StepTrack;
            AudioBar.Changed += () => SongGrid.Tag = AudioBar.Playing ? "Playing" : null;
            AudioBar.VoiceSelected += file =>
            {
                if (file != null && SongGrid.SelectedItem is SongRow row)
                {
                    AudioSource.Text = SongCatalogService.DescribeSource(modsFolder, row.Entry.ModRoot, file.Path);
                    LocateAudio.Tag = file.Path;
                }
            };
            Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width - 30));
            Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height - 30));

            songsView = new ListCollectionView(Array.Empty<SongRow>());
            InitializeFilterOptions();
            JacketArtworkButton.IsChecked = true;
            initialized = true;
            UpdateSelectionDetails(null);
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await RefreshSongsAsync();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (!writeOperationInProgress)
                return;

            closeRequested = true;
            e.Cancel = true;
            const string message = "正在完成文件写入或回滚，完成后将关闭窗口…";
            SetOperationOverlay(true, message);
            StatusText.Text = message;
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            if (writeOperationInProgress)
                return;

            scanCancellation?.Cancel();
            _ = Covers?.StopAsync();
            artworkPreviewCancellation?.Cancel();
            artworkPreviewCancellation?.Dispose();
        }

        private async Task RefreshSongsAsync(bool verifyAudio = false, bool forceArtwork = false)
        {
            if (isBusy)
                return;

            SetBusyState(true);
            try
            {
                await ReloadSongsAsync(verifyAudio, forceArtwork);
            }
            finally
            {
                SetBusyState(false);
            }
        }

        private async Task<bool> ReloadSongsAsync(bool verifyAudio = false, bool forceArtwork = false,
            string verifiedPack = null)
        {
            CancelArtworkPreview();
            scanCancellation?.Cancel();
            scanCancellation?.Dispose();
            scanCancellation = new CancellationTokenSource();
            var cancellationToken = scanCancellation.Token;
            var selectedKey = GetSelectionKey(SongGrid.SelectedItem as SongRow);

            SetListState(ListState.Loading, verifyAudio ? "正在深度检查…" : "正在扫描曲包…", "正在核对加载配置、歌曲数据库和关联资源");
            StatusText.Text = "正在扫描本地曲包…";
            CancelScanButton.Visibility = Visibility.Visible;

            try
            {
                ValidateModsFolder();
                var progress = new Progress<string>(message =>
                {
                    if (!cancellationToken.IsCancellationRequested && isBusy)
                        StateMessageText.Text = StatusText.Text = message;
                });
                var (scanned, cache, pending, rows) = await Task.Run(() =>
                {
                    var previous = forceArtwork ? null : ArchiveCache ??
                        SongArtworkService.ArchiveCache.Read(modsFolder, ArtworkCachePath);
                    var scan = SongCatalogService.ScanLibrary(modsFolder, cancellationToken, editService,
                        verifyAudio, progress, previous, verifiedPack);
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = new SongArtworkService.ArchiveCache(scan.Artwork);
                    if (previous?.Count != current.Count || scan.Artwork.ArchiveSnapshotBuildCount != 0)
                        current.Save(ArtworkCachePath);
                    IReadOnlyList<InterruptedRepair> incomplete = Array.Empty<InterruptedRepair>();
                    try { incomplete = RepairJournal.Interrupted(modsFolder, cancellationToken); }
                    catch (Exception ex) when (ModLoader.IsConfigError(ex))
                    {
                        Global.logger?.WriteLine($"无法读取中断恢复记录。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                    }
                    return (scan, current, incomplete, BuildRows(scan, cancellationToken));
                }, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                library = scanned;
                interrupted = pending;
                RecoveryButton.Visibility = interrupted.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                RecoveryButton.Content = $"中断恢复  {interrupted.Count}";
                artworkService = library.Artwork;
                ArchiveCache = cache;
                _ = Covers?.StopAsync();
                Covers = new SongCoverLoader((entry, token) => scanned.Artwork.LoadListCover(entry, true, token));
                updating = true;
                songs = rows;
                RefreshLibrarySummary();
                RefreshDifficultyFilterOptions(library.Songs.Select(song => song.Entry));
                RefreshPacks();
                // Swap in a complete result. Mutating a bound ObservableCollection
                // while its view defers refresh breaks WPF selection currency.
                songsView = new ListCollectionView(songs) { Filter = CreateSongFilter() };
                ApplySort();
                SongGrid.ItemsSource = songsView;
                updating = false;
                RestoreSelection(selectedKey);
                UpdateViewSummary();
                var count = songs.Count(row => row.Playable);
                StatusText.Text = verifyAudio ? $"深度检查完成  ·  已检查 {count} 条可试听记录的选歌片段  ·  {library.OrderNote}" :
                    $"{library.OrderNote}  ·  深度检查可静音验证选歌片段";
                return true;
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消检查，保留上次扫描结果。";
                if (library != null)
                    UpdateViewSummary();
                else
                    SetListState(ListState.Empty, "已取消检查", "重新扫描以读取曲包。", true);
                return false;
            }
            catch (Exception exception)
            {
                SetListState(ListState.Error, "无法读取歌曲", UserErrorMessage.From(exception), true);
                StatusText.Text = "歌曲扫描失败";
                Global.logger?.WriteLine($"扫描自定义歌曲失败。{UserErrorMessage.From(exception)}", LoggerType.Error);
                return false;
            }
            finally
            {
                updating = false;
                CancelScanButton.Visibility = Visibility.Collapsed;
            }
        }

        private SongRow[] BuildRows(SongLibrary source, CancellationToken token)
        {
            var rows = new SongRow[source.Songs.Count];
            for (var index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var track = source.Songs[index];
                if (!track.Entry.IsOrphanResourceEntry)
                    runStatusOverrideStore.Apply(track.Entry);
                // Build the searchable text and sort keys off the dispatcher.
                rows[index] = new SongRow(track);
            }
            return rows;
        }

        private Predicate<object> CreateSongFilter()
        {
            // Resolve the pack, query and control values once per refresh.
            // The rows and pack picker refer to the same scan's pack objects.
            var selected = SelectedPack;
            var packs = selected == null && !String.IsNullOrWhiteSpace(PackSearch.Text)
                ? PackList.Items.Cast<LibraryPack>().ToHashSet() : null;
            var concernFilter = concern;
            var pv = samePv;
            var difficulty = (DifficultyFilterBox.SelectedItem as DifficultyFilterOption)?.NormalizedName;
            var level = LevelFilterBox.SelectedItem as LevelFilterOption;
            var status = RunStatusFilterBox.SelectedItem as RunStatusFilterOption;
            var query = SearchBox.Text.Trim();
            if (selected == null && packs == null && concernFilter == SongConcern.None && !pv.HasValue &&
                difficulty == null && level?.NumericLevel == null && level?.IsUnknown != true &&
                status?.Status == null && status?.HasOrphanResourcesOnly != true && query.Length == 0)
                return null;

            // Chinese titles and numeric IDs need no case folding. Pick the
            // comparison once rather than folding each long multilingual index.
            var comparison = query.ToUpperInvariant() == query.ToLowerInvariant()
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return item => item is SongRow row &&
                (selected == null || selected == row.Track.Pack) &&
                (packs == null || packs.Contains(row.Track.Pack)) &&
                (pv == null || row.PvId == pv) &&
                row.Track.Has(concernFilter) &&
                (status?.HasOrphanResourcesOnly != true || row.Entry.HasOrphanResources) &&
                (status?.Status is not SongRunStatus required || !row.IsOrphanResourceEntry && row.RunStatus == required) &&
                MatchesDifficultyFilters(row.Entry, difficulty, level?.NumericLevel, level?.IsUnknown == true) &&
                (query.Length == 0 || row.SearchText.Contains(query, comparison));
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!initialized)
                return;

            if (!updating)
                samePv = null;
            var hasSearch = !String.IsNullOrWhiteSpace(SearchBox.Text);
            SearchPlaceholder.Visibility = hasSearch ? Visibility.Collapsed : Visibility.Visible;
            ClearSearchButton.Visibility = hasSearch ? Visibility.Visible : Visibility.Collapsed;
            RefreshFilteredView();
        }

        private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void FilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (initialized)
                RefreshFilteredView();
        }

        private void RefreshFilteredView()
        {
            if (updating || !initialized || library == null)
                return;
            songsView.Filter = CreateSongFilter();
            UpdateViewSummary();
        }

        private void UpdateViewSummary()
        {
            var ids = new HashSet<int>();
            var orphans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var playableCount = 0;
            foreach (SongRow row in songsView)
            {
                if (!row.IsOrphanResourceEntry && !row.Entry.IsMetadataFragment)
                    ids.Add(row.PvId);
                if (row.Playable)
                    playableCount++;
                foreach (var resource in row.Entry.OrphanResources)
                    orphans.Add(resource.Path);
            }
            var songCount = ids.Count;
            var orphanCount = orphans.Count;
            CountText.Text = orphanCount > 0
                ? $"{songCount} 首 · {orphanCount} 个废案"
                : $"{songCount} 首歌曲";

            var pack = SelectedPack;
            ScopeTitle.Text = samePv.HasValue ? $"PV {samePv} 的全部来源" : pack?.Name ?? "全部曲包";
            ScopeSummary.Text = pack?.Caption ?? (String.IsNullOrWhiteSpace(PackSearch.Text)
                ? "可按歌名、资源文件或检查提示搜索" : $"已筛选 {PackList.Items.Count} 个曲包");
            ScopeTitle.ToolTip = pack?.Details;
            ScopeSummary.ToolTip = ScopeSummary.Text;
            if (songsView.IsEmpty)
            {
                var filtered = library?.Packs.Count > 0;
                SetListState(
                    ListState.Empty,
                    pack?.Songs.Count == 0 ? "曲包中未识别到歌曲" : filtered ? "没有匹配的歌曲" : "未找到本地曲包",
                    pack?.Songs.Count == 0 ? "请查看右侧的目录和配置检查。" :
                    filtered ? "请调整筛选条件或选择左侧曲包查看配置问题。" : "可导入完整的 MEGA39+ 曲包");
                UpdateSelectionDetails(null);
            }
            else
            {
                SetListState(ListState.Ready, String.Empty, String.Empty);
                if (SongGrid.SelectedItem == null)
                    SongGrid.SelectedIndex = 0;
                AudioBar.EnableSteps(playableCount > 1);
            }
        }

        private void SongGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updating)
                return;
            DetailsScroller.ScrollToHome();
            UpdateSelectionDetails(SongGrid.SelectedItem as SongRow);
        }

        private void UpdateSelectionDetails(SongRow row)
        {
            var hasSelection = row != null && !isBusy;
            ShowDiagnostics(row);
            if (hasSelection && !row.Entry.IsOrphanResourceEntry)
            {
                AudioBar.Visibility = Visibility.Visible;
                AudioBar.SetSongs(row.Track.Audio, PreviewTrack.ExplainMissing(row.Entry), row.Entry.PreviewStart);
            }
            else
            {
                AudioBar.Visibility = Visibility.Collapsed;
                _ = AudioBar.StopAsync();
            }
            var isSongPatch = row?.Entry.IsSongPatch == true;
            var isOrphanResourceEntry = row?.Entry.IsOrphanResourceEntry == true;
            var isReadOnlyEntry = isSongPatch || isOrphanResourceEntry || row?.Entry.HasStockExtension == true;
            var canEditMetadata = hasSelection &&
                                  !isReadOnlyEntry &&
                                  !String.IsNullOrWhiteSpace(row.Entry.DatabasePath) &&
                                  File.Exists(row.Entry.DatabasePath);
            SongNameBox.IsEnabled = canEditMetadata;
            SongNameEnglishBox.IsEnabled = canEditMetadata;
            SongNameReadingBox.IsEnabled = canEditMetadata;
            SaveMetadataButton.IsEnabled = canEditMetadata;
            ManualRunStatusBox.IsEnabled = hasSelection && !isOrphanResourceEntry;
            SaveRunStatusOverrideButton.IsEnabled = hasSelection && !isOrphanResourceEntry;
            ReplaceArtworkButton.IsEnabled = false;
            OpenFolderButton.IsEnabled = hasSelection;
            DeleteSongButton.IsEnabled = hasSelection && !isReadOnlyEntry;
            ArtworkControlsPanel.IsEnabled = hasSelection && !isOrphanResourceEntry;
            JumpToGameButton.IsEnabled = hasSelection && !isOrphanResourceEntry && !jumpInProgress && row.PvId > 0;
            JumpToGameButton.ToolTip = hasSelection
                ? "将这首歌写入正在运行的 MEGA39+ 选歌界面（Ctrl+Enter）"
                : "先选择一首歌曲";

            const string patchProtectionMessage =
                "这是歌曲补丁，会复用或扩展其他歌曲。为避免破坏补丁与原曲的关系，不能修改歌名或删除；仍可预览图片并打开目录。";
            const string orphanProtectionMessage =
                "这是未被歌曲数据库声明的废案资源，只提供查看和定位；不会参与歌曲运行判断，也不会随“删除歌曲”处理。";
            var protectionMessage = isOrphanResourceEntry
                ? orphanProtectionMessage
                : patchProtectionMessage;
            var metadataToolTip = isReadOnlyEntry ? protectionMessage : null;
            SongNameBox.ToolTip = metadataToolTip;
            SongNameEnglishBox.ToolTip = metadataToolTip;
            SongNameReadingBox.ToolTip = metadataToolTip;
            SaveMetadataButton.ToolTip = metadataToolTip;
            DeleteSongButton.ToolTip = isReadOnlyEntry
                ? protectionMessage
                : hasSelection
                    ? "删除数据库条目和独占资源，并在修改前创建备份"
                    : null;
            PatchWriteProtectionText.Text = protectionMessage;
            PatchWriteProtectionText.Visibility = isReadOnlyEntry ? Visibility.Visible : Visibility.Collapsed;

            if (row == null)
            {
                DetailsTitleText.Text = "未选择歌曲";
                DetailsMetaText.Text = "请从左侧列表中选择歌曲";
                DetailsAuthorText.Text = String.Empty;
                DetailsAuthorText.Visibility = Visibility.Collapsed;
                JumpToGameButton.IsEnabled = false;
                JumpToGameButton.ToolTip = "先选择一首歌曲";
                SongNameBox.Clear();
                SongNameEnglishBox.Clear();
                SongNameReadingBox.Clear();
                DetailsDifficultiesLabel.Text = "难度谱面";
                DetailsDifficultiesText.Text = "—";
                DetailsRunStatusText.Text = "—";
                DetailsRunStatusText.Foreground = Brushes.White;
                ManualRunStatusBox.SelectedItem = ManualRunStatusOption.Automatic;
                ManualRunStatusHintText.Text = String.Empty;
                ManualRunStatusHintText.Visibility = Visibility.Collapsed;
                DetailsAssetStatusText.Text = "—";
                DetailsWarningText.Text = String.Empty;
                DetailsWarningText.Visibility = Visibility.Collapsed;
                ConflictSourcesItems.ItemsSource = null;
                ConflictSourcesPanel.Visibility = Visibility.Collapsed;
                PatchSourcesItems.ItemsSource = null;
                PatchSourcesPanel.Visibility = Visibility.Collapsed;
                OrphanResourcesItems.ItemsSource = null;
                OrphanResourcesPanel.Visibility = Visibility.Collapsed;
                ClearArtworkPreview("请选择歌曲");
                return;
            }

            DetailsTitleText.Text = row.SongName;
            var officialMarker = row.Entry.IsMega39PlusOfficialPvId ? " · 官曲编号" : String.Empty;
            DetailsMetaText.Text = $"PV {row.PvIdDisplay} · {row.ModName} · {row.FormatDisplayName}{officialMarker}";
            DetailsAuthorText.Text = String.IsNullOrWhiteSpace(row.Entry.AuthorSummary)
                ? String.Empty
                : $"作者：{row.Entry.AuthorSummary}";
            DetailsAuthorText.Visibility = String.IsNullOrWhiteSpace(DetailsAuthorText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            SongNameBox.Text = row.Entry.SongName;
            SongNameEnglishBox.Text = row.Entry.SongNameEnglish;
            SongNameReadingBox.Text = row.Entry.SongNameReading;
            DetailsDifficultiesLabel.Text = isOrphanResourceEntry
                ? "难度谱面"
                : $"难度谱面（{row.Entry.Difficulties.Count}）";
            DetailsDifficultiesText.Text = isOrphanResourceEntry
                ? "废案文件不作为可选难度载入"
                : FormatDifficulties(row.Entry.Difficulties);
            DetailsRunStatusText.Text = row.RunStatusTooltip;
            DetailsRunStatusText.Foreground = row.RunStatus switch
            {
                SongRunStatus.Broken => new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                SongRunStatus.Warning => new SolidColorBrush(Color.FromRgb(255, 209, 102)),
                _ => new SolidColorBrush(Color.FromRgb(228, 228, 228))
            };
            ManualRunStatusBox.SelectedItem = isOrphanResourceEntry
                ? ManualRunStatusOption.Automatic
                : ManualRunStatusOption.ForStatus(row.Entry.ManualRunStatusOverride);
            ManualRunStatusHintText.Text = isOrphanResourceEntry
                ? String.Empty
                : row.Entry.HasManualRunStatusOverride
                ? $"已保存人工覆盖；自动判断仍为“{FormatRunStatus(row.Entry.AutomaticRunStatus)}”，自动诊断内容未被修改。"
                : "当前使用自动扫描结果。";
            ManualRunStatusHintText.Foreground = row.Entry.HasManualRunStatusOverride
                ? new SolidColorBrush(Color.FromRgb(118, 199, 192))
                : new SolidColorBrush(Color.FromRgb(168, 168, 168));
            ManualRunStatusHintText.Visibility = isOrphanResourceEntry
                ? Visibility.Collapsed
                : Visibility.Visible;
            DetailsAssetStatusText.Text = row.AssetStatusDisplay;
            DetailsWarningText.Text = row.Entry.WarningsDisplay;
            DetailsWarningText.Visibility = String.IsNullOrWhiteSpace(row.Entry.WarningsDisplay)
                ? Visibility.Collapsed
                : Visibility.Visible;
            ConflictSourcesItems.ItemsSource = row.Entry.IdConflictSources;
            ConflictSourcesLabel.Text = row.Entry.HasIdConflict
                ? $"PV 编号冲突路径（{row.Entry.IdConflictSources.Count}）"
                : $"同一 PV 的来源（{row.Entry.IdConflictSources.Count}）";
            ConflictSourcesLabel.Foreground = row.Entry.HasIdConflict
                ? new SolidColorBrush(Color.FromRgb(255, 138, 128))
                : new SolidColorBrush(Color.FromRgb(168, 168, 168));
            ConflictSourcesPanel.Visibility = row.Entry.IdConflictSources.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            PatchSourcesItems.ItemsSource = row.Entry.PatchSources;
            PatchSourcesLabel.Text = $"已启用的歌曲补丁（{row.Entry.PatchSources.Count}）";
            PatchSourcesPanel.Visibility = row.Entry.PatchSources.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            OrphanResourcesItems.ItemsSource = row.Entry.OrphanResources;
            OrphanResourcesLabel.Text = $"废案资源（{row.Entry.OrphanResources.Count}）";
            OrphanResourcesPanel.Visibility = row.Entry.HasOrphanResources
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (hasSelection && !isOrphanResourceEntry && ArtTab.IsChecked == true)
                _ = LoadArtworkPreviewAsync(row);
            else if (isOrphanResourceEntry)
                ClearArtworkPreview("废案资源不参与歌曲图片预览");
            else
                CancelArtworkPreview();
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshSongsAsync(forceArtwork:
                System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control));
        }

        private void SaveRunStatusOverrideButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            var option = ManualRunStatusBox.SelectedItem as ManualRunStatusOption;
            if (row == null || option == null || row.Entry.IsOrphanResourceEntry)
                return;

            try
            {
                if (option.Status.HasValue)
                    runStatusOverrideStore.Set(row.Entry, option.Status.Value);
                else
                    runStatusOverrideStore.Clear(row.Entry);

                row.NotifyRunStatusChanged();
                RefreshFilteredView();
                UpdateSelectionDetails(SongGrid.SelectedItem as SongRow);
                StatusText.Text = option.Status.HasValue
                    ? $"已将 PV {row.PvId} 人工标记为{FormatRunStatus(option.Status.Value)}"
                    : $"PV {row.PvId} 已恢复自动运行判定";
            }
            catch (Exception exception)
            {
                ManagerPrompt.Show(
                    this,
                    $"无法保存人工运行判定。{Environment.NewLine}{UserErrorMessage.From(exception)}",
                    "保存失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async void StateActionButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshSongsAsync();
        }

        private async void SaveMetadataButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            if (row == null)
                return;
            if (row.Entry.IsOrphanResourceEntry)
            {
                ManagerPrompt.Show(
                    this,
                    "废案资源没有歌曲数据库条目，不能修改歌名。可使用右侧的文件按钮定位并手动检查。",
                    "废案资源为只读",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
            if (row.Entry.IsSongPatch)
            {
                ManagerPrompt.Show(
                    this,
                    "歌曲补丁会复用或扩展其他歌曲，不能修改歌名。请打开其模组目录进行管理。",
                    "歌曲补丁受保护",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var update = new SongMetadataUpdate
            {
                SongName = SongNameBox.Text.Trim(),
                SongNameEnglish = SongNameEnglishBox.Text.Trim(),
                SongNameReading = SongNameReadingBox.Text.Trim()
            };

            if (String.IsNullOrWhiteSpace(update.SongName))
            {
                ManagerPrompt.Show(this, "歌名不能为空。", "无法保存", MessageBoxButton.OK, MessageBoxImage.Warning);
                SongNameBox.Focus();
                return;
            }

            await RunEditAsync(
                cancellationToken => UpdateMetadataAsync(row.Entry, update, cancellationToken),
                "正在保存歌曲名称…",
                "歌曲名称已保存");
        }

        private async void ReplaceArtworkButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            if (row == null || row.Entry.IsOrphanResourceEntry)
                return;

            var dialog = new OpenFileDialog
            {
                Title = $"选择新的{SongArtworkService.GetKindDisplayName(selectedArtworkKind)}",
                Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            await RunEditAsync(
                cancellationToken => artworkService.ReplaceAsync(
                    row.Entry,
                    selectedArtworkKind,
                    dialog.FileName,
                    cancellationToken),
                $"正在替换{SongArtworkService.GetKindDisplayName(selectedArtworkKind)}…",
                $"{SongArtworkService.GetKindDisplayName(selectedArtworkKind)}已替换");
        }

        private void ArtworkKind_Checked(object sender, RoutedEventArgs e)
        {
            if (sender == ThumbnailArtworkButton)
                selectedArtworkKind = SongArtworkKind.Thumbnail;
            else if (sender == BackgroundArtworkButton)
                selectedArtworkKind = SongArtworkKind.Background;
            else
                selectedArtworkKind = SongArtworkKind.Jacket;

            if (initialized)
                _ = LoadArtworkPreviewAsync(SongGrid.SelectedItem as SongRow);
        }

        private async Task LoadArtworkPreviewAsync(SongRow row)
        {
            CancelArtworkPreview();
            ReplaceArtworkButton.IsEnabled = false;
            if (row == null || isBusy || row.Entry.IsOrphanResourceEntry)
            {
                ClearArtworkPreview(row == null
                    ? "请选择歌曲"
                    : row.Entry.IsOrphanResourceEntry
                        ? "废案资源不参与歌曲图片预览"
                        : "操作完成后刷新预览");
                return;
            }

            artworkPreviewCancellation = new CancellationTokenSource();
            var cancellationToken = artworkPreviewCancellation.Token;
            ArtworkPreviewImage.Source = null;
            ArtworkPreviewStatePanel.Visibility = Visibility.Visible;
            ArtworkPreviewProgress.Visibility = Visibility.Visible;
            ArtworkPreviewStateText.Text = $"正在读取{SongArtworkService.GetKindDisplayName(selectedArtworkKind)}…";
            ArtworkPreviewSourceText.Text = "—";

            try
            {
                var requestedKind = selectedArtworkKind;
                var read = artworkService.LoadPreviewAsync(row.Entry, requestedKind, cancellationToken);
                pendingArtworkReads.Add(read);
                SongArtworkPreview preview;
                try { preview = await read; }
                finally { pendingArtworkReads.Remove(read); }
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(SongGrid.SelectedItem, row) || requestedKind != selectedArtworkKind)
                    return;

                ArtworkPreviewProgress.Visibility = Visibility.Collapsed;
                ArtworkPreviewSourceText.Text = preview.Message;
                if (!preview.IsAvailable)
                {
                    ArtworkPreviewImage.Source = null;
                    ArtworkPreviewStatePanel.Visibility = Visibility.Visible;
                    ArtworkPreviewStateText.Text = preview.Message;
                    return;
                }

                var image = await Task.Run(() => CreateBitmapImage(preview), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(SongGrid.SelectedItem, row) || requestedKind != selectedArtworkKind)
                    return;
                ArtworkPreviewImage.Source = image;
                ArtworkPreviewStatePanel.Visibility = Visibility.Collapsed;
                ReplaceArtworkButton.IsEnabled = !isBusy && preview.CanReplace;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                ArtworkPreviewProgress.Visibility = Visibility.Collapsed;
                ArtworkPreviewStatePanel.Visibility = Visibility.Visible;
                ArtworkPreviewStateText.Text = "无法预览：" + UserErrorMessage.From(exception);
                ArtworkPreviewSourceText.Text = ArtworkPreviewStateText.Text;
            }
        }

        private void CancelArtworkPreview()
        {
            artworkPreviewCancellation?.Cancel();
            artworkPreviewCancellation?.Dispose();
            artworkPreviewCancellation = null;
        }

        private void ClearArtworkPreview(string message)
        {
            CancelArtworkPreview();
            ArtworkPreviewImage.Source = null;
            ArtworkPreviewProgress.Visibility = Visibility.Collapsed;
            ArtworkPreviewStatePanel.Visibility = Visibility.Visible;
            ArtworkPreviewStateText.Text = message;
            ArtworkPreviewSourceText.Text = "—";
            ReplaceArtworkButton.IsEnabled = false;
        }

        private static BitmapImage CreateBitmapImage(SongArtworkPreview preview)
        {
            using var stream = new MemoryStream(preview.PngBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // The details pane is at most 490 × 200 DIP. Bound only the
            // display bitmap, leaving the original pixels for editing.
            if (preview.Width > 1024 || preview.Height > 1024)
            {
                if (preview.Width >= preview.Height)
                    image.DecodePixelWidth = 1024;
                else
                    image.DecodePixelHeight = 1024;
            }
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }

        private async void DeleteSongButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            if (row == null)
                return;
            if (row.Entry.IsOrphanResourceEntry)
            {
                ManagerPrompt.Show(
                    this,
                    "废案资源不会随“删除歌曲”处理。请先使用文件按钮核对路径，再在模组目录中手动管理。",
                    "废案资源为只读",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
            if (row.Entry.IsSongPatch)
            {
                ManagerPrompt.Show(
                    this,
                    "歌曲补丁不能作为独立歌曲删除。请打开其模组目录管理补丁，以免破坏它与原曲的关系。",
                    "歌曲补丁受保护",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var firstConfirmation = ManagerPrompt.Show(
                this,
                $"确定要从模组“{row.ModName}”中删除歌曲“{row.SongName}”（PV {row.PvId}）吗？\n\n数据库条目和关联资源都会被移除，并在修改前创建备份。",
                "删除歌曲",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (firstConfirmation != MessageBoxResult.Yes)
                return;

            var finalConfirmation = ManagerPrompt.Show(
                this,
                $"最后确认：删除 PV {row.PvId}。此操作不能在管理器中直接撤销，只能从备份恢复。",
                "确认删除歌曲",
                MessageBoxButton.YesNo,
                MessageBoxImage.Error,
                MessageBoxResult.No);
            if (finalConfirmation != MessageBoxResult.Yes)
                return;

            await RunEditAsync(
                cancellationToken => DeleteSongAsync(row.Entry, cancellationToken),
                "正在删除歌曲并备份文件…",
                "歌曲已删除");
        }

        private async void ImportButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 MEGA39+ 歌曲包",
                Filter = "歌曲包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            SetBusyState(true);
            try
            {
                scanCancellation?.Cancel();
                scanCancellation?.Dispose();
                scanCancellation = new CancellationTokenSource();
                var token = scanCancellation.Token;
                CancelScanButton.Visibility = Visibility.Visible;
                StatusText.Text = "正在读取曲包，尚未安装…";
                await AudioBar.StopAsync();
                using var playlist = await Task.Run(() => PackPlaylist.Open(dialog.FileName, modsFolder, null, token), token);
                token.ThrowIfCancellationRequested();
                CancelScanButton.Visibility = Visibility.Collapsed;
                var window = new PackPlaylistWindow(this, playlist, "本地曲包  ·  " + Path.GetFileName(dialog.FileName), "安装此包");
                if (!await window.ShowPreviewAsync())
                {
                    StatusText.Text = "已退出试听，未安装曲包。";
                    return;
                }
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消读取。";
                return;
            }
            catch (Exception ex)
            {
                ManagerPrompt.Show(this, UserErrorMessage.From(ex), "无法读取曲包", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText.Text = "未安装曲包。";
                return;
            }
            finally
            {
                CancelScanButton.Visibility = Visibility.Collapsed;
                SetBusyState(false);
            }
            ResetFilter(null);
            await RunEditAsync(
                cancellationToken => ImportSongPackageAsync(dialog.FileName, cancellationToken),
                "正在验证并导入歌曲包…",
                "歌曲包已导入");
        }

        private async Task RunEditAsync(
            Func<CancellationToken, Task<SongEditResult>> operation,
            string progressMessage,
            string successMessage)
        {
            if (isBusy)
                return;

            operationCancellation?.Cancel();
            operationCancellation?.Dispose();
            operationCancellation = new CancellationTokenSource();
            var cancellationToken = operationCancellation.Token;
            string completedStatus = null;

            SetBusyState(true);
            SetOperationOverlay(true, progressMessage);

            try
            {
                SongEditResult result;
                writeOperationInProgress = true;
                try
                {
                    await AudioBar.StopAsync();
                    result = await operation(cancellationToken);
                }
                finally
                {
                    writeOperationInProgress = false;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (!result.Success)
                {
                    if (!closeRequested)
                    {
                        ManagerPrompt.Show(
                            this,
                            String.IsNullOrWhiteSpace(result.Message) ? "操作未完成。" : result.Message,
                            "歌曲管理",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    StatusText.Text = "操作未完成";
                    return;
                }

                var status = String.IsNullOrWhiteSpace(result.Message) ? successMessage : result.Message;
                if (!String.IsNullOrWhiteSpace(result.BackupPath))
                    status += $"；备份：{result.BackupPath}";
                StatusText.Text = status;
                completedStatus = status;

                if (!closeRequested)
                {
                    SetOperationOverlay(true, "正在刷新歌曲列表…");
                    if (await ReloadSongsAsync() && !String.IsNullOrWhiteSpace(completedStatus))
                        StatusText.Text = completedStatus;
                }
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "操作已取消";
                return;
            }
            catch (Exception exception)
            {
                if (!closeRequested)
                    ManagerPrompt.Show(this, UserErrorMessage.From(exception), "歌曲管理失败", MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = "操作失败";
                Global.logger?.WriteLine($"歌曲管理操作失败。{UserErrorMessage.From(exception)}", LoggerType.Error);
                return;
            }
            finally
            {
                writeOperationInProgress = false;
                SetOperationOverlay(false, String.Empty);
                SetBusyState(false);
                operationCancellation?.Dispose();
                operationCancellation = null;

                if (closeRequested)
                {
                    closeRequested = false;
                    _ = Dispatcher.BeginInvoke(new Action(Close));
                }
            }
        }

        private Task<SongEditResult> UpdateMetadataAsync(
            SongEntry song,
            SongMetadataUpdate update,
            CancellationToken cancellationToken)
        {
            return editService.UpdateMetadataAsync(song, update, cancellationToken);
        }

        private Task<SongEditResult> DeleteSongAsync(SongEntry song, CancellationToken cancellationToken)
        {
            return editService.DeleteSongAsync(song, cancellationToken);
        }

        private Task<SongEditResult> ImportSongPackageAsync(string sourcePath, CancellationToken cancellationToken)
        {
            return editService.ImportSongPackageAsync(sourcePath, modsFolder, cancellationToken);
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            if (row == null)
                return;

            var path = Directory.Exists(row.Entry.ContentRoot) ? row.Entry.ContentRoot : row.Entry.ModRoot;
            OpenPathInExplorer(path, "歌曲目录不存在，可能已被移动或删除。");
        }

        private void RelatedSourcePathButton_Click(object sender, RoutedEventArgs e)
        {
            var path = (sender as FrameworkElement)?.Tag as string;
            OpenPathInExplorer(path, "关联的模组路径不存在，可能已被移动或删除。");
        }

        private void OpenPathInExplorer(string path, string missingMessage)
        {
            try
            {
                var isFile = !String.IsNullOrWhiteSpace(path) && File.Exists(path);
                var isDirectory = !String.IsNullOrWhiteSpace(path) && Directory.Exists(path);
                if (!isFile && !isDirectory)
                {
                    var parent = String.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);
                    if (!String.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        path = parent;
                        isDirectory = true;
                    }
                }

                if (!isFile && !isDirectory)
                {
                    ManagerPrompt.Show(this, missingMessage, "打开路径", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = isFile ? $"/select,\"{path}\"" : $"\"{path}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                ManagerPrompt.Show(this, UserErrorMessage.From(exception), "无法打开路径", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SetListState(
            ListState state,
            string title,
            string message,
            bool showAction = false)
        {
            ListStatePanel.Visibility = state == ListState.Ready ? Visibility.Collapsed : Visibility.Visible;
            StateProgressBar.Visibility = state == ListState.Loading ? Visibility.Visible : Visibility.Collapsed;
            StateTitleText.Text = title;
            StateMessageText.Text = message;
            StateActionButton.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetBusyState(bool busy)
        {
            isBusy = busy;
            var enabled = !busy;

            RefreshButton.IsEnabled = enabled;
            ImportButton.IsEnabled = enabled;
            SearchBox.IsEnabled = enabled;
            DifficultyFilterBox.IsEnabled = enabled;
            LevelFilterBox.IsEnabled = enabled;
            RunStatusFilterBox.IsEnabled = enabled;
            SortBox.IsEnabled = enabled;
            ThumbnailArtworkButton.IsEnabled = enabled;
            JacketArtworkButton.IsEnabled = enabled;
            BackgroundArtworkButton.IsEnabled = enabled;
            ClearSearchButton.IsEnabled = enabled;
            PackSearch.IsEnabled = PackList.IsEnabled = ClearPackSearch.IsEnabled = enabled;
            AllPacksButton.IsEnabled = Concerns.IsEnabled = ClearFilters.IsEnabled = enabled;
            ReportButton.IsEnabled = enabled && library != null;
            RecoveryButton.IsEnabled = enabled;
            FeedButton.IsEnabled = enabled && Owner is MainWindow;
            VerifyButton.IsEnabled = enabled;
            DetailsPanel.IsEnabled = PackFolder.IsEnabled = enabled;
            SongGrid.IsEnabled = enabled;
            StateActionButton.IsEnabled = enabled;
            UpdateBatchControls();
            UpdateSelectionDetails(SongGrid.SelectedItem as SongRow);
        }

        private static string FormatRunStatus(SongRunStatus status)
        {
            return status switch
            {
                SongRunStatus.Broken => "无法运行",
                SongRunStatus.Warning => "勉强运行",
                _ => "可运行"
            };
        }

        private static string FormatDifficulties(IReadOnlyList<SongDifficulty> difficulties)
        {
            if (difficulties == null || difficulties.Count == 0)
                return "未识别到难度谱面";

            return String.Join(
                Environment.NewLine,
                difficulties.Select((difficulty, index) =>
                {
                    var source = difficulty.Source switch
                    {
                        SongDifficultySource.NewClassicsDatabase => "新经典谱面",
                        SongDifficultySource.LegacyDatabase => "传统谱面",
                        _ => "未注册"
                    };
                    var scriptStatus = difficulty.ScriptExists ? "谱面可用" : "谱面缺失";
                    return $"{index + 1}. {difficulty.DisplayName} · {source} · {scriptStatus}";
                }));
        }

        private void InitializeFilterOptions()
        {
            DifficultyFilterBox.ItemsSource = BuildDifficultyFilterOptions(Array.Empty<SongEntry>());
            DifficultyFilterBox.SelectedIndex = 0;

            var levelOptions = new List<LevelFilterOption>
            {
                LevelFilterOption.All
            };
            for (var level = 1m; level <= 10m; level += 0.5m)
                levelOptions.Add(LevelFilterOption.ForLevel(level));
            levelOptions.Add(LevelFilterOption.Unknown);
            LevelFilterBox.ItemsSource = levelOptions;
            LevelFilterBox.SelectedIndex = 0;

            RunStatusFilterBox.ItemsSource = RunStatusFilterOption.Options;
            RunStatusFilterBox.SelectedIndex = 0;
            ManualRunStatusBox.ItemsSource = ManualRunStatusOption.Options;
            ManualRunStatusBox.SelectedItem = ManualRunStatusOption.Automatic;
        }

        private void RefreshDifficultyFilterOptions(IEnumerable<SongEntry> entries)
        {
            var selectedName = (DifficultyFilterBox.SelectedItem as DifficultyFilterOption)?.NormalizedName;
            var options = BuildDifficultyFilterOptions(entries);
            DifficultyFilterBox.ItemsSource = options;
            DifficultyFilterBox.SelectedItem = options.FirstOrDefault(option =>
                String.Equals(option.NormalizedName, selectedName, StringComparison.OrdinalIgnoreCase)) ?? options[0];
        }

        private static IReadOnlyList<DifficultyFilterOption> BuildDifficultyFilterOptions(
            IEnumerable<SongEntry> entries)
        {
            var names = new HashSet<string>(SongDifficulty.KnownNames, StringComparer.OrdinalIgnoreCase);
            foreach (var name in entries
                .SelectMany(entry => entry.Difficulties)
                .Select(difficulty => difficulty.NormalizedName)
                .Where(name => !String.IsNullOrWhiteSpace(name)))
            {
                names.Add(name);
            }

            var options = new List<DifficultyFilterOption> { DifficultyFilterOption.All };
            options.AddRange(names
                .OrderBy(SongDifficulty.OrderOf)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(DifficultyFilterOption.ForDifficulty));
            return options;
        }

        internal static bool MatchesDifficultyFilters(
            SongEntry entry,
            string normalizedDifficulty,
            decimal? numericLevel,
            bool unknownLevel)
        {
            if (entry == null)
                return false;
            if (String.IsNullOrWhiteSpace(normalizedDifficulty) &&
                !numericLevel.HasValue &&
                !unknownLevel)
            {
                return true;
            }

            foreach (var difficulty in entry.Difficulties)
            {
                if ((String.IsNullOrWhiteSpace(normalizedDifficulty) ||
                    String.Equals(difficulty.NormalizedName, normalizedDifficulty, StringComparison.OrdinalIgnoreCase)) &&
                    (!numericLevel.HasValue || difficulty.NumericLevel == numericLevel) &&
                    (!unknownLevel || !difficulty.NumericLevel.HasValue))
                    return true;
            }
            return false;
        }

        private void SetOperationOverlay(bool visible, string message)
        {
            OperationText.Text = message;
            OperationOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RestoreSelection(SelectionKey key)
        {
            if (key != null)
            {
                var match = songs.FirstOrDefault(row =>
                    row.PvId == key.PvId &&
                    IdentityPathsEqual(row.Entry.ModRoot, key.ModRoot) &&
                    IdentityPathsEqual(row.Entry.ContentRoot, key.ContentRoot) &&
                    IdentityPathsEqual(row.Entry.DatabasePath, key.DatabasePath) &&
                    IdentityPathsEqual(row.Entry.NewClassicsDatabasePath, key.NewClassicsDatabasePath));
                if (match != null && songsView.Contains(match))
                {
                    SongGrid.SelectedItem = match;
                    SongGrid.ScrollIntoView(match);
                    return;
                }
            }

            SongGrid.SelectedIndex = songsView.IsEmpty ? -1 : 0;
        }

        private static SelectionKey GetSelectionKey(SongRow row)
        {
            return row == null
                ? null
                : new SelectionKey(
                    row.PvId,
                    row.Entry.ModRoot,
                    row.Entry.ContentRoot,
                    row.Entry.DatabasePath,
                    row.Entry.NewClassicsDatabasePath);
        }

        private void ValidateModsFolder()
        {
            if (String.IsNullOrWhiteSpace(modsFolder))
                throw new InvalidOperationException("尚未配置 MEGA39+ 模组目录。");
            if (!Directory.Exists(modsFolder))
                throw new DirectoryNotFoundException($"模组目录不存在：{modsFolder}");
        }

        private static string GetConfiguredModsFolder()
        {
            try
            {
                if (Global.config == null ||
                    Global.config.Configs == null ||
                    String.IsNullOrWhiteSpace(Global.config.CurrentGame) ||
                    !Global.config.Configs.ContainsKey(Global.config.CurrentGame))
                {
                    return String.Empty;
                }

                return Global.config.Configs[Global.config.CurrentGame].ModsFolder ?? String.Empty;
            }
            catch
            {
                return String.Empty;
            }
        }

        private static bool PathsEqual(string first, string second)
        {
            if (String.IsNullOrWhiteSpace(first) || String.IsNullOrWhiteSpace(second))
                return false;

            return String.Equals(NormalizePath(first), NormalizePath(second), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IdentityPathsEqual(string first, string second)
        {
            if (String.IsNullOrWhiteSpace(first) && String.IsNullOrWhiteSpace(second))
                return true;

            return PathsEqual(first, second);
        }

        private static string NormalizePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return String.Empty;

            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private enum ListState
        {
            Ready,
            Loading,
            Empty,
            Error
        }

        private sealed class SelectionKey
        {
            public SelectionKey(
                int pvId,
                string modRoot,
                string contentRoot,
                string databasePath,
                string newClassicsDatabasePath)
            {
                PvId = pvId;
                ModRoot = modRoot;
                ContentRoot = contentRoot;
                DatabasePath = databasePath;
                NewClassicsDatabasePath = newClassicsDatabasePath;
            }

            public int PvId { get; }
            public string ModRoot { get; }
            public string ContentRoot { get; }
            public string DatabasePath { get; }
            public string NewClassicsDatabasePath { get; }
        }

        private sealed partial class SongRow : INotifyPropertyChanged
        {
            public SongRow(LibrarySong track)
            {
                Track = track;
                Entry = track.Entry;
                SearchText = track.SearchText;
                MaxLevel = Entry.Difficulties.Max(d => d.NumericLevel);
                AudioFailure = track.AudioFailure;
                SelectionRisk = track.Has(SongConcern.Selection);
            }

            public SongEntry Entry { get; }
            public event PropertyChangedEventHandler PropertyChanged;
            public int PvId => Entry.PvId;
            public string PvIdDisplay => Entry.IsOrphanResourceEntry && String.IsNullOrWhiteSpace(Entry.RawPvId)
                ? "—"
                : Entry.PvId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            public bool IsOrphanResourceEntry => Entry.IsOrphanResourceEntry;
            public string SongName => String.IsNullOrWhiteSpace(Entry.SongName) ? "（未命名）" : Entry.SongName;
            public string ModName => String.IsNullOrWhiteSpace(Entry.ModName) ? "（未知模组）" : Entry.ModName;
            public string FormatDisplayName => Entry.FormatDisplayName;
            public string OrphanResourceCountDisplay => Entry.HasOrphanResources
                ? Entry.OrphanResources.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 个"
                : "—";
            public string DifficultiesDisplay => Entry.DifficultiesDisplay;
            public SongRunStatus RunStatus => Entry.RunStatus;
            public string RunStatusDisplay => Entry.IsOrphanResourceEntry
                ? Entry.RunStatus == SongRunStatus.Broken
                    ? "废案（会覆盖官曲）"
                    : "不参与判断"
                : FormatRunStatus(RunStatus) +
                    (Entry.HasManualRunStatusOverride ? "（人工）" : String.Empty);
            public string RunStatusTooltip
            {
                get
                {
                    var automaticDiagnosis = String.IsNullOrWhiteSpace(Entry.AutomaticRunStatusReasonsDisplay)
                        ? "未发现阻止运行的问题"
                        : Entry.AutomaticRunStatusReasonsDisplay;
                    if (Entry.IsOrphanResourceEntry)
                    {
                        return Entry.RunStatus == SongRunStatus.Broken
                            ? RunStatusDisplay + "：" + automaticDiagnosis
                            : "废案资源：未被歌曲数据库声明，不参与歌曲运行判断或删除歌曲。";
                    }
                    if (!Entry.HasManualRunStatusOverride)
                        return RunStatusDisplay + "：" + automaticDiagnosis;

                    return $"{RunStatusDisplay}；自动判断：{FormatRunStatus(Entry.AutomaticRunStatus)}；" +
                           "自动诊断：" + automaticDiagnosis;
                }
            }
            public bool UsesOriginalSongAssets => Entry.IsSongPatch || Entry.HasStockExtension;
            public string AudioStatus => Entry.IsOrphanResourceEntry
                ? Entry.OrphanResources.Any(resource => resource.Kind == SongResourceKind.Audio) ? "废案" : "—"
                : UsesOriginalSongAssets ? "沿用原曲" : Entry.AudioExists ? "可用" : "缺失";
            public string VideoStatus => UsesOriginalSongAssets
                ? "沿用原曲"
                : Entry.IsOrphanResourceEntry
                    ? Entry.OrphanResources.Any(resource => resource.Kind == SongResourceKind.Video) ? "废案" : "—"
                : Entry.Uses3dPv
                    ? "3D PV（无需视频）"
                    : Entry.VideoExists ? "可用" : "缺失";
            public string ArtworkStatus
            {
                get
                {
                    if (Entry.IsOrphanResourceEntry)
                    {
                        return Entry.OrphanResources.Any(resource => resource.Kind == SongResourceKind.Artwork)
                            ? "废案"
                            : "—";
                    }
                    if (UsesOriginalSongAssets)
                        return "沿用原曲";
                    if (Entry.ArtworkComplete)
                        return "可用";

                    var missing = new List<string>();
                    if (!Entry.ThumbnailExists)
                        missing.Add("小图标");
                    if (!Entry.JacketExists)
                        missing.Add("封面");
                    if (!Entry.BackgroundExists)
                        missing.Add("背景");
                    return "缺少" + String.Join("、", missing);
                }
            }
            public string AssetStatusDisplay => UsesOriginalSongAssets
                ? "音频、视频和图片均沿用原曲。"
                : Entry.IsOrphanResourceEntry || !Entry.Uses3dPv && !String.IsNullOrWhiteSpace(Entry.AssetStatus)
                    ? Entry.AssetStatus
                    : $"音频　{AudioStatus}\n视频　{VideoStatus}\n图片　{ArtworkStatus}";
            public string SearchText { get; }

            public void NotifyRunStatusChanged()
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunStatusDisplay)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunStatusTooltip)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Diagnosis)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowHint)));
            }
        }

        private sealed class RunStatusFilterOption
        {
            private RunStatusFilterOption(
                SongRunStatus? status,
                string displayName,
                bool hasOrphanResourcesOnly = false)
            {
                Status = status;
                DisplayName = displayName;
                HasOrphanResourcesOnly = hasOrphanResourcesOnly;
            }

            public static IReadOnlyList<RunStatusFilterOption> Options { get; } = new[]
            {
                new RunStatusFilterOption(null, "全部状态"),
                new RunStatusFilterOption(SongRunStatus.Ready, "可运行"),
                new RunStatusFilterOption(SongRunStatus.Warning, "勉强运行"),
                new RunStatusFilterOption(SongRunStatus.Broken, "无法运行"),
                new RunStatusFilterOption(null, "废案资源", true)
            };

            public SongRunStatus? Status { get; }
            public string DisplayName { get; }
            public bool HasOrphanResourcesOnly { get; }
        }

        private sealed class ManualRunStatusOption
        {
            private ManualRunStatusOption(SongRunStatus? status, string displayName)
            {
                Status = status;
                DisplayName = displayName;
            }

            public static ManualRunStatusOption Automatic { get; } =
                new ManualRunStatusOption(null, "自动判断（清除人工覆盖）");
            public static ManualRunStatusOption Ready { get; } =
                new ManualRunStatusOption(SongRunStatus.Ready, "可运行");
            public static ManualRunStatusOption Warning { get; } =
                new ManualRunStatusOption(SongRunStatus.Warning, "勉强运行");
            public static ManualRunStatusOption Broken { get; } =
                new ManualRunStatusOption(SongRunStatus.Broken, "无法运行");
            public static IReadOnlyList<ManualRunStatusOption> Options { get; } =
                new[] { Automatic, Ready, Warning, Broken };

            public SongRunStatus? Status { get; }
            public string DisplayName { get; }

            public static ManualRunStatusOption ForStatus(SongRunStatus? status)
            {
                if (!status.HasValue)
                    return Automatic;

                return Options.First(option => option.Status == status);
            }
        }

        private sealed class DifficultyFilterOption
        {
            private DifficultyFilterOption(string normalizedName, string displayName)
            {
                NormalizedName = normalizedName;
                DisplayName = displayName;
            }

            public static DifficultyFilterOption All { get; } = new DifficultyFilterOption(null, "全部难度");
            public string NormalizedName { get; }
            public string DisplayName { get; }
            public bool IsAll => String.IsNullOrWhiteSpace(NormalizedName);

            public static DifficultyFilterOption ForDifficulty(string normalizedName)
            {
                return new DifficultyFilterOption(normalizedName, SongDifficulty.NameForDisplay(normalizedName));
            }

            public override string ToString() => DisplayName;
        }

        private sealed class LevelFilterOption
        {
            private LevelFilterOption(decimal? numericLevel, string displayName, bool isUnknown = false)
            {
                NumericLevel = numericLevel;
                DisplayName = displayName;
                IsUnknown = isUnknown;
            }

            public static LevelFilterOption All { get; } = new LevelFilterOption(null, "全部星级");
            public static LevelFilterOption Unknown { get; } = new LevelFilterOption(null, "星级未知", true);
            public decimal? NumericLevel { get; }
            public string DisplayName { get; }
            public bool IsUnknown { get; }
            public bool IsAll => !NumericLevel.HasValue && !IsUnknown;

            public static LevelFilterOption ForLevel(decimal level)
            {
                return new LevelFilterOption(
                    level,
                    "★ " + level.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
            }

            public override string ToString() => DisplayName;
        }
    }
}
