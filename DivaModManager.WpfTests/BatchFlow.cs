using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DivaModManager.SongPacks;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.WpfTests;

public sealed partial class WorkspaceFlow
{
    private static CheckBox FindCheck(ItemsControl control, int index, string name)
    {
        control.UpdateLayout();
        var row = control.ItemContainerGenerator.ContainerFromIndex(index);
        Assert.NotNull(row);
        return Assert.Single(Descendants(row), check => check.Name == name);

        static IEnumerable<CheckBox> Descendants(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is CheckBox check)
                    yield return check;
                foreach (var descendant in Descendants(child))
                    yield return descendant;
            }
        }
    }

    private static void Toggle(CheckBox check)
    {
        var peer = new CheckBoxAutomationPeer(check);
        var provider = Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
        provider.Toggle();
    }

    private async Task ExerciseBatchAsync(MainWindow window, DirectoryInfo root, Queue<Action<ManagerPrompt>> prompts)
    {
        stage = "checking explicit multi-selection and filtered rows";
        var grid = window.ModGrid;
        var original = Global.ModList.Select(m => (m.name, m.enabled)).ToArray();
        grid.UnselectAll();
        var first = FindCheck(grid, 0, "ModCheck");
        var mouse = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent
        };
        first.RaiseEvent(mouse);
        Assert.True(mouse.Handled);
        Assert.True(first.IsChecked);
        Toggle(FindCheck(grid, 1, "ModCheck"));
        Assert.Equal(2, grid.SelectedItems.Count);
        Assert.Null(window.SelectAllMods.IsChecked);
        Assert.Contains("2 / 3", window.ListSummary.Text);
        Assert.True(window.BatchUpdateButton.IsEnabled && window.BatchRepairButton.IsEnabled);
        Toggle(window.SelectAllMods);
        Assert.True(window.SelectAllMods.IsChecked);
        Assert.Equal(3, grid.SelectedItems.Count);
        window.ModSearch.Text = "甲";
        Assert.Equal("甲", Assert.Single(grid.SelectedItems.Cast<Mod>()).name);
        Click(window.ResetSearch);
        Assert.Single(grid.SelectedItems.Cast<Mod>());
        Toggle(window.SelectAllMods);
        Toggle(window.SelectAllMods);
        Assert.Empty(grid.SelectedItems);
        Assert.Equal(original, Global.ModList.Select(m => (m.name, m.enabled)));
        Assert.Contains("预览", Assert.IsType<string>(window.BatchUpdateButton.ToolTip));

        var library = root.CreateSubdirectory("批量操作");
        var mods = library.CreateSubdirectory("Mods").FullName;
        var db = CreateBatchPack(mods, "示例", 96621);
        var other = CreateBatchPack(mods, "另一个", 96622);
        var previous = File.ReadAllBytes(db);
        var untouched = File.ReadAllBytes(other);
        File.WriteAllText(Path.Combine(mods, "示例", "mod.json"), """{"homepage":"https://gamebanana.com/mods/39","cat":"Custom Song"}""");
        using var handler = new BatchSites();
        using var client = new HttpClient(handler);
        var store = new SongPackStore(mods, library.FullName);
        var session = new SongPackSession(mods, store, new SongPackClient(client), new DivaPackClient(client));
        await session.ScanAsync(default, trackLocal: false);
        var watch = new List<bool>();
        BatchWindow Open(string[] names, bool repair)
        {
            var view = new BatchWindow(window, session, names, repair, runImmediately: repair, packsOnly: true,
                clients: () => throw new InvalidOperationException("Unexpected download"))
            {
                ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Width = 810, Height = 548
            };
            view.ImportingChanged += watch.Add;
            view.Show();
            return view;
        }

        stage = "checking preview scope, cancellation and retry";
        var update = Open(["示例", "另一个", "示例"], false);
        Assert.Equal("2 / 2", update.Fraction.Text);
        Toggle(FindCheck(update.Queue, 0, "RowCheck"));
        Assert.Equal("1 / 2", update.Fraction.Text);
        Toggle(update.CheckAll);
        update.Search.Text = "示例";
        Assert.Single(update.Queue.Items);
        update.Search.Clear();
        Assert.Equal("1 / 2", update.Fraction.Text);
        Assert.False(FindCheck(update.Queue, 1, "RowCheck").IsChecked);
        Click(update.Execute);
        await UntilAsync(() => handler.Calls == 1 && update.Stop.IsVisible, "the pending publication query");
        Assert.False(update.Search.IsEnabled);
        Click(update.Stop);
        await UntilAsync(() => update.Dismiss.IsVisible, "queued cancellation");
        Assert.Single(update.Queue.Items);
        Assert.Contains("取消 1", update.Statistics.Text);
        Assert.True(update.Execute.IsVisible);
        Click(update.Execute);
        await UntilAsync(() => update.Dismiss.IsVisible, "transient failure");
        Assert.Contains("失败 1", update.Statistics.Text);
        update.ResultFilter.SelectedIndex = 1;
        Assert.True(update.Empty.IsVisible);
        Assert.False(update.Execute.IsVisible);
        update.ResultFilter.SelectedIndex = 2;
        Assert.Single(update.Queue.Items);
        Assert.True(update.Execute.IsVisible);
        Click(update.Execute);
        await UntilAsync(() => update.Dismiss.IsVisible, "retry without applying the same release");
        Assert.Equal(3, handler.Calls);
        Assert.Contains("跳过 1", update.Statistics.Text);
        Assert.False(update.Execute.IsVisible || update.ModsChanged);
        Assert.Equal(new[] { true, false, true, false, true, false }, watch);
        Assert.Equal(previous, File.ReadAllBytes(db));
        Click(update.Dismiss);

        stage = "repairing and undoing a single directory in the task window";
        watch.Clear();
        var repair = Open(["另一个"], true);
        await UntilAsync(() => repair.ModsChanged && repair.Dismiss.IsVisible, "verified cue adjustment");
        Assert.True(repair.UndoButton.IsVisible);
        Assert.Contains("复查 1 首", repair.Details.Text);
        Assert.Contains("sabi.start_time=0", File.ReadAllText(other));
        prompts.Enqueue(prompt => prompt.Close());
        Click(repair.UndoButton);
        Assert.Contains("sabi.start_time=0", File.ReadAllText(other));
        prompts.Enqueue(prompt => Click(prompt.Accept));
        Click(repair.UndoButton);
        await UntilAsync(() => repair.Dismiss.IsVisible && !repair.UndoButton.IsVisible, "verified undo");
        Assert.Equal(untouched, File.ReadAllBytes(other));
        Assert.Equal(previous, File.ReadAllBytes(db));
        Assert.Equal(new[] { true, false, true, false }, watch);
        Assert.Contains("撤销 1", repair.Statistics.Text);
        Assert.True(repair.ModsChanged);
        Assert.False(store.IsEnabled);
        Assert.Equal(3, handler.Calls);
        Click(repair.Dismiss);

        stage = "linking only the filtered unlinked package without installing anything";
        var catalog = store.ReadCatalog();
        foreach (var (name, id) in new[] { ("待关联晨光", 40), ("待关联黄昏", 41) })
        {
            CreateBatchPack(mods, name, 96600 + id);
            File.WriteAllText(Path.Combine(mods, name, "config.toml"),
                $"name='{name}'\nauthor='测试作者'\nversion='1'\nenabled=true\ninclude=['.']\n");
            catalog.Releases[id] = new SongPackRelease { Id = id, Title = name, Author = "测试作者", Version = "1", Updated = 100 };
        }
        store.Save(catalog);
        session = new SongPackSession(mods, store, new SongPackClient(client), new DivaPackClient(client));
        var links = Open(["待关联晨光", "待关联黄昏"], false);
        Click(links.Execute);
        await UntilAsync(() => links.Dismiss.IsVisible && links.BatchLinks.IsVisible, "batch link entry");
        links.Search.Text = "晨光";
        Assert.Single(links.Queue.Items);
        var chooser = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        chooser.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<PackLinkWindow>().FirstOrDefault(w => w.IsLoaded) is not { } choices)
                return;
            chooser.Stop();
            Assert.Single(choices.Rows.Items);
            Assert.Empty(choices.Selected);
            Click(choices.SuggestButton);
            Assert.Equal("待关联晨光", Assert.Single(choices.Selected).Local.Folder);
            Click(choices.Confirm);
        };
        chooser.Start();
        Click(links.BatchLinks);
        await UntilAsync(() => links.UpdateLinked.IsVisible, "accepted local association");
        Assert.False(chooser.IsEnabled);
        Assert.False(links.ModsChanged);
        Assert.Single(links.Queue.Items);
        Assert.Equal(3, handler.Calls);
        Assert.Equal("待关联晨光", store.ReadPreferences().Get(40).LinkedFolder);
        Assert.Null(store.ReadPreferences().Get(41).LinkedFolder);
        Assert.Empty(store.ReadPreferences().Get(40).History);
        Click(links.UpdateLinked);
        await UntilAsync(() => links.Dismiss.IsVisible, "recheck after linking");
        Assert.False(links.ModsChanged || links.UpdateLinked.IsVisible);
        Assert.True(links.BatchLinks.IsVisible);
        Assert.Equal(4, handler.Calls);
        Assert.Contains("跳过 1", links.Statistics.Text);
        Assert.Contains("待核对 1", links.Statistics.Text);
        Click(links.Dismiss);

        await ExerciseBatchViewsAsync(window, mods, store, client);
        Assert.Equal(4, handler.Calls);
    }

    private async Task ExerciseBatchViewsAsync(MainWindow owner, string mods, SongPackStore store, HttpClient client)
    {
        stage = "checking independent selection in the library";
        var library = new SongManagerWindow(mods, null)
        {
            Owner = owner, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ArtworkCachePath = store.ArtworkPath
        };
        library.Show();
        await UntilAsync(() => library.PackList.Items.Count == 4 && library.CheckAllPacks.IsEnabled, "library scan");
        library.PackList.SelectedIndex = 0;
        var original = library.PackList.SelectedItem;
        Toggle(FindCheck(library.PackList, 1, "PackCheck"));
        Assert.Same(original, library.PackList.SelectedItem);
        Assert.Null(library.CheckAllPacks.IsChecked);
        Assert.Contains("1 / 4", library.BatchScope.Text);
        Toggle(library.CheckAllPacks);
        Assert.Contains("4 / 4", library.BatchScope.Text);
        library.PackSearch.Text = "晨光";
        Assert.Single(library.PackList.Items);
        Assert.True(library.CheckAllPacks.IsChecked);
        library.PackSearch.Clear();
        Assert.Contains("1 / 4", library.BatchScope.Text);
        Click(library.ClearPackChecks);
        Assert.False(library.CheckAllPacks.IsChecked);
        library.Close();

        stage = "checking feed selection and filtered follow";
        store.Save(store.ReadCatalog() with { LastRefresh = DateTimeOffset.UtcNow, LastDivaRefresh = DateTimeOffset.UtcNow });
        var session = new SongPackSession(mods, store, new SongPackClient(client), new DivaPackClient(client));
        var feed = new SongPackWindow(session, folder: "待关联晨光")
        {
            Owner = owner, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        feed.Show();
        await UntilAsync(() => feed.Packs.Items.Count == 4 && feed.BatchBar.IsEnabled, "installed feed");
        var selected = feed.Packs.SelectedItem;
        Toggle(FindCheck(feed.Packs, feed.Packs.SelectedIndex == 0 ? 1 : 0, "PackCheck"));
        Assert.Same(selected, feed.Packs.SelectedItem);
        Assert.Null(feed.SelectAllCheck.IsChecked);
        Toggle(feed.SelectAllCheck);
        Assert.True(feed.SelectAllCheck.IsChecked);
        Assert.Contains("4 / 4", feed.BatchCount.Text);
        feed.Search.Text = "晨光";
        Assert.Single(feed.Packs.Items);
        Assert.Contains("1 / 1", feed.BatchCount.Text);
        feed.Search.Clear();
        Assert.Contains("1 / 4", feed.BatchCount.Text);
        Assert.True(feed.BatchFollowButton.IsVisible);
        Click(feed.BatchFollowButton);
        await UntilAsync(() => feed.SelectAllCheck.IsChecked == false, "reset after following");
        Assert.NotNull(store.ReadPreferences().Get(40).FollowedAt);
        Assert.Null(store.ReadPreferences().Get(39).FollowedAt);
        Assert.Null(store.ReadPreferences().Get(41).FollowedAt);
        Assert.DoesNotContain(session.Rows, row => row.Receipt != null);
        feed.Close();
    }

    private static string CreateBatchPack(string mods, string folder, int pv)
    {
        var pack = Directory.CreateDirectory(Path.Combine(mods, folder));
        var scripts = pack.CreateSubdirectory("rom/script");
        var sounds = pack.CreateSubdirectory("rom/sound/song");
        File.WriteAllText(Path.Combine(pack.FullName, "config.toml"), "name='示例'\nversion='1'\nenabled=true\ninclude=['.']\n");
        var path = Path.Combine(pack.FullName, "rom", "mod_pv_db.txt");
        File.WriteAllText(path, $"pv_{pv}.song_name=曲目 {pv}\npv_{pv}.song_file_name=rom/sound/song/pv_{pv}.ogg\n" +
            $"pv_{pv}.difficulty.hard.0.script_file_name=rom/script/pv_{pv}_hard.dsc\npv_{pv}.sabi.start_time=8\n");
        File.WriteAllBytes(Path.Combine(scripts.FullName, $"pv_{pv}_hard.dsc"), [0x21, 0x09, 0x05, 0x14, 0, 0, 0, 0]);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "calibration.ogg"), Path.Combine(sounds.FullName, $"pv_{pv}.ogg"));
        return path;
    }

    private sealed class BatchSites : HttpMessageHandler
    {
        private int requests;
        internal int Calls => Volatile.Read(ref requests);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1)
                await Task.Delay(Timeout.Infinite, token);
            if (count == 2)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (count == 4)
            {
                Assert.EndsWith("_csvRowIds=40", request.RequestUri!.Query);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        [{"_idRow":40,"_sName":"待关联晨光","_sVersion":"1","_tsDateAdded":100,"_tsDateUpdated":100,
                          "_aGame":{"_idRow":16522},"_aRootCategory":{"_idRow":17345}}]
                        """)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    [{"_idRow":39,"_sName":"示例","_sVersion":"1","_tsDateAdded":100,"_tsDateUpdated":100,
                      "_aGame":{"_idRow":16522},"_aRootCategory":{"_idRow":17345}}]
                    """)
            };
        }
    }
}
