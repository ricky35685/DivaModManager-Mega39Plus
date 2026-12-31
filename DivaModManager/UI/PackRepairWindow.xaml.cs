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
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class PackRepairWindow : Window
    {
        private readonly SongLibrary library;
        private readonly LibraryPack pack;
        private readonly int? pv;
        private readonly SongPackSession session;
        private readonly Func<PackDownloadClient> createClient;
        private readonly SongEditService edit = new();
        private RepairTarget target;
        private RepairJournal latest;
        private RepairComparison review;
        private IReadOnlyList<RepairMount> mounts;
        private string[] mountWarnings;
        private IReadOnlyList<RepairCue> cues;
        private CancellationTokenSource operation;
        private bool closing;
        private enum Page { Sources, Compare, Mounts, Cues }
        private Page page;
        private sealed record Item(string Title, string Detail, object Value, int? PvId = null, SongEntry Entry = null)
        {
            public Visibility ArtVisibility => Show(Entry != null);
        }

        internal SongCoverLoader Covers { get; private set; }
        internal SongEditResult Result { get; private set; }
        internal Task Cleanup { get; private set; } = Task.CompletedTask;
        internal string TrackingWarning { get; private set; }
        internal event Action<bool> ImportingChanged;

        internal PackRepairWindow(Window owner, SongLibrary library, LibraryPack pack, int? pv, SongPackSession session,
            Func<PackDownloadClient> createClient = null)
        {
            InitializeComponent();
            Owner = owner;
            this.library = library;
            this.pack = pack;
            this.pv = pv;
            this.session = session;
            this.createClient = createClient ?? (() => new PackDownloadClient());
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
            PackTitle.Text = pack.Name;
            PackTitle.ToolTip = pack.Root;
            PackDetail.Text = pack.Folder + "  ·  " + pack.Caption;
            PackDetail.ToolTip = pack.Details;
            Risks.Text = (pv.HasValue ? $"当前 PV {pv}   ·   " : "") + Describe(pack);
            Risks.ToolTip = pack.NoticeText;
        }

        internal static string Describe(LibraryPack value) => $"{value.Count} 首   ·   " +
            $"选歌风险 {value.Songs.Count(t => t.Has(SongConcern.Selection))}   ·   " +
            $"图片提示 {value.Songs.Count(t => t.Has(SongConcern.Artwork))}   ·   " +
            $"未显示 {value.Songs.Count(t => t.Has(SongConcern.Visibility))}   ·   目录提示 {value.Notices.Count}";

        private async void Window_Loaded(object sender, RoutedEventArgs e) => await InitializeAsync();
        private async void Retry_Click(object sender, RoutedEventArgs e) => await InitializeAsync();

        private Task InitializeAsync() =>
            RunAsync("正在检查安装目录和备份…", async (token, progress) =>
            {
                // Publish one complete snapshot. Cancelling a long inventory scan
                // must not leave a half-initialized repair workspace enabled.
                var snapshot = await Task.Run(() =>
                {
                    var captured = RepairTarget.Capture(library.Folder, pack.Root, token);
                    var journal = RepairJournal.Latest(captured);
                    var options = RepairMounts.Options(pack, token, out var warnings);
                    var saved = ReadBackups(captured, journal, token);
                    return (captured, journal, options, warnings, saved);
                }, token);
                token.ThrowIfCancellationRequested();
                (target, latest, mounts, mountWarnings, backups) = snapshot;
                if (latest != null)
                {
                    History.Visibility = Visibility.Visible;
                    LastFix.Text = latest.Summary;
                    LastFix.ToolTip = latest.DirectoryPath;
                }
                if (mounts.Count > 0)
                    Mounts.Content = $"挂载子目录  {mounts.Count}";
                ShowSources();
                if (mounts.Count > 0 && pack.Count == 0)
                {
                    ShowMounts();
                    SetStatus("发现未加载的子目录。请核对内容并勾选需要的目录。");
                }
                else
                    await FindSourcesAsync(false, progress, token);
            });

        private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

        private void SetStatus(string message, bool error = false)
        {
            Status.Foreground = error ? new SolidColorBrush(Color.FromRgb(255, 169, 147)) : (Brush)FindResource("Muted");
            Status.Text = message;
            Status.ToolTip = message;
        }

        private async Task RunAsync(string message, Func<CancellationToken, IProgress<string>, Task> work)
        {
            if (operation != null || closing)
                return;
            using var current = operation = new CancellationTokenSource();
            var token = current.Token;
            Workspace.IsEnabled = History.IsEnabled = false;
            Retry.Visibility = Visibility.Collapsed;
            Dismiss.Content = "取消";
            Activity.IsIndeterminate = true;
            Activity.Visibility = Visibility.Visible;
            SetStatus(message);
            var progress = new Progress<string>(text =>
            {
                if (current == operation && !token.IsCancellationRequested)
                    SetStatus(text);
            });
            try
            {
                await work(token, progress);
            }
            catch (TaskCanceledException) when (!token.IsCancellationRequested)
            {
                SetStatus("连接超时，请检查网络后重试，也可以选择本地文件。", true);
            }
            catch (OperationCanceledException)
            {
                SetStatus(mounts == null ? "已取消检查。可重新检查目录和备份。" : "已取消。");
            }
            catch (Exception ex)
            {
                SetStatus(UserErrorMessage.From(ex), true);
            }
            finally
            {
                operation = null;
                Workspace.IsEnabled = mounts != null;
                Retry.Visibility = Show(mounts == null && !closing);
                History.IsEnabled = true;
                Dismiss.Content = "关闭";
                Dismiss.IsEnabled = true;
                Activity.Visibility = Visibility.Collapsed;
                if (closing || Result?.Success == true)
                    Close();
            }
        }

        private void Dismiss_Click(object sender, RoutedEventArgs e)
        {
            if (operation == null)
                Close();
            else if (!operation.IsCancellationRequested)
            {
                Dismiss.IsEnabled = false;
                SetStatus("正在取消并清理临时文件…");
                operation.Cancel();
            }
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || e.IsRepeat)
                return;
            e.Handled = true;
            Dismiss_Click(sender, e);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (operation == null)
                return;
            closing = e.Cancel = true;
            Dismiss_Click(sender, null);
        }

        private void Window_Closed(object sender, EventArgs e) => Cleanup = CleanupAsync();

        private async Task CleanupAsync()
        {
            await StopCoversAsync();
            if (review != null)
                await Task.Run(review.Dispose);
        }

        private Task StopCoversAsync()
        {
            var loader = Covers;
            Covers = null;
            return loader?.StopAsync() ?? Task.CompletedTask;
        }

        private void SetPage(Page next, string heading, string hint, string rule, IEnumerable<string> warnings = null)
        {
            page = next;
            var compare = next == Page.Compare;
            var sources = next == Page.Sources;
            Modes.Visibility = Show(!compare);
            Sources.Style = (Style)FindResource(sources ? (object)"Primary" : typeof(Button));
            Mounts.Style = (Style)FindResource(next == Page.Mounts ? (object)"Primary" : typeof(Button));
            Cues.Style = (Style)FindResource(next == Page.Cues ? (object)"Primary" : typeof(Button));
            SourceTools.Visibility = SourceList.Visibility = Show(sources);
            Changes.Visibility = Show(!sources);
            Differences.Visibility = Visibility.Collapsed;
            Differences.ItemsSource = null;
            if (sources)
                Changes.ItemsSource = null;
            ChoiceTools.Visibility = Visibility.Collapsed;
            CompareTools.Visibility = Reinstall.Visibility = Show(compare);
            Heading.Text = heading;
            Heading.ToolTip = heading;
            Hint.Text = hint;
            RuleText.Text = rule;
            Warning.Text = String.Join("\n", warnings ?? Array.Empty<string>());
            Notices.Visibility = Show(Warning.Text.Length > 0);
            Empty.Visibility = Visibility.Collapsed;
            Proceed.Visibility = Visibility.Visible;
            SetStatus("确认后才会写入。修复会先备份，完成后自动复查。");
        }

        private void SetItems(IEnumerable<Item> options, string empty)
        {
            _ = StopCoversAsync();
            var source = review;
            Covers = new SongCoverLoader((entry, token) =>
                (source != null && String.Equals(entry.ModRoot, source.Incoming.Root, StringComparison.OrdinalIgnoreCase)
                    ? source.Artwork : library.Artwork).LoadListCover(entry, true, token));
            var tracks = (review?.Incoming ?? pack).Songs.ToLookup(track => track.Entry.PvId);
            var items = options.OrderByDescending(item => pv.HasValue && pv == item.PvId)
                .Select(item => item.PvId is int id ? item with { Entry = tracks[id].FirstOrDefault()?.Entry } : item).ToArray();
            Changes.ItemsSource = items;
            if (items.Length > 0)
                Changes.ScrollIntoView(items[0]);
            else
            {
                Empty.Text = empty;
                Empty.Visibility = Visibility.Visible;
            }
            ChoiceTools.Visibility = Proceed.Visibility = Show(items.Length > 0);
            ChoosePv.Visibility = Show(pv.HasValue && items.Any(item => item.PvId == pv));
            ChoosePv.Content = $"只选 PV {pv}";
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            var count = Changes.SelectedItems.Count;
            SelectedCount.Text = $"已选 {count} / {Changes.Items.Count} 项";
            Proceed.Content = page switch
            {
                Page.Mounts => "备份并挂载…",
                Page.Cues => "备份并调整…",
                _ => "备份并补齐…"
            };
            Proceed.IsEnabled = count > 0;
        }

        private void Changes_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (page != Page.Sources)
                UpdateSelection();
        }

        private void ChoosePv_Click(object sender, RoutedEventArgs e)
        {
            Changes.UnselectAll();
            foreach (var item in Changes.Items.Cast<Item>().Where(item => item.PvId == pv))
                Changes.SelectedItems.Add(item);
        }

        private void ChooseAll_Click(object sender, RoutedEventArgs e) => Changes.SelectAll();
        private void Clear_Click(object sender, RoutedEventArgs e) => Changes.UnselectAll();

        private void Mounts_Click(object sender, RoutedEventArgs e) => ShowMounts();

        private void ShowMounts()
        {
            SetPage(Page.Mounts, "选择要加载的子目录",
                "在 config.toml 的 include 中追加所选目录。可选分包和 DLC 请按需选择，避免与现有曲库重复。",
                "仅更新挂载配置，保留文件位置、开关和原来的加载顺序。", mountWarnings);
            var others = library.Songs.Where(t => t.Pack != pack && t.Pack.Active)
                .Select(t => t.Entry.PvId).ToHashSet();
            SetItems(mounts.Select(mount =>
            {
                var shared = mount.PvIds.Where(others.Contains).ToArray();
                var note = shared.Length == 0 ? "" : "\n与其他启用包重合 " + shared.Length +
                    " 首，含 PV " + String.Join("、", shared.Take(6)) + "。请核对优先级。";
                return new Item(mount.Label, mount.Detail + note, mount);
            }), "未发现可安全挂载的子目录。\n若文件缺失，可从完整包重新下载与修复。");
        }

        private async void Cues_Click(object sender, RoutedEventArgs e)
        {
            if (cues == null)
            {
                await RunAsync("正在静音检查本包音轨时长和选歌片段…", async (token, _) =>
                {
                    var available = await Task.Run(() => RepairCues.Options(pack, token), token);
                    token.ThrowIfCancellationRequested();
                    cues = available;
                });
                if (cues == null || closing)
                    return;
            }
            SetPage(Page.Cues, "检查选歌试听的起点与时长",
                "按本包各演唱版本中最短的可用时长计算。跳过损坏、缺失或由其他包提供的音轨。",
                "只修改勾选歌曲的选歌时间，保留音频、谱面和其他参数。");
            SetItems(cues.Select(cue => new Item($"PV {cue.PvId}    {SongName(cue.PvId)}    ·    {cue.Before}   →   {cue.After}",
                cue.Detail + "\n" + Path.GetRelativePath(pack.Root, cue.Database), cue, cue.PvId)),
                "没有能安全调整的选歌时间。\n若音轨缺失或损坏，请先从同版本的完整包补齐。");
        }

        private string SongName(int id) => pack.Songs.FirstOrDefault(t => t.Entry.PvId == id)?.Entry.SongName ?? "";

        private async void Proceed_Click(object sender, RoutedEventArgs e)
        {
            if (page == Page.Sources)
            {
                await InspectSelectedAsync();
                return;
            }
            var items = Changes.SelectedItems.Cast<Item>().ToArray();
            if (items.Length == 0)
                return;
            var choice = page switch
            {
                Page.Cues => new RepairSelection(Cues: items.Select(i => (RepairCue)i.Value).ToArray()),
                Page.Mounts => new RepairSelection(Mounts: items.Select(i => (RepairMount)i.Value).ToArray()),
                _ => new RepairSelection(review, items.Select(i => (RepairAsset)i.Value).ToArray())
            };
            var details = String.Join("\n", items.Take(5).Select(i => i.Title)) +
                (items.Length > 5 ? $"\n另有 {items.Length - 5} 项" : "");
            if (Confirm(choice.Action, $"将修改 {items.Length} 项\n{details}\n\n{RuleText.Text}", "备份并确认"))
                await ApplyAsync(choice);
        }

        private async void Reinstall_Click(object sender, RoutedEventArgs e)
        {
            if (review?.CanReplace != true)
                return;
            var details = $"{review.Incoming.Name}  ·  {review.Version}\n{review.Delta}\n{Warning.Text}\n\n" +
                "将用来源中的完整目录替换现有文件。本地改图、谱面和配置会保留在备份中，不会合并。启用状态和加载顺序保持不变。";
            if (Confirm("整包重装", details, review.HasCode ? "信任插件并重装" : "备份并重装"))
                await ApplyAsync(new RepairSelection(review, Whole: true));
        }

        private bool Confirm(string title, string body, string action)
        {
            var dialog = new SongPackDialog(this, title, $"{pack.Name}  ·  {pack.Version}\n{pack.Root}\n\n{body}", action);
            dialog.Accept.IsDefault = false;
            return dialog.ShowDialog() == true;
        }

        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (latest != null && Confirm("撤销上次修复", latest.Summary +
                "\n\n恢复修复前的内容，并保留这次替换下来的文件。如果相关文件已经改动，撤销会停止。", "确认撤销"))
                await ApplyAsync(null);
        }

        private async Task ApplyAsync(RepairSelection choice)
        {
            await RunAsync(choice == null ? "正在核对备份并撤销…" : "正在复核文件、创建备份并修复…", async (token, _) =>
            {
                try
                {
                    if (choice == null || choice.Whole)
                        await StopCoversAsync();
                    ImportingChanged?.Invoke(true);
                    Result = choice == null ? await edit.UndoRepairAsync(target, latest, token) :
                        await edit.ApplyRepairAsync(target, pack, choice, token);
                    if (!Result.Success)
                    {
                        SetStatus(Result.Message, true);
                        return;
                    }
                    try
                    {
                        if (choice == null)
                            RepairTracking.Undo(session, latest);
                        else if (choice.Whole)
                            RepairTracking.Record(session, review, Result);
                        if (choice == null || choice.Whole)
                            await session.ScanAsync(CancellationToken.None, trackLocal: false);
                    }
                    catch (Exception ex)
                    {
                        TrackingWarning = "曲包已改动，版本记录未能同步。" + UserErrorMessage.From(ex);
                    }
                }
                finally { ImportingChanged?.Invoke(false); }
            });
        }

        private void Backup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RepairTarget.Guard(target.Parent, latest.DirectoryPath);
                if (!Directory.Exists(latest.DirectoryPath))
                    throw new DirectoryNotFoundException("备份已移动。");
                Process.Start(new ProcessStartInfo(latest.DirectoryPath) { UseShellExecute = true });
            }
            catch (Exception ex) { SetStatus(UserErrorMessage.From(ex), true); }
        }
    }
}
