using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class MainWindow : Window
    {
        // These keys are persisted independently of the translated labels.
        internal const string GameKey = "Project DIVA Mega Mix+";
        internal const string DefaultLoadout = "Default";
        private const string DefaultGamePath = @"C:\Program Files (x86)\Steam\steamapps\common\Hatsune Miku Project DIVA Mega Mix Plus\DivaMegaMix.exe";
        private readonly Queue<string> activations = new();
        private readonly DispatcherTimer activationTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly string version;
        private bool initialized, busy, closing, handlingActivation;
        private FileSystemWatcher ModsWatcher;
        private SongArtworkService.ArchiveCache songArchives;
        private bool HasDirectory => Directory.Exists(CurrentGame.ModsFolder);

        public MainWindow() : this(verifyOnly: false) { }

        internal MainWindow(bool verifyOnly)
        {
            InitializeComponent();
            if (verifyOnly)
            {
                Closing -= Window_Closing;
                Loaded -= WindowLoaded;
                return;
            }
            var assembly = Assembly.GetExecutingAssembly();
            version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion.Split('+')[0] ?? assembly.GetName().Version.ToString(3);
            BuildLabel.Text = "管理器 " + version;
            Global.logger = new Logger(ConsoleWindow);
            Global.logger.LastLine += text => LastMessage.Text = text;
            Global.logger.WriteLine($"已启动 DIVA 模组管理器 {version}。", LoggerType.Info);
            Global.ReadConfig();
            RestoreLayout();
            InitializeLoadouts(Global.config);
            LauncherOptionsBox.ItemsSource = new[] { "直接启动", "Steam" };
            LauncherOptionsBox.SelectedIndex = CurrentGame.LauncherOptionIndex is 0 or 1 ? CurrentGame.LauncherOptionIndex : 1;
            LoadoutBox.ItemsSource = Global.LoadoutItems;
            LoadoutBox.SelectedItem = CurrentGame.CurrentLoadout;
            activationTimer.Tick += ProcessActivations;
            ShowMetadata(null);
            UpdateSelectionTools();
            if (AutoUpdater.IsConfigured)
            {
                var check = new MenuItem { Header = "手动检查管理器版本" };
                check.Click += CheckManager_Click;
                UpdateButton.ContextMenu = new ContextMenu { Items = { check } };
            }
        }

        private async void WindowLoaded(object sender, RoutedEventArgs e)
        {
            if (initialized)
                return;
            await RunExclusiveAsync(async () =>
            {
                if (Global.Settings.Loaded && !CurrentGame.FirstOpen)
                {
                    var choices = new List<Choice>
                    {
                        new() { OptionText = "通过 Steam 启动", OptionSubText = "使用 Steam 打开 MEGA39+", Index = 1 },
                        new() { OptionText = "直接启动游戏", OptionSubText = "直接运行已选择的 DivaMegaMix.exe", Index = 0 }
                    };
                    var dialog = new ChoiceWindow(choices, "选择游戏启动方式") { Owner = this };
                    dialog.ShowDialog();
                    CurrentGame.LauncherOptionIndex = dialog.choice ?? 1;
                    LauncherOptionsBox.SelectedIndex = CurrentGame.LauncherOptionIndex;
                    CurrentGame.FirstOpen = CurrentGame.LauncherOptionConverted = true;
                    Global.UpdateConfig();
                    await SetupGameAsync();
                }
                else if (HasDirectory)
                    await StartWatchingAsync();
                else
                    DisplayNoLibrary();
            });
            initialized = true;
            UpdateSelectionTools();
            RefreshPackBadge();
        }

        internal async Task RunExclusiveAsync(Func<Task> action)
        {
            if (busy || closing)
                return;
            busy = true;
            WorkingPanel.Visibility = Visibility.Visible;
            Navigation.IsEnabled = GameTools.IsEnabled = false;
            try { await action(); }
            catch (OperationCanceledException) { Global.logger.WriteLine("操作已取消。", LoggerType.Info); }
            catch (Exception ex)
            {
                var text = UserErrorMessage.From(ex);
                Global.logger.WriteLine(text, LoggerType.Error);
                ManagerPrompt.Show(this, text, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                busy = false;
                Navigation.IsEnabled = GameTools.IsEnabled = true;
                WorkingPanel.Visibility = Visibility.Collapsed;
                DropBox.Visibility = Visibility.Collapsed;
                UpdateSelectionTools();
            }
        }

        internal void ReceiveActivation(string request)
        {
            if (closing || !ManagerActivation.Accepts(request))
                return;
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            if (request == "" || activations.Contains(request))
                return;
            if (activations.Count >= 20)
            {
                Global.logger.WriteLine("一键安装队列已满，请完成当前安装后重试。", LoggerType.Warning);
                return;
            }
            activations.Enqueue(request);
            activationTimer.Start();
        }

        private async void ProcessActivations(object sender, EventArgs e)
        {
            if (closing || activations.Count == 0)
            {
                activationTimer.Stop();
                return;
            }
            if (busy || !initialized || Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible))
                return;
            var request = activations.Dequeue();
            handlingActivation = true;
            try { await RunExclusiveAsync(() => new ModDownloader().DownloadAsync(request)); }
            finally { handlingActivation = false; }
        }

        private async Task SetupGameAsync()
        {
            if (await Setup.GenericAsync("DivaMegaMix.exe", DefaultGamePath, selectLocation: initialized))
            {
                songArchives = null;
                lastRemoval = null;
                UndoRemoval.Visibility = Visibility.Collapsed;
                Global.logger.WriteLine("游戏与模组目录已设置。", LoggerType.Info);
                await StartWatchingAsync();
                if (initialized)
                    RefreshPackBadge();
            }
            else if (!HasDirectory)
                DisplayNoLibrary();
        }

        private async void Setup_Click(object sender, RoutedEventArgs e)
        {
            if ((HasDirectory || File.Exists(CurrentGame.Launcher)) &&
                ManagerPrompt.Show(this, "要重新选择游戏位置吗？现有模组不会被移动。", "游戏设置",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            await RunExclusiveAsync(SetupGameAsync);
        }

        private void LauncherOptionsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!initialized || LauncherOptionsBox.SelectedIndex < 0 || LauncherOptionsBox.SelectedIndex == CurrentGame.LauncherOptionIndex)
                return;
            CurrentGame.LauncherOptionIndex = LauncherOptionsBox.SelectedIndex;
            Global.UpdateConfig();
        }

        private void Launch_Click(object sender, RoutedEventArgs e)
        {
            if (!File.Exists(CurrentGame.Launcher))
            {
                ManagerPrompt.Show(this, "请先在“游戏设置”中选择 DivaMegaMix.exe。", "启动游戏");
                return;
            }
            var target = CurrentGame.LauncherOptionIndex == 1 ? "steam://rungameid/1761390" : CurrentGame.Launcher;
            try
            {
                Global.UpdateConfig();
                Process.Start(new ProcessStartInfo(target)
                {
                    WorkingDirectory = Path.GetDirectoryName(CurrentGame.Launcher), UseShellExecute = true
                });
                Global.logger.WriteLine("正在启动 MEGA39+。", LoggerType.Info);
                WindowState = WindowState.Minimized;
            }
            catch (Exception ex) { Global.logger.WriteLine("未能启动游戏。" + UserErrorMessage.From(ex), LoggerType.Error); }
        }

        private async void CheckManager_Click(object sender, RoutedEventArgs e)
        {
            bool restart = false;
            await RunExclusiveAsync(async () =>
            {
                using var cancellation = new CancellationTokenSource();
                restart = await AutoUpdater.CheckForDMMUpdate(cancellation);
            });
            if (restart)
                Close();
        }

        private async void Update_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireFolder())
                return;
            await RunExclusiveAsync(async () =>
            {
                Global.logger.WriteLine("正在检查模组更新…", LoggerType.Info);
                await ModUpdater.CheckForUpdates(CurrentGame.ModsFolder, this);
                if (!String.IsNullOrWhiteSpace(CurrentGame.ModLoaderVersion))
                {
                    using var cancellation = new CancellationTokenSource();
                    await Setup.CheckForDMLUpdate(cancellation);
                    UpdateStats();
                }
            });
        }
    }
}
