using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private ObservableCollection<Mod> displayed;
        private string[] displayedOrder = Array.Empty<string>();
        private CancellationTokenSource statsCancellation;
        private string sizeSummary;
        private DispatcherTimer folderRefresh;
        private bool orderPending;
        private GameConfig CurrentGame => Global.config.Configs[Global.config.CurrentGame];

        private async Task StartWatchingAsync()
        {
            ModsWatcher?.Dispose();
            ModsWatcher = new FileSystemWatcher(CurrentGame.ModsFolder) { NotifyFilter = NotifyFilters.DirectoryName };
            ModsWatcher.Created += OnModified;
            ModsWatcher.Deleted += OnModified;
            ModsWatcher.Renamed += OnModified;
            ModsWatcher.Error += (sender, _) => ScheduleFolderRefresh(sender);
            ModsWatcher.EnableRaisingEvents = true;
            await ReadRowsAsync();
        }

        internal async Task ReadRowsAsync()
        {
            string folder = CurrentGame.ModsFolder;
            if (!HasDirectory)
            {
                DisplayNoLibrary();
                return;
            }
            var previous = Global.ModList.ToArray();
            var rows = await Task.Run(() => ModLoader.Read(folder, previous, false,
                message => Global.logger.WriteLine(message, LoggerType.Warning)));
            if (!closing && folder == CurrentGame.ModsFolder)
            {
                BindRows(new ObservableCollection<Mod>(rows));
                UpdateStatsAsync(folder);
            }
        }

        private void OnModified(object sender, FileSystemEventArgs e) => ScheduleFolderRefresh(sender);

        private void ScheduleFolderRefresh(object sender)
        {
            // The watcher runs off the UI thread. A folder swap can produce
            // several events before the final directory is in place.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(sender, ModsWatcher) || !IsLoaded)
                    return;
                if (folderRefresh == null)
                {
                    folderRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
                    folderRefresh.Tick += async (_, _) =>
                    {
                        if (busy || ModsWatcher?.EnableRaisingEvents == false ||
                            Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible))
                            return;
                        folderRefresh.Stop();
                        await RunExclusiveAsync(ReadRowsAsync);
                    };
                }
                folderRefresh.Stop();
                folderRefresh.Start();
            }));
        }

        internal void Refresh() => Refresh(switching: false);

        private void Refresh(bool switching)
        {
            var folder = CurrentGame.ModsFolder;
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                DisplayNoLibrary();
                return;
            }
            try
            {
                var rows = ModLoader.Read(folder, Global.ModList, switching,
                    message => Global.logger.WriteLine(message, LoggerType.Warning));
                if (switching)
                    ModLoader.Apply(folder, rows, rows.Where(m => m.ValidConfig), requirePriority: true);
                BindRows(new ObservableCollection<Mod>(rows));
                UpdateStatsAsync(folder);
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"无法读取或应用模组配置。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                if (switching)
                    throw;
            }
        }

        private void BindRows(ObservableCollection<Mod> rows)
        {
            var selection = SelectedRows().Select(row => row.name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (displayed != null)
                displayed.CollectionChanged -= OrderChanged;
            displayed = Global.ModList = rows;
            CurrentGame.Loadouts[CurrentGame.CurrentLoadout] = rows;
            SetIndices();
            ModGrid.ItemsSource = rows;
            displayed.CollectionChanged += OrderChanged;
            ApplyFilter();
            foreach (var row in ModGrid.Items.OfType<Mod>().Where(m => selection.Contains(m.name)))
                ModGrid.SelectedItems.Add(row);
        }

        private void SetIndices()
        {
            displayedOrder = displayed.Select(m => m.name).ToArray();
            for (int index = 0; index < displayed.Count; index++)
                displayed[index].LoadIndex = index + 1;
        }

        private void OrderChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            // Gong can issue a Move or a remove/insert pair for one drag.
            // Ignore row materialization, scrolling and partial changes.
            if (orderPending)
                return;
            orderPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                orderPending = false;
                if (displayed != sender || !IsLoaded)
                    return;
                var names = displayed.Select(m => m.name).ToArray();
                if (displayedOrder.SequenceEqual(names) || displayedOrder.Length != names.Length ||
                    !displayedOrder.ToHashSet().SetEquals(names))
                    return;
                SaveRows(Array.Empty<Mod>());
            }));
        }

        private void SaveRows(IReadOnlyCollection<Mod> changed, List<Mod> missing = null, ObservableCollection<Mod> reordered = null)
        {
            try
            {
                ModLoader.Apply(CurrentGame.ModsFolder, reordered ?? Global.ModList, changed,
                    createConfigs: missing, requirePriority: changed.Count == 0);
                if (reordered != null)
                    BindRows(reordered);
                else
                    SetIndices();
                Global.UpdateConfig();
                if (Filtered)
                    ModGrid.Items.Refresh();
                if (missing?.Count > 0 || ModGrid.SelectedItems.Count > 1)
                    ShowMetadata((ModGrid.SelectedItem as Mod)?.name);
                UpdateSelectionTools();
                UpdateStats();
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"没有保存本次更改。{UserErrorMessage.From(ex)}", LoggerType.Error);
                if (displayed != null && !displayedOrder.SequenceEqual(displayed.Select(m => m.name)))
                {
                    // Drag-and-drop reorders the bound collection before the save.
                    var previous = displayed.ToDictionary(m => m.name, StringComparer.OrdinalIgnoreCase);
                    if (displayedOrder.All(previous.ContainsKey))
                        Global.ModList = new(displayedOrder.Select(name => previous[name]));
                }
                Refresh();
            }
        }

        private void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox { DataContext: Mod mod } box)
            {
                SetEnabled(new[] { mod }, box.IsChecked == true);
                box.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
            }
        }

        private void SetEnabled(IReadOnlyList<Mod> mods, bool? enabled = null)
        {
            var changed = new List<Mod>();
            var missing = new List<Mod>();
            try
            {
                foreach (var mod in mods)
                {
                    if (!Global.ModList.Contains(mod))
                        continue;
                    var next = enabled ?? !mod.enabled;
                    if (mod.enabled == next && mod.ValidConfig)
                        continue;
                    var path = Path.Combine(CurrentGame.ModsFolder, mod.name, "config.toml");
                    if (!File.Exists(path))
                    {
                        if (!next || ManagerPrompt.Show(this,
                            $"“{mod.name}”缺少 config.toml。要创建默认配置并加载这个目录吗？", "创建模组配置",
                            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                            continue;
                        missing.Add(mod);
                    }
                    mod.enabled = next;
                    changed.Add(mod);
                }
                if (changed.Count > 0)
                    SaveRows(changed, missing);
                else
                    ModGrid.Items.Refresh();
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"无法应用模组开关。{UserErrorMessage.From(ex)}", LoggerType.Error);
                Refresh();
            }
        }

        private void UpdateStats()
        {
            var loader = CurrentGame.ModLoaderVersion;
            Stats.Text = $"共 {displayed?.Count ?? 0} 个模组    ·    已启用 {displayed?.Count(m => m.enabled) ?? 0}" +
                sizeSummary + (String.IsNullOrEmpty(loader) ? "" : $"    ·    加载器 {loader}");
            Stats.ToolTip = Stats.Text;
        }

        private async void UpdateStatsAsync(string folder)
        {
            statsCancellation?.Cancel();
            statsCancellation?.Dispose();
            statsCancellation = new CancellationTokenSource();
            var token = statsCancellation.Token;
            sizeSummary = "";
            UpdateStats();
            try
            {
                var summary = await Task.Run(() =>
                {
                    long files = 0, bytes = 0;
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
                    };
                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        bytes += file.Length;
                        files++;
                    }
                    return $"    ·    {files:N0} 个文件    ·    {StringConverters.FormatSize(bytes)}";
                }, token);
                if (!token.IsCancellationRequested)
                {
                    sizeSummary = summary;
                    UpdateStats();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                if (!token.IsCancellationRequested)
                    Global.logger.WriteLine($"无法统计模组大小。{UserErrorMessage.From(ex)}", LoggerType.Warning);
            }
        }
    }
}
