using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.WpfTests;

public sealed partial class WorkspaceFlow
{
    private string stage = "creating the dispatcher";

    [Fact]
    public async Task ManageModsAndBrowseBothCatalogsOffline()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                // WPF posts Startup from the Application constructor, even without Run().
                var app = new App(startManager: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                var frame = new DispatcherFrame();
                var completed = false;
                app.Exit += (_, _) => frame.Continue = false;
                app.DispatcherUnhandledException += (_, e) =>
                {
                    e.Handled = true;
                    result.TrySetException(e.Exception);
                    app.Shutdown(1);
                };
                _ = app.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        Assert.Empty(app.Windows.OfType<Window>());
                        await ExerciseAsync(app);
                        completed = true;
                    }
                    catch (Exception error) { result.TrySetException(error); }
                    finally
                    {
                        stage = "shutting down the fixture application";
                        app.Shutdown();
                    }
                });
                Dispatcher.PushFrame(frame);
                Assert.True(completed, "The dispatcher stopped before the test finished.");
                result.TrySetResult();
            }
            catch (Exception error) { result.TrySetException(error); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        try { await result.Task.WaitAsync(TimeSpan.FromSeconds(45)); }
        catch (TimeoutException) { throw new TimeoutException($"No response during {stage}."); }
    }

    private static async Task UntilAsync(Func<bool> ready, string action)
    {
        var delay = Stopwatch.StartNew();
        do
        {
            await Task.Delay(20);
            Assert.True(delay.Elapsed < TimeSpan.FromSeconds(8), $"Timed out waiting for {action}");
        } while (!ready());
    }

    private static void Click(ButtonBase button)
    {
        Assert.True(button.IsEnabled, button.Name);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private async Task ExerciseAsync(App app)
    {
        var root = Directory.CreateTempSubdirectory("Dmm-UI-");
        try
        {
            var mods = root.CreateSubdirectory("Mods").FullName;
            foreach (var name in new[] { "甲", "乙", "检查" })
            {
                var folder = Directory.CreateDirectory(Path.Combine(mods, name));
                if (name != "检查")
                    File.WriteAllText(Path.Combine(folder.FullName, "config.toml"),
                        "enabled = true # 作者的注释\nauthor = '风'\nversion = '1.20'\ninclude = ['.']\n");
            }
            const string priority = "mods = 'Mods'\npriority = ['乙','甲'] # 保留\n";
            var loader = Path.Combine(root.FullName, "config.toml");
            File.WriteAllText(loader, priority);
            var game = new GameConfig
            {
                FirstOpen = true, LauncherOptionConverted = true, ModsFolder = mods,
                CurrentLoadout = "Default",
                Loadouts = new() { ["Default"] = [new() { name = "乙" }, new() { name = "甲" }, new() { name = "检查" }] }
            };
            var config = new Config { CurrentGame = MainWindow.GameKey, Configs = new() { [MainWindow.GameKey] = game } };
            Global.assemblyLocation = root.FullName;
            File.WriteAllText(Path.Combine(root.FullName, "Config.json"), JsonSerializer.Serialize(config));

            using var catalog = new OfflineCatalog();
            using var client = new HttpClient(catalog);
            var window = new MainWindow
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Width = 980, Height = 616
            };
            var gb = window.BananaBrowser;
            var dma = window.DivaBrowser;
            gb.BananaFeed = new(client);
            dma.ArchiveFeed = new(client);
            var prompts = new Queue<Action<ManagerPrompt>>();
            var unexpected = new List<string>();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (app.Windows.OfType<ManagerPrompt>().FirstOrDefault(w => w.IsLoaded) is not { } prompt)
                    return;
                if (prompts.TryDequeue(out var handler))
                    handler(prompt);
                else
                {
                    unexpected.Add(prompt.Body.Text);
                    prompt.Close();
                }
            };
            timer.Start();
            stage = "opening the local library";
            window.Show();
            await UntilAsync(() => window.Navigation.IsEnabled, "startup");
            Assert.Same(window, Assert.Single(app.Windows.OfType<Window>()));
            Assert.Equal(ShutdownMode.OnExplicitShutdown, app.ShutdownMode);
            Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);
            Assert.Equal(0, catalog.Requests);
            CheckThemeLayout(window);
            Assert.Contains(window.ModSearch.ContextMenu.Items.OfType<MenuItem>(), m => Equals(m.Header, "全选"));
            var grid = window.ModGrid;
            Assert.Equal(3, grid.Items.Count);
            Assert.Equal("乙", Global.ModList[0].name);
            Assert.False(Global.ModList[2].enabled);
            Assert.True(grid.Columns.Sum(c => c.ActualWidth) <= grid.ActualWidth + 1);
            await ExerciseBatchAsync(window, root, prompts);
            await ExerciseOnlinePreviewAsync(app, root);
            Assert.Equal(priority, File.ReadAllText(loader));
            Assert.Equal(0, catalog.Requests);
            window.ModSearch.Text = "风 1.20 甲";
            Assert.Single(grid.Items.Cast<Mod>());
            grid.SelectedIndex = 0;
            Assert.Equal("甲", window.DetailName.Text);
            Assert.False(window.MoveUp.IsEnabled);
            Click(window.ResetSearch);
            Assert.Equal(priority, File.ReadAllText(loader));

            grid.SelectedItems.Clear();
            grid.SelectedIndex = 1;
            Click(window.MoveUp);
            Assert.Equal("甲", Global.ModList[0].name);
            Assert.Equal(new[] { "甲", "乙" }, new ModConfiguration(loader).Priority);
            Assert.Contains("# 保留", File.ReadAllText(loader));
            window.StatusFilter.SelectedIndex = 3;
            var missing = Assert.Single(grid.Items.Cast<Mod>());
            Assert.Equal("检查", missing.name);
            grid.SelectedIndex = 0;
            bool safeDefault = false;
            stage = "checking missing configuration";
            prompts.Enqueue(prompt =>
            {
                safeDefault = prompt.Reject.IsCancel && prompt.Reject.IsDefault;
                prompt.Close();
            });
            Click(window.EnableSelection);
            Assert.True(safeDefault);
            Assert.False(File.Exists(Path.Combine(mods, "检查", "config.toml")));
            window.StatusFilter.SelectedIndex = 0;

            grid.SelectedItems.Clear();
            grid.SelectedIndex = 0;
            var remove = grid.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "移除模组"));
            stage = "removing a mod";
            prompts.Enqueue(prompt => Click(prompt.Accept));
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await UntilAsync(() => window.Navigation.IsEnabled && window.UndoRemoval.IsVisible, "removal");
            Assert.Equal(2, grid.Items.Count);
            Click(window.UndoRemoval);
            await UntilAsync(() => window.Navigation.IsEnabled && grid.Items.Count == 3, "restore");
            Assert.Equal("甲", Global.ModList[0].name);

            var file = Path.Combine(root.FullName, "demo.zip");
            using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("示例/config.toml").Open());
                writer.Write("name='示例'\nenabled=true\ninclude=['.']\n");
            }
            stage = "importing an archive";
            await window.ImportFilesAsync([file]);
            Assert.Empty(unexpected);
            Assert.True(File.Exists(file));
            Assert.Contains("示例", new ModConfiguration(loader).Priority);
            Assert.Equal(4, grid.Items.Count);

            stage = "navigating catalogs";
            window.Navigation.SelectedItem = window.GBModBrowser;
            await UntilAsync(() => gb.Results.Items.Count == 1, "GameBanana");
            Assert.Equal("首项", Assert.IsType<ModListing>(gb.Results.Items[0]).Name);
            Assert.Equal("模组", gb.Kind.SelectedItem);
            Assert.Equal("全部分类", Assert.IsType<GameBananaCategory>(gb.Category.SelectedItem).DisplayName);
            Assert.True(gb.Next.IsEnabled);
            Click(gb.Next);
            await UntilAsync(() => gb.Retry.IsVisible && gb.Pages.IsEnabled, "temporary page failure");
            Assert.Contains("服务器", gb.Status.Text);
            Assert.Equal(2, gb.PagePicker.SelectedItem);
            Click(gb.Retry);
            await UntilAsync(() => gb.Viewport.IsVisible && gb.Pages.IsEnabled, "page retry");
            Assert.Equal("第二页", Assert.IsType<ModListing>(gb.Results.Items[0]).Name);

            window.Navigation.SelectedItem = window.DMAModBrowser;
            await UntilAsync(() => dma.Results.Items.Count == 1, "Diva archive");
            Assert.False(dma.Sensitive.IsVisible);
            Assert.False(dma.Category.IsVisible);
            Assert.Equal("全部", dma.Kind.SelectedItem);
            Assert.Equal(-51, Assert.IsType<ModListing>(dma.Results.Items[0]).PackId);
            var calls = catalog.Requests;
            window.Navigation.SelectedItem = window.GBModBrowser;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(2, gb.PagePicker.SelectedItem);
            Assert.Equal(calls, catalog.Requests);
            stage = "closing";
            Assert.Empty(prompts);
            Assert.Empty(unexpected);
            timer.Stop();
            window.Close();
            Assert.Empty(app.Windows.OfType<Window>());
        }
        finally
        {
            stage = "removing temporary files";
            root.Delete(recursive: true);
        }
    }

    private sealed class OfflineCatalog : HttpMessageHandler
    {
        private int requests, secondPage;
        internal int Requests => Volatile.Read(ref requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref requests);
            var uri = request.RequestUri!;
            if (uri.Host == "gamebanana.com")
            {
                if (uri.AbsolutePath.Contains("Category/ByGame"))
                    return Reply("""[{"_idRow":17345,"_sName":"Custom Songs"}]""");
                if (uri.Query.Contains("_nPage=2"))
                {
                    if (Interlocked.Increment(ref secondPage) == 1)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    return Reply("""[{"_sName":"第二页"}]""");
                }
                return Reply("""[{"_sName":"首项"},{"_sName":"隐藏","_bIsNsfw":true}]""");
            }
            return Reply(uri.AbsolutePath.EndsWith("/count") ? "1" :
                """[{"id":51,"name":"曲包","post_type":"Song"},{"id":52,"private":true}]""");
        }

        private static Task<HttpResponseMessage> Reply(string json)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            response.Headers.TryAddWithoutValidation("X-GbApi-Metadata_nRecordCount", "40");
            return Task.FromResult(response);
        }
    }
}
