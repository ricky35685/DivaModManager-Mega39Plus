using System;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DivaModManager
{
    public partial class App : Application
    {
        private readonly bool startManager;
        private ManagerActivation activation;

        public App() : this(startManager: Assembly.GetEntryAssembly() == typeof(App).Assembly) { }

        internal App(bool startManager)
        {
            this.startManager = startManager;
            // Localize WPF controls while leaving data formats and file parsing alone.
            CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture =
                CultureInfo.GetCultureInfo("zh-CN");
            EventManager.RegisterClassHandler(typeof(TextBoxBase), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(SetTextCommands));
        }

        private static void SetTextCommands(object sender, RoutedEventArgs args)
        {
            if (sender is not TextBoxBase field || field.ContextMenu != null ||
                field.ReadLocalValue(FrameworkElement.ContextMenuProperty) != DependencyProperty.UnsetValue ||
                !ContextMenuService.GetIsEnabled(field))
                return;
            var menu = new ContextMenu { FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI") };
            void Add(string label, RoutedCommand command) =>
                menu.Items.Add(new MenuItem { Header = label, Command = command, CommandTarget = field });
            if (!field.IsReadOnly)
            {
                Add("撤销", ApplicationCommands.Undo);
                Add("重做", ApplicationCommands.Redo);
                menu.Items.Add(new Separator());
                Add("剪切", ApplicationCommands.Cut);
            }
            Add("复制", ApplicationCommands.Copy);
            if (!field.IsReadOnly)
                Add("粘贴", ApplicationCommands.Paste);
            menu.Items.Add(new Separator());
            Add("全选", ApplicationCommands.SelectAll);
            field.ContextMenu = menu;
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            // WPF queues Startup when Application is constructed, even when a
            // host only loads our resources and pumps its own dispatcher.
            if (!startManager)
                return;

            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (e.Args.Length == 1 && e.Args[0] == "--verify-install")
            {
                VerifyInstallation();
                return;
            }

            var link = e.Args.Length > 1 && e.Args[0] == "-download" ? e.Args[1] : "";
            try
            {
                if (!ManagerActivation.Accepts(link))
                {
                    ManagerPrompt.Show("一键安装链接无效，请从 GameBanana 或 Diva 云盘的发布页重新选择文件。",
                        "一键安装", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Shutdown(1);
                    return;
                }
                activation = new ManagerActivation(Environment.ProcessPath);
                if (!activation.IsPrimary)
                {
                    await activation.ForwardAsync(link);
                    Shutdown();
                    return;
                }

                DispatcherUnhandledException += OnUiError;
                var window = new MainWindow();
                MainWindow = window;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                if (!RegistryConfig.InstallGBHandler())
                    Global.logger.WriteLine(RegistryConfig.LastError, LoggerType.Warning);
                _ = activation.ListenAsync(request =>
                    Dispatcher.BeginInvoke(new Action(() => window.ReceiveActivation(request))));
                window.Show();
                if (!String.IsNullOrEmpty(link))
                    window.ReceiveActivation(link);
            }
            catch (Exception error)
            {
                var reason = activation?.IsPrimary == false
                    ? "无法与已打开的管理器通信，请切换到原窗口后重试。"
                    : "管理器启动失败。";
                ManagerPrompt.Show(reason + UserErrorMessage.From(error), "启动管理器",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            activation?.Dispose();
            base.OnExit(e);
        }

        private static void OnUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            var message = UserErrorMessage.From(e.Exception);
            Global.logger?.WriteLine(message, LoggerType.Error);
            ManagerPrompt.Show(message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void VerifyInstallation()
        {
            // Do not register a protocol or touch local settings during package verification.
            try
            {
                var logo = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Icons/mmplus.png"),
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                using var archive = new MikuMikuLibrary.Archives.FarcArchive();
                var shell = new MainWindow(verifyOnly: true);
                shell.ApplyTemplate();
                ZipExtractor.VerifyNativeLibrary();
                var canRegister = RegistryConfig.CanRegister(AppContext.BaseDirectory, Environment.ProcessPath);
                Shutdown(logo.PixelWidth > 0 && canRegister ? 0 : 1);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(UserErrorMessage.From(error));
                Shutdown(1);
            }
        }
    }
}
