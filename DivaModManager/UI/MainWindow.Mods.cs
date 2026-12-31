using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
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

        private void WatchMods()
        {
            ModsWatcher?.Dispose();
            ModsWatcher = new FileSystemWatcher(CurrentGame.ModsFolder) { NotifyFilter = NotifyFilters.DirectoryName };
            ModsWatcher.Created += OnModified;
            ModsWatcher.Deleted += OnModified;
            ModsWatcher.Renamed += OnModified;
            Refresh();
            ModsWatcher.EnableRaisingEvents = true;
        }

        private void OnModified(object sender, FileSystemEventArgs e)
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
                    folderRefresh.Tick += (_, _) =>
                    {
                        folderRefresh.Stop();
                        Refresh();
                    };
                }
                folderRefresh.Stop();
                folderRefresh.Start();
            }));
        }

        private void Refresh(bool switching = false)
        {
            var folder = CurrentGame.ModsFolder;
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                if (CurrentGame.FirstOpen)
                    Global.logger.WriteLine("Please click Setup before installing mods!", LoggerType.Warning);
                return;
            }
            try
            {
                var rows = ModLoader.Read(folder, Global.ModList, switching,
                    message => Global.logger.WriteLine(message, LoggerType.Warning));
                if (switching)
                    ModLoader.Apply(folder, rows, rows.Where(m => m.ValidConfig));
                BindRows(new ObservableCollection<Mod>(rows));
                UpdateStatsAsync(folder);
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"无法读取或应用模组配置。{ex.Message}", LoggerType.Warning);
                if (switching)
                    throw;
            }
        }

        private void BindRows(ObservableCollection<Mod> rows)
        {
            if (displayed != null)
                displayed.CollectionChanged -= OrderChanged;
            displayed = Global.ModList = rows;
            CurrentGame.Loadouts[CurrentGame.CurrentLoadout] = rows;
            displayedOrder = rows.Select(m => m.name).ToArray();
            ModGrid.ItemsSource = rows;
            displayed.CollectionChanged += OrderChanged;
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

        private void SaveRows(IEnumerable<Mod> changed)
        {
            try
            {
                ModLoader.Apply(CurrentGame.ModsFolder, Global.ModList, changed);
                displayedOrder = Global.ModList.Select(m => m.name).ToArray();
                Global.UpdateConfig();
                ModGrid.Items.Refresh();
                UpdateStats();
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"没有保存本次更改。{ex.Message}", LoggerType.Error);
                Refresh();
            }
        }

        private void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox { DataContext: Mod mod } box)
                SetEnabled(new[] { mod }, box.IsChecked == true);
        }

        private void SetEnabled(IReadOnlyList<Mod> mods, bool? enabled = null)
        {
            var changed = new List<Mod>();
            try
            {
                foreach (var mod in mods)
                {
                    if (!Global.ModList.Contains(mod))
                        continue;
                    var next = enabled ?? !mod.enabled;
                    var path = Path.Combine(CurrentGame.ModsFolder, mod.name, "config.toml");
                    if (!File.Exists(path))
                    {
                        if (!next || MessageBox.Show(this,
                            $"“{mod.name}”缺少 config.toml。要创建默认配置并加载这个目录吗？", "创建模组配置",
                            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                            continue;
                        SongEditService.ValidatePathUnderRoot(CurrentGame.ModsFolder, path);
                        ModConfiguration.WriteAtomic(path, Encoding.UTF8.GetBytes("enabled = true\r\ninclude = [\".\"]\r\n"), createOnly: true);
                        mod.ValidConfig = true;
                    }
                    mod.enabled = next;
                    changed.Add(mod);
                }
                if (changed.Count > 0)
                    SaveRows(changed);
                else
                    ModGrid.Items.Refresh();
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger.WriteLine($"无法应用模组开关。{ex.Message}", LoggerType.Error);
                Refresh();
            }
        }

        private void UpdateStats()
        {
            var loader = CurrentGame.ModLoaderVersion;
            Stats.Text = $"{Global.ModList.Count(x => x.enabled)}/{Global.ModList.Count} mods" +
                sizeSummary + (String.IsNullOrEmpty(loader) ? "" : $" • DML v{loader}") + $" • DMM v{version}";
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
                    return $" • {files:N0} files • {StringConverters.FormatSize(bytes)}";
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
                    Global.logger.WriteLine($"无法统计模组大小。{ex.Message}", LoggerType.Warning);
            }
        }
    }
}
