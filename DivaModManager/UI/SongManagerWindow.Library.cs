using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DivaModManager.UI
{
    public partial class SongManagerWindow
    {
        private SongLibrary library;
        private SongConcern concern;
        private int? samePv;
        private bool updating;
        private LibraryPack SelectedPack => PackList.SelectedItem as LibraryPack;
        private readonly HashSet<int> repeatedPv = new();

        private void RefreshLibrarySummary()
        {
            // Counts and duplicate IDs are independent of both search boxes.
            repeatedPv.Clear();
            var ids = new HashSet<int>();
            var unique = new HashSet<int>();
            foreach (var row in songs)
            {
                if (!ids.Add(row.PvId))
                    repeatedPv.Add(row.PvId);
                if (!row.IsOrphanResourceEntry && !row.Entry.IsMetadataFragment)
                    unique.Add(row.PvId);
            }
            LibrarySummary.Text = $"{library.Packs.Count} 个曲包  ·  {library.Packs.Count(p => p.Active)} 个按配置启用  ·  {unique.Count} 个不同 PV";
            AllButton.Content = $"全部   {library.Songs.Count}";
            MissingButton.Content = $"缺图排查   {library.Problems(SongConcern.Artwork)}";
            HiddenButton.Content = $"未显示排查   {library.Problems(SongConcern.Visibility)}";
            RiskButton.Content = $"选歌风险   {library.Problems(SongConcern.Selection)}";
            ConflictButton.Content = $"覆盖冲突   {library.Problems(SongConcern.Conflict)}";
            DependencyButton.Content = $"依赖   {library.Problems(SongConcern.Dependency)}";
        }

        private void RefreshPacks()
        {
            var previous = updating;
            updating = true;
            try
            {
                var query = PackSearch.Text.Trim();
                var packs = library.Packs.Where(p => p.Has(concern) && p.Matches(query)).ToArray();
                var selected = packs.FirstOrDefault(p => PathsEqual(p.Root, selectedModRoot));
                selectedModRoot = selected?.Root;
                PackList.ItemsSource = packs;
                PackList.SelectedItem = selected;
                ReconcilePackChecks();
                if (selected != null)
                    PackList.ScrollIntoView(selected);
                AllPacksButton.Content = $"全部曲包   {packs.Length}";
                AllPacksButton.Foreground = selected == null ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");
            }
            finally { updating = previous; }
        }

        private void ShowDiagnostics(SongRow row)
        {
            RepairButton.IsEnabled = !isBusy && (row?.Track.Pack ?? SelectedPack) != null;
            SongDetails.Visibility = row != null ? Visibility.Visible : Visibility.Collapsed;
            PackInfo.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
            if (row == null)
            {
                PackInfoTitle.Text = SelectedPack?.Name ?? "曲包检查";
                PackInfoHint.Text = SelectedPack == null ? "选择曲包查看详情。没有读到歌曲的目录也会保留在左侧列表中。" : SelectedPack.Caption;
                PackInfoHint.ToolTip = SelectedPack?.Root;
                UnmountedPreview.Visibility = SelectedPack?.UnmountedRoots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                PackIssues.ItemsSource = SelectedPack?.Notices;
                return;
            }

            var track = row.Track;
            RiskHelp.Visibility = track.Has(SongConcern.Selection) || concern == SongConcern.Selection
                ? Visibility.Visible : Visibility.Collapsed;
            LoadDetail.Text = track.LoadDetail;
            SamePvButton.Visibility = repeatedPv.Contains(row.PvId)
                ? Visibility.Visible : Visibility.Collapsed;
            AudioSource.Text = track.AudioSource;
            AudioSource.Visibility = track.AudioSource.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            LocateAudio.Tag = track.Audio.FirstOrDefault()?.Path;
            LocateAudio.Visibility = track.Audio.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Findings.ItemsSource = track.Findings.OrderByDescending(f => concern != SongConcern.None && (f.Kind & concern) != 0)
                .ThenByDescending(f => f.AudioFailure).ThenByDescending(f => f.Kind.HasFlag(SongConcern.Selection))
                .ThenBy(f => f.Informational).ToArray();
            NoIssues.Visibility = track.Findings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            NoIssues.Text = row.Entry.IsOrphanResourceEntry ? "未登记的文件不计入曲目，请在「资源」中查看路径。" :
                row.Entry.AutomaticRunStatus == SongRunStatus.Broken ? "资源检查发现阻断项，请在「编辑」中查看完整判断。" : "本次检查没有发现明显异常。";
            var path = String.IsNullOrEmpty(row.Entry.DatabasePath) ? row.Entry.NewClassicsDatabasePath : row.Entry.DatabasePath;
            DatabaseButton.Tag = DatabaseButton.ToolTip = path;
            DatabaseButton.Visibility = String.IsNullOrWhiteSpace(path) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ApplyPackFilter()
        {
            if (!initialized || updating || library == null)
                return;
            samePv = null;
            RefreshPacks();
            RefreshFilteredView();
        }

        private void ApplySort()
        {
            // Comparing typed scan results avoids WPF property path lookups
            // and boxing every PV, priority and level on every search.
            var mode = (SortBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var culture = songsView.Culture;
            Comparison<SongRow> compare = mode switch
            {
                "Title" => (a, b) => String.Compare(a.SongName, b.SongName, false, culture),
                "Order" => (a, b) => a.LoadPriority.CompareTo(b.LoadPriority),
                "High" => (a, b) => Nullable.Compare(b.MaxLevel, a.MaxLevel),
                "Low" => (a, b) => (a.UnknownLevel, a.MaxLevel).CompareTo((b.UnknownLevel, b.MaxLevel)),
                "Risk" => (a, b) => (b.AudioFailure, b.SelectionRisk).CompareTo((a.AudioFailure, a.SelectionRisk)),
                _ => null
            };
            if (compare == null)
            {
                // The source already uses PV and loading order.
                if (songsView.CustomSort != null)
                    songsView.CustomSort = null;
                return;
            }
            songsView.CustomSort = Comparer<SongRow>.Create((a, b) =>
            {
                var primary = compare(a, b);
                return primary != 0 ? primary : (a.PvId, a.LoadPriority).CompareTo((b.PvId, b.LoadPriority));
            });
        }

        private void Sort_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!initialized || updating || library == null)
                return;
            ApplySort();
            // Scroll by offset. Bringing the first row into view would force
            // WPF to realize its full template synchronously after each sort.
            if (SongGrid.Template?.FindName("PART_ScrollViewer", SongGrid) is ScrollViewer viewer)
                viewer.ScrollToTop();
            else if (SongGrid.Items.Count > 0)
                SongGrid.ScrollIntoView(SongGrid.Items[0]);
        }

        private void Concern_Checked(object sender, RoutedEventArgs e)
        {
            if (!initialized || updating || sender is not RadioButton { Tag: string tag })
                return;
            concern = Enum.Parse<SongConcern>(tag);
            if (concern == SongConcern.Selection && SortBox.SelectedIndex == 0)
                SortBox.SelectedItem = SortBox.Items.OfType<ComboBoxItem>().First(item => item.Tag as string == "Risk");
            ChecksTab.IsChecked = true;
            ApplyPackFilter();
            UpdateSelectionDetails(SongGrid.SelectedItem as SongRow);
        }

        private void PackList_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (updating || !initialized)
                return;
            selectedModRoot = SelectedPack?.Root;
            samePv = null;
            UpdateBatchControls();
            AllPacksButton.Foreground = (Brush)FindResource(SelectedPack == null ? "Accent" : "Muted");
            RefreshFilteredView();
        }

        private void PackSearch_Changed(object sender, TextChangedEventArgs e)
        {
            if (!initialized)
                return;
            var empty = String.IsNullOrWhiteSpace(PackSearch.Text);
            ClearPackSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            PackPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ApplyPackFilter();
        }

        private void ClearPack_Click(object sender, RoutedEventArgs e) => PackSearch.Clear();

        private void AllPacks_Click(object sender, RoutedEventArgs e)
        {
            selectedModRoot = null;
            ApplyPackFilter();
        }

        private void Reset_Click(object sender, RoutedEventArgs e) => ResetFilter(null);

        private void SamePv_Click(object sender, RoutedEventArgs e)
        {
            if (SongGrid.SelectedItem is SongRow row)
                ResetFilter(row.PvId);
        }

        private void ResetFilter(int? pv, string packRoot = null)
        {
            updating = true;
            try
            {
                samePv = pv;
                concern = SongConcern.None;
                AllButton.IsChecked = ChecksTab.IsChecked = true;
                selectedModRoot = packRoot;
                SearchBox.Clear();
                PackSearch.Clear();
                DifficultyFilterBox.SelectedIndex = LevelFilterBox.SelectedIndex = RunStatusFilterBox.SelectedIndex = 0;
                if (library != null)
                    RefreshPacks();
            }
            finally { updating = false; }
            RefreshFilteredView();
        }

        private void LocateIssue_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: string path } || !Path.IsPathFullyQualified(path))
                return;
            while (!File.Exists(path) && !Directory.Exists(path) && Path.GetDirectoryName(path) is string parent)
                path = parent;
            OpenPathInExplorer(path, "没有找到对应文件或目录。");
        }

        private void PackFolder_Click(object sender, RoutedEventArgs e) =>
            OpenPathInExplorer(SelectedPack?.Root ?? modsFolder, "该曲包目录已移动。");

        private async void Verify_Click(object sender, RoutedEventArgs e) => await RefreshSongsAsync(true);

        private async void Recovery_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy || interrupted.Count == 0)
                return;
            var choices = interrupted.SelectMany(item => new[]
            {
                new PackOption(item.Label, item.DirectoryPath, item, "检查并恢复…"),
                new PackOption("查看备份  ·  " + item.Record.Folder, item.DirectoryPath, item.DirectoryPath, "打开目录")
            }).ToArray();
            var dialog = new SongPackDialog(this, "中断恢复",
                "上次操作没有完成。可先检查备份，再恢复到操作前。恢复会核对文件，如果有其他改动将停止。",
                "选择记录", options: choices, requireSelection: true);
            if (dialog.ShowDialog() != true)
                return;
            if (dialog.Selected is string folder)
            {
                OpenPathInExplorer(folder, "备份目录已移动。");
                return;
            }
            if (dialog.Selected is not InterruptedRepair repair)
                return;
            var confirm = new SongPackDialog(this, "恢复中断前的曲包", repair.Label + "\n" + repair.DirectoryPath +
                "\n\n恢复本次操作前的文件，替换下来的内容会留在备份目录。请先退出游戏。", "确认恢复");
            confirm.Accept.IsDefault = false;
            if (confirm.ShowDialog() != true)
                return;
            var watch = (Owner as MainWindow)?.RepairWatcher();
            await RunEditAsync(async token =>
            {
                try
                {
                    watch?.Invoke(true);
                    return await editService.RecoverRepairAsync(repair, token);
                }
                finally { watch?.Invoke(false); }
            }, "正在核对备份并恢复中断前的文件…", "已恢复曲包。");
        }

        private async void Repair_Click(object sender, RoutedEventArgs e)
        {
            var row = SongGrid.SelectedItem as SongRow;
            var pack = row?.Track.Pack ?? SelectedPack;
            if (pack == null || isBusy)
                return;
            SetBusyState(true);
            try
            {
                await AudioBar.StopAsync();
                CancelArtworkPreview();
                if (!IsLoaded)
                    return;
                var main = Owner as MainWindow;
                var session = main?.GetRepairSession(modsFolder) ??
                    new SongPackSession(modsFolder, new SongPackStore(modsFolder));
                var window = new PackRepairWindow(this, library, pack, row?.PvId, session);
                if (main != null)
                    main.ShowRepair(window);
                else
                    window.ShowDialog();
                await window.Cleanup;
                if (window.Result?.Success != true || !IsLoaded)
                    return;

                // A repaired song may leave the current issue filter. Keep its
                // pack selected and check the affected voices, not the whole disk.
                ResetFilter(null, pack.Root);
                var done = await ReloadSongsAsync(verifiedPack: pack.Root);
                var updated = done ? library.Packs.FirstOrDefault(p => PathsEqual(p.Root, pack.Root)) : null;
                StatusText.Text = window.Result.Message + (updated != null
                    ? (library.VerifiedPack != null ? "  静音复查  ·  " : "  常规复查  ·  ") + PackRepairWindow.Describe(updated)
                    : done ? "  复查未读到此曲包，请检查目录。" : "  复查未完成。" + StatusText.Text);
                if (!String.IsNullOrWhiteSpace(window.TrackingWarning))
                    ManagerPrompt.Show(this, window.TrackingWarning, "曲包版本记录", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) { StatusText.Text = UserErrorMessage.From(ex); }
            finally { if (IsLoaded) SetBusyState(false); }
        }

        private async void UnmountedPreview_Click(object sender, RoutedEventArgs e)
        {
            var pack = SelectedPack;
            if (isBusy || pack == null || pack.UnmountedRoots.Count == 0)
                return;
            scanCancellation?.Dispose();
            scanCancellation = new CancellationTokenSource();
            var token = scanCancellation.Token;
            SetBusyState(true);
            StatusText.Text = "正在读取未加载的数据库…";
            try
            {
                await AudioBar.StopAsync();
                using var playlist = await Task.Run(() => PackPlaylist.OpenUnmounted(pack, token), token);
                if (!IsLoaded || token.IsCancellationRequested)
                    return;
                await new PackPlaylistWindow(this, playlist, "未加载的子目录  ·  只读试听，不会修改挂载列表或启用曲包").ShowPreviewAsync();
                StatusText.Text = "试听已结束，加载配置保持不变。";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (IsLoaded)
                    StatusText.Text = UserErrorMessage.From(ex);
            }
            finally { if (IsLoaded) SetBusyState(false); }
        }
        private void CancelScan_Click(object sender, RoutedEventArgs e) => scanCancellation?.Cancel();

        private void Report_Click(object sender, RoutedEventArgs e)
        {
            if (library == null || isBusy)
                return;
            var dialog = new SaveFileDialog
            {
                Title = SelectedPack == null ? "导出全部曲包检查报告（包含本地文件路径）" : "导出选中曲包检查报告（包含本地文件路径）",
                FileName = $"MEGA39-曲包检查-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                Filter = "文本文件|*.txt"
            };
            if (dialog.ShowDialog(this) != true)
                return;
            try
            {
                File.WriteAllText(dialog.FileName, library.Report(SelectedPack), new UTF8Encoding(true));
                StatusText.Text = "检查报告已保存到 " + dialog.FileName;
            }
            catch (Exception ex)
            {
                ManagerPrompt.Show(this, UserErrorMessage.From(ex), "无法保存检查报告", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void Feed_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy || Owner is not MainWindow main)
                return;
            await AudioBar.StopAsync();
            if (!IsLoaded)
                return;
            var root = SelectedPack?.Root;
            var folder = root == null || !PathsEqual(Path.GetDirectoryName(root), modsFolder) ? null : Path.GetFileName(root);
            if (main.ShowSongPacks(folder: folder, parent: this))
                await RefreshSongsAsync();
        }

        private async void RowPlay_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: SongRow row } || !row.Playable || isBusy)
                return;
            SongGrid.SelectedItem = row;
            await AudioBar.ToggleAsync();
        }

        private async void JumpToGame_Click(object sender, RoutedEventArgs e)
        {
            if (SongGrid.SelectedItem is SongRow row)
                await JumpToGameAsync(row);
        }

        private async Task JumpToGameAsync(SongRow row)
        {
            if (row == null || row.IsOrphanResourceEntry || row.PvId <= 0 || isBusy || jumpInProgress)
                return;

            jumpInProgress = true;
            JumpToGameButton.IsEnabled = false;
            var previous = StatusText.Text;
            StatusText.Text = $"正在跳转到 PV {row.PvId}…";
            try
            {
                await AudioBar.StopAsync();
                var result = await quickSongJumpService.JumpAsync(row.PvId);
                if (result.Success)
                {
                    StatusText.Text = $"已跳转到《{row.SongName}》  ·  PV {row.PvId}";
                    Global.logger?.WriteLine(StatusText.Text, LoggerType.Info);
                }
                else
                {
                    var message = result.ToString();
                    StatusText.Text = message;
                    ManagerPrompt.Show(this, message, "快速跳转歌曲", MessageBoxButton.OK,
                        result.Status == QuickSongJumpStatus.GameNotRunning
                            ? MessageBoxImage.Information
                            : MessageBoxImage.Warning);
                }
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消歌曲跳转。";
            }
            catch (Exception exception)
            {
                StatusText.Text = UserErrorMessage.From(exception);
                ManagerPrompt.Show(this, StatusText.Text, "快速跳转歌曲", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                jumpInProgress = false;
                if (IsLoaded)
                {
                    UpdateSelectionDetails(SongGrid.SelectedItem as SongRow);
                    if (String.IsNullOrWhiteSpace(StatusText.Text))
                        StatusText.Text = previous;
                }
            }
        }

        private async void SongGrid_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control &&
                !isBusy && Keyboard.FocusedElement is not Button && SongGrid.SelectedItem is SongRow jumpRow)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                    await JumpToGameAsync(jumpRow);
                return;
            }
            if (e.Key is not (Key.Space or Key.Enter) || Keyboard.Modifiers != ModifierKeys.None ||
                isBusy || Keyboard.FocusedElement is Button || SongGrid.SelectedItem is not SongRow { Playable: true })
                return;
            e.Handled = true;
            if (!e.IsRepeat)
                await AudioBar.ToggleAsync();
        }

        private async void StepTrack(int delta)
        {
            var count = SongGrid.Items.Count;
            var selected = SongGrid.SelectedIndex;
            if (count < 2 || selected < 0 || isBusy)
                return;
            for (var offset = 1; offset < count; offset++)
            {
                var index = (selected + delta * offset + count) % count;
                if (SongGrid.Items[index] is not SongRow { Playable: true } next)
                    continue;
                var playing = AudioBar.Playing;
                SongGrid.SelectedIndex = index;
                SongGrid.ScrollIntoView(next);
                if (playing)
                    await AudioBar.ToggleAsync();
                return;
            }
        }

        private async void ArtTab_Checked(object sender, RoutedEventArgs e)
        {
            if (initialized && !isBusy)
                await LoadArtworkPreviewAsync(SongGrid.SelectedItem as SongRow);
        }

        private void ArtTab_Unchecked(object sender, RoutedEventArgs e)
        {
            if (initialized)
                ClearArtworkPreview("请选择歌曲");
        }

        private sealed partial class SongRow
        {
            internal LibrarySong Track { get; }
            public bool Playable => Track.Audio.Count > 0;
            public bool AudioFailure { get; }
            public bool SelectionRisk { get; }
            public int LoadPriority => Track.Pack.Active ? Track.Pack.Priority : Int32.MaxValue;
            public decimal? MaxLevel { get; }
            public bool UnknownLevel => !MaxLevel.HasValue;
            public string Secondary => $"PV {PvIdDisplay}  ·  {ModName}" +
                (String.IsNullOrWhiteSpace(Entry.AuthorSummary) ? "" : "  ·  " + Entry.AuthorSummary);
            public string LevelSummary => MaxLevel is decimal level
                ? $"★ {level:0.#}" : Entry.Difficulties.Count > 0 ? $"{Entry.Difficulties.Count} 张谱面" : FormatDisplayName;
            public string Diagnosis => !Track.Pack.Active ? "未加载" : AudioFailure ? "解码失败" : Track.Shadowed ? "可能被覆盖" :
                SelectionRisk ? "选歌风险" : Track.Has(SongConcern.Conflict) ? "覆盖冲突" :
                Track.Has(SongConcern.Visibility) ? "检查显示" : Track.Has(SongConcern.Dependency) ? "核对依赖" :
                Track.Has(SongConcern.Artwork) ? ArtIssue : Entry.IsOrphanResourceEntry ? "未登记" :
                Entry.HasManualRunStatusOverride ? RunStatusDisplay : Entry.AutomaticRunStatus == SongRunStatus.Ready ? "未见异常" : "需复核";
            private string ArtIssue => (Entry.ThumbnailExists, Entry.JacketExists, Entry.BackgroundExists) switch
            {
                (true, true, true) => "图片登记",
                (true, true, false) => "缺背景",
                (true, false, true) => "缺封面",
                (false, true, true) => "缺图标",
                (true, false, false) => "缺封面和背景",
                (false, true, false) => "缺图标和背景",
                (false, false, true) => "缺图标和封面",
                _ => "缺图"
            };
            public string DiagnosisColor => !Track.Pack.Active ? "#A4B6CA" : SelectionRisk ? "#FF9D93" :
                Track.Has(SongConcern.Conflict) || Track.Has(SongConcern.Visibility) ? "#EEC284" :
                Track.Has(SongConcern.Artwork) || Track.Has(SongConcern.Dependency) ? "#B9B2FF" : "#63E4D0";
            public string RowHint => $"{Entry.SongName}\n{Secondary}\n{Track.Badges}\n{Entry.DifficultiesDisplay}\n{RunStatusTooltip}";
        }
    }
}
