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
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using FontAwesome5;

namespace DivaModManager.UI
{
    internal partial class BatchWindow : Window
    {
        private sealed record Preview(string Detail, string Label = "待处理", bool Update = false, bool Review = false);

        private sealed class Row(string folder, Preview preview, Action selectionChanged) : INotifyPropertyChanged
        {
            public string Folder { get; } = folder;
            public int Number { get; internal set; }
            private bool marked = true;
            public bool Marked
            {
                get => marked;
                set
                {
                    if (!Editable || marked == value)
                        return;
                    Mark(value);
                    selectionChanged();
                }
            }
            public BatchResult Result { get; private set; } = new(BatchState.Ready, preview.Detail);
            public BatchState State => Result.State;
            public bool NewRelease => Editable && preview.Update;
            public bool CheckVersion => Editable && preview.Review;
            public string Caption => Result.Message.ReplaceLineEndings("  ·  ");
            public string Tooltip => $"{Folder}\n{Result.Message}" + (Result.Backup == null ? "" : "\n" + Result.Backup);
            public Visibility CheckVisible => Show(Editable);
            public Visibility NumberVisible => Show(!Editable);
            public Visibility BackupVisible => Show(!String.IsNullOrEmpty(Result.Backup));
            internal bool Editable { get; private set; } = true;
            internal bool Retry => !Result.Changed && Result.State is BatchState.Failed or BatchState.Cancelled;
            public string Label => State switch
            {
                BatchState.Running => "处理中",
                BatchState.Succeeded => "已完成",
                BatchState.NeedsReview => "待核对",
                BatchState.Failed => "失败",
                BatchState.Skipped => "已跳过",
                BatchState.Cancelled => "已取消",
                BatchState.Reverted => "已撤销",
                BatchState.Linked => "已关联",
                _ => Editable ? preview.Label : "排队中"
            };

            public event PropertyChangedEventHandler PropertyChanged;
            internal void Mark(bool value)
            {
                if (marked == value)
                    return;
                marked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Marked)));
            }

            internal void Set(BatchResult value)
            {
                Result = value;
                Editable = false;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            }

            internal void Report(string message)
            {
                if (Result.State != BatchState.Running)
                    return;
                Result = Result with { Message = message };
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Caption)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tooltip)));
            }
        }

        private readonly SongPackSession session;
        private readonly BatchService service;
        private readonly bool repair;
        private readonly bool runImmediately;
        private readonly Dictionary<string, Row> table;
        private Row[] rows;
        private CancellationTokenSource operation;
        private TaskCompletionSource<bool> driveChoice;
        private bool? useDriveDecision;
        private bool loaded, started, syncingHeader;
        private string Verb => repair ? "修复" : "更新";
        private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        private Row[] VisibleRows => Queue.ItemsSource as Row[] ?? Array.Empty<Row>();
        internal bool ModsChanged { get; private set; }
        internal event Action<bool> ImportingChanged;

        internal BatchWindow(Window owner, SongPackSession session, IEnumerable<string> folders, bool repair,
            bool runImmediately, bool packsOnly, Func<PackDownloadClient> clients = null, ModTransferCatalog modCatalog = null)
        {
            InitializeComponent();
            Owner = owner;
            this.session = session;
            this.repair = repair;
            this.runImmediately = runImmediately;
            service = new BatchService(session, packsOnly, clients, ConfirmDriveAsync, modCatalog);
            var previews = PreviewItems(owner, session);
            var fallback = new Preview(repair ? "检查曲库、选歌音频和可用备份" : "核对本地版本与发布页");
            rows = BatchQueue.Snapshot(folders)
                .Select(f => new Row(f, previews.GetValueOrDefault(f, fallback), UpdateSummary)).ToArray();
            table = rows.ToDictionary(r => r.Folder, StringComparer.OrdinalIgnoreCase);
            Title = Heading.Text = "一键" + Verb;
            if (repair)
            {
                Glyph.Icon = EFontAwesomeIcon.Solid_Wrench;
                Glyph.Foreground = Progress.Foreground = (Brush)FindResource("RepairInk");
                GlyphTile.Background = (Brush)FindResource("RepairFill");
                Execute.Background = Execute.BorderBrush = Glyph.Foreground;
                Execute.Foreground = GlyphTile.Background;
            }
            NameHeader.Text = packsOnly ? "曲包目录" : "模组目录";
            Subtitle.Text = repair
                ? "优先使用本地备份，必要时下载同版曲包。不会自动整包重装。"
                : "核对两个站点的发布记录，备份原目录后更新。保留启用状态与顺序。";
            Width = Math.Min(Width, Math.Max(MinWidth, owner.ActualWidth - 44));
            Height = Math.Min(Height, Math.Max(MinHeight, owner.ActualHeight - 44));
        }

        // Only describe the visible view and its cached releases. The worker
        // re-reads the directory and the exact publication before applying it.
        private Dictionary<string, Preview> PreviewItems(Window owner, SongPackSession current)
        {
            var previews = new Dictionary<string, Preview>(StringComparer.OrdinalIgnoreCase);
            if (owner is MainWindow main)
                foreach (var mod in main.ModGrid.Items.OfType<Mod>())
                    previews[mod.name] = new Preview((String.IsNullOrWhiteSpace(mod.Version) ? "未填版本" : $"本地 {mod.Version}") +
                        (repair ? "  ·  检查文件和备份" : "  ·  待核对发布页"));
            if (owner is SongManagerWindow manager)
                foreach (var pack in manager.PackList.Items.OfType<LibraryPack>())
                    previews[pack.Folder] = new Preview($"{pack.CountText}  ·  {pack.Caption}");
            foreach (var row in current.Rows.Where(r => r.Installed))
            {
                foreach (var local in row.Locals)
                {
                    if (repair && previews.ContainsKey(local.Folder) && !row.Preference.Ignored)
                        continue;
                    var localVersion = row.Local == null ? local.Version ?? "未填版本" : row.VersionText;
                    var remote = !repair && row.Release != null ? $"  ·  上次查到 {row.RemoteText}" : "";
                    var source = row.Id == 0 ? "" : row.Id < 0 ? "  ·  Diva 云盘" : "  ·  GameBanana";
                    var check = !repair && !row.Preference.Ignored && !row.Skipped;
                    previews[local.Folder] = new Preview($"本地 {localVersion}" + remote + source,
                        repair && !row.Preference.Ignored ? "待检查" : row.Status, check && row.NewerVersion,
                        check && !row.NewerVersion && (row.NeedsReview || row.UpdateAvailable || row.Unavailable));
                }
            }
            return previews;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (loaded)
                return;
            loaded = true;
            Render();
            if (runImmediately && rows.Length > 0)
                await StartAsync();
        }

        private void Search_Changed(object sender, TextChangedEventArgs e) => Render();
        private void ResetSearch_Click(object sender, RoutedEventArgs e) => Search.Clear();
        private void Filter_Changed(object sender, SelectionChangedEventArgs e) => Render();
        private void Queue_Changed(object sender, SelectionChangedEventArgs e) => UpdateDetails();

        private void Render()
        {
            if (!loaded)
                return;
            var query = Search.Text.Trim();
            var filter = ResultFilter.SelectedIndex switch
            {
                1 => BatchState.NeedsReview,
                2 => BatchState.Failed,
                3 => BatchState.Cancelled,
                4 => BatchState.Succeeded,
                5 => BatchState.Skipped,
                6 => BatchState.Reverted,
                7 => BatchState.Linked,
                _ => (BatchState?)null
            };
            var visible = rows.Where(r => (!filter.HasValue || filter == r.Result.State) &&
                (query.Length == 0 || r.Folder.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    r.Caption.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    r.Label.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (!started && visible.Length < rows.Length)
                foreach (var hidden in rows.Except(visible))
                    hidden.Mark(false);
            var selected = Queue.SelectedItem as Row;
            Queue.ItemsSource = visible;
            if (selected != null && visible.Contains(selected))
                Queue.SelectedItem = selected;
            Empty.Visibility = Show(visible.Length == 0);
            SearchHint.Visibility = Show(Search.Text.Length == 0);
            ResetSearch.Visibility = Show(Search.Text.Length > 0);
            UpdateSummary();
            UpdateDetails();
        }

        private void UpdateDetails()
        {
            if (!loaded)
                return;
            var selected = Queue.SelectedItem as Row;
            UndoButton.Visibility = Show(repair && operation == null &&
                selected?.Result is { Changed: true, Backup: not null });
            UndoButton.Content = selected?.Result.PriorBackup == null ? "撤销本次修复" : "撤销最近一步";
            Details.Text = selected != null && started ? selected.Folder + "  ·  " + selected.Result.Message :
                started ? "选择一行查看处理详情。已改动的项目可从右侧文件夹图标打开备份。" :
                repair ? "可修复选歌片段、明确漏挂的基础曲库和有可靠来源的损坏资源。冲突或可选内容将留待核对。" :
                "只自动应用能确认来源和版本的完整包。含插件、脚本、移除曲目或来源不明的项目将留待核对。";
        }

        private void CheckAll_Click(object sender, RoutedEventArgs e)
        {
            if (!loaded || started || syncingHeader)
                return;
            var mark = VisibleRows.Any(r => !r.Marked);
            foreach (var row in VisibleRows)
                row.Mark(mark);
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            var visible = VisibleRows;
            var count = visible.Count(r => r.Marked);
            var running = operation != null;
            Dismiss.Visibility = Show(!running);
            Stop.Visibility = Show(running);
            ResultFilter.Visibility = Show(started && !running);
            CheckAll.Visibility = Show(!started);
            if (!started)
            {
                Fraction.Text = $"{count} / {visible.Length}";
                CountLabel.Text = "已选 / 当前列表";
                Statistics.Text = $"共 {rows.Length} 项    ·    已选 {count} 项";
                Status.Text = "筛选会取消隐藏项的勾选。开始前请退出游戏。";
                Execute.Content = $"一键{Verb}  {count} 项";
                Execute.IsEnabled = count > 0;
                CheckAll.IsEnabled = visible.Length != 0;
                syncingHeader = true;
                try { CheckAll.IsChecked = count == 0 ? false : count == visible.Length ? true : null; }
                finally { syncingHeader = false; }
                return;
            }
            int Count(BatchState state) => rows.Count(r => r.Result.State == state);
            int done = rows.Length - Count(BatchState.Ready) - Count(BatchState.Running);
            Fraction.Text = $"{done} / {rows.Length}";
            CountLabel.Text = "已处理 / 本批任务";
            Progress.Value = done;
            var reverted = Count(BatchState.Reverted);
            RevertedFilter.Visibility = Show(reverted > 0);
            var linked = Count(BatchState.Linked);
            LinkedFilter.Visibility = Show(linked > 0);
            var unlinked = visible.Count(r => r.Result.CanLink);
            BatchLinks.Visibility = Show(!repair && !running && unlinked > 0);
            BatchLinks.Content = $"批量关联  {unlinked} 项";
            var recheck = visible.Count(r => r.State == BatchState.Linked);
            UpdateLinked.Visibility = Show(!repair && !running && recheck > 0);
            UpdateLinked.Content = $"更新已关联  {recheck} 项";
            Statistics.Text = $"完成 {Count(BatchState.Succeeded)}    待核对 {Count(BatchState.NeedsReview)}    " +
                $"失败 {Count(BatchState.Failed)}    跳过 {Count(BatchState.Skipped)}    取消 {Count(BatchState.Cancelled)}" +
                (reverted == 0 ? "" : $"    撤销 {reverted}") + (linked == 0 ? "" : $"    已关联 {linked}");
            var retries = visible.Count(r => r.Retry);
            Execute.Visibility = Show(!running && retries > 0);
            Execute.Content = $"重试未完成  {retries} 项";
        }

        private async void Execute_Click(object sender, RoutedEventArgs e) => await StartAsync();
        private async void UpdateLinked_Click(object sender, RoutedEventArgs e) => await StartAsync(linkedOnly: true);

        private async Task StartAsync(bool linkedOnly = false)
        {
            if (operation != null)
                return;
            var chosen = VisibleRows.Where(r => linkedOnly ? r.State == BatchState.Linked : started ? r.Retry : r.Marked).ToArray();
            if (chosen.Length == 0)
                return;
            if (!started)
            {
                rows = chosen;
                for (int i = 0; i < rows.Length; i++)
                    rows[i].Number = i + 1;
                started = true;
            }
            using var current = new CancellationTokenSource();
            operation = current;
            useDriveDecision = null;
            foreach (var row in chosen)
                row.Set(new BatchResult(BatchState.Ready, "等待处理"));
            ResultFilter.SelectedIndex = 0;
            Search.Clear();
            Search.IsEnabled = false;
            Stop.IsEnabled = true;
            Stop.Content = "取消剩余任务";
            Status.Text = "正在准备…";
            Progress.Visibility = Visibility.Visible;
            Progress.Maximum = rows.Length;
            Progress.IsIndeterminate = true;
            Render();

            string problem = null;
            Row active = null;
            var progress = new InlineProgress<string>(text =>
            {
                var reporting = active;
                Dispatcher.InvokeAsync(() =>
                {
                    if (operation != current || current.IsCancellationRequested || driveChoice != null || reporting != active)
                        return;
                    Status.Text = reporting == null ? text : $"{reporting.Folder}  ·  {text}";
                    reporting?.Report(text);
                    UpdateDetails();
                });
            });
            void Report(string folder, BatchResult result)
            {
                var row = table[folder];
                active = result.State == BatchState.Running ? row : null;
                row.Set(result);
                ModsChanged |= result.Changed;
                Progress.IsIndeterminate = false;
                if (result.State == BatchState.Running)
                {
                    Status.Text = folder + "   ·   " + result.Message;
                    Queue.SelectedItem = row;
                    Queue.ScrollIntoView(row);
                }
                UpdateSummary();
                UpdateDetails();
            }

            try
            {
                ImportingChanged?.Invoke(true);
                await service.ExecuteAsync(chosen.Select(r => r.Folder), repair, progress, Report, current.Token);
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (Exception error)
            {
                problem = UserErrorMessage.From(error);
            }
            finally
            {
                foreach (var row in chosen.Where(r => r.Result.State is BatchState.Ready or BatchState.Running))
                    row.Set(problem == null ? new BatchResult(BatchState.Cancelled, "已取消，未继续处理。") : BatchResult.Fail(problem));
                operation = null;
                useDriveDecision = null;
                Answer(false);
                Progress.IsIndeterminate = false;
                Search.IsEnabled = true;
                ImportingChanged?.Invoke(false);
                Render();
                var changed = rows.Count(r => r.Result.Changed);
                var title = current.IsCancellationRequested ? "已取消剩余任务" : $"本批{Verb}已结束";
                Status.Text = problem ?? $"{title}  ·  本批已改动 {changed} 个目录，备份保存在模组目录旁。";
                if (changed == 0 && problem == null)
                    Status.Text = title + "，未改动任何模组。";
                Global.logger?.WriteLine($"一键{Verb}  ·  {Statistics.Text}" + (problem == null ? "" : "  " + problem),
                    problem == null && !rows.Any(r => r.Result.State == BatchState.Failed) ? LoggerType.Info : LoggerType.Warning);
            }
        }

        private async Task<bool> ConfirmDriveAsync(string description)
        {
            if (!Dispatcher.CheckAccess())
                return await Dispatcher.InvokeAsync(() => ConfirmDriveAsync(description)).Task.Unwrap();
            if (operation == null || operation.IsCancellationRequested)
                return false;
            if (useDriveDecision.HasValue)
                return useDriveDecision.Value;
            var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            driveChoice = choice;
            Status.Text = "等待确认 Google Drive 下载…";
            DriveDescription.Text = description;
            ForRun.IsChecked = false;
            DriveWarning.Visibility = Visibility.Visible;
            if (rows.FirstOrDefault(r => r.Result.State == BatchState.Running) is Row active)
            {
                active.Report("等待确认 Google Drive 下载…");
                Queue.SelectedItem = active;
                UpdateDetails();
                Queue.UpdateLayout();
                Queue.ScrollIntoView(active);
            }
            DeclineDrive.Focus();
            return await choice.Task;
        }

        private void Answer(bool decision)
        {
            var choice = driveChoice;
            if (choice == null)
                return;
            if (ForRun.IsChecked == true)
                useDriveDecision = decision;
            driveChoice = null;
            DriveWarning.Visibility = Visibility.Collapsed;
            choice.TrySetResult(decision);
        }

        private void AcceptDrive_Click(object sender, RoutedEventArgs e) => Answer(true);
        private void DeclineDrive_Click(object sender, RoutedEventArgs e) => Answer(false);
        private void Stop_Click(object sender, RoutedEventArgs e) => Cancel();

        private void Cancel()
        {
            if (operation == null || operation.IsCancellationRequested)
                return;
            Stop.IsEnabled = false;
            Stop.Content = "正在停止…";
            Status.Text = "正在结束当前任务，已完成的操作和备份将保留。";
            operation.Cancel();
            Answer(false);
        }

        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null || !repair || Queue.SelectedItem is not Row row ||
                !row.Result.Changed || row.Result.Backup == null)
                return;
            if (ManagerPrompt.Show(this, $"撤销「{row.Folder}」最近一步修复？\n此操作只恢复这一步改动的文件。",
                "撤销修复", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
            using var current = new CancellationTokenSource();
            operation = current;
            Search.IsEnabled = false;
            Stop.Content = "取消撤销";
            Stop.IsEnabled = true;
            UpdateSummary();
            UpdateDetails();
            Progress.IsIndeterminate = true;
            Status.Text = $"正在核对修复记录和备份  ·  {row.Folder}";
            try
            {
                ImportingChanged?.Invoke(true);
                row.Set(await service.UndoAsync(row.Folder, row.Result, current.Token));
                ModsChanged = true;
                ResultFilter.SelectedIndex = 0;
                Search.Clear();
                Queue.SelectedItem = row;
                Queue.ScrollIntoView(row);
                Status.Text = row.Result.Message;
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { Status.Text = "已取消撤销。"; }
            catch (Exception error) { Status.Text = UserErrorMessage.From(error); }
            finally
            {
                operation = null;
                Progress.IsIndeterminate = false;
                Search.IsEnabled = true;
                ImportingChanged?.Invoke(false);
                Render();
            }
        }

        internal static string BackupDirectory(string mods, string backup)
        {
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(mods)).FullName;
            var root = Path.Combine(parent, ".DivaModManager-Backups");
            RepairTarget.Guard(parent, root);
            RepairTarget.Guard(root, backup);
            // A repair which only restored missing files has a journal but
            // no displaced originals, so the "before" folder may not exist.
            if (Path.GetFileName(backup) == "before" &&
                String.Equals(Path.GetDirectoryName(Path.GetDirectoryName(backup)), Path.Combine(root, "Repairs"),
                    StringComparison.OrdinalIgnoreCase))
                backup = Path.GetDirectoryName(backup);
            if (!Directory.Exists(backup))
                throw new DirectoryNotFoundException("备份目录已移走。");
            return backup;
        }

        private void OpenBackup_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: Row { Result.Backup: string backup } })
                return;
            try
            {
                Process.Start(new ProcessStartInfo(BackupDirectory(session.ModsFolder, backup)) { UseShellExecute = true });
            }
            catch (Exception error) { Status.Text = UserErrorMessage.From(error); }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (operation == null)
                return;
            e.Cancel = true;
            Cancel();
        }

        private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (driveChoice != null)
                {
                    ForRun.IsChecked = false;
                    Answer(false);
                }
                else if (operation != null)
                    Cancel();
                else if (Search.Text.Length > 0)
                    Search.Clear();
                else
                    Close();
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F && Search.IsEnabled)
            {
                Search.Focus();
                Search.SelectAll();
            }
            else if (!started && !Search.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A)
            {
                foreach (var row in VisibleRows)
                    row.Mark(true);
                UpdateSummary();
            }
            else if (!started && e.Key == Key.Space && Queue.IsKeyboardFocusWithin &&
                e.OriginalSource is not CheckBox && Queue.SelectedItem is Row item)
            {
                if (!e.IsRepeat)
                    item.Mark(!item.Marked);
                UpdateSummary();
            }
            else
                return;
            e.Handled = true;
        }
    }
}
