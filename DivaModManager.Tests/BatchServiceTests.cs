using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class BatchServiceTests
{
    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
    };

    private static HttpClient Catalog(Func<Uri, HttpResponseMessage> reply) =>
        new(new PackDownloadTests.Handler(reply));

    private static object Banana(int id, string version = "2", bool drive = false) => new
    {
        _idRow = id, _sName = "Example", _sVersion = version, _tsDateAdded = 100, _tsDateUpdated = 200,
        _aGame = new { _idRow = 16522 }, _aRootCategory = new { _idRow = 17345 },
        _sDescription = drive ? "https://drive.google.com/file/d/fakeExample/view" : "",
        _aFiles = new[] { new { _idRow = 100 + id, _sFile = drive ? "Readme.zip" : "Example.zip",
            _nFilesize = drive ? 128 : (int?)null } }
    };

    private static object Diva(int id, string? version = "2", string name = "Example.zip") => new
    {
        id, version, name = "Example", time = "2026-11-22T00:00:00Z", post_type = "Song",
        files = new[] { $"https://divamodarchive.com/api/v1/posts/{id}/download/0" },
        file_names = new[] { name }
    };

    private static string Install(PackWorkspace temp, string folder, int id, params int[] ids)
    {
        var root = temp.CreatePack("Mods/" + folder, "1", ids);
        if (id != 0)
            File.WriteAllBytes(Path.Combine(root, "mod.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                homepage = PackPage.Url(id), cat = id > 0 ? "Custom Song" : "Song"
            }));
        return root;
    }

    private static byte[] Package(PackWorkspace temp, int pv, int extra = 0, string version = "2", string? code = null)
    {
        var name = Guid.NewGuid().ToString("N");
        var root = temp.CreatePack(name, version, extra == 0 ? [pv] : [pv, extra]);
        if (code != null)
            File.WriteAllText(Path.Combine(root, code), "fixture");
        var path = root + ".zip";
        ZipFile.CreateFromDirectory(root, path, CompressionLevel.NoCompression, true);
        return File.ReadAllBytes(path);
    }

    private static SongPackSession Session(PackWorkspace temp, HttpClient catalogs, SongPackStore? store = null) =>
        new(temp.Mods, store ?? new SongPackStore(temp.Mods, temp.Root), new SongPackClient(catalogs), new DivaPackClient(catalogs));

    [Fact]
    public async Task SnapshotRunsInOrderExactlyOnceKeepsCompletedWorkAndStopsTheRemainder()
    {
        using var source = new CancellationTokenSource();
        var selected = new List<string> { "A", "a", ".", "..", @"..\outside", "B", "C", "D" };
        var started = new List<string>();
        var result = await BatchQueue.RunAsync(selected, async (name, token) =>
        {
            started.Add(name);
            await Task.Yield();
            if (name == "A")
            {
                selected.Clear();
                selected.Add("a different folder");
                throw new IOException("file in use");
            }
            if (name == "B")
                return BatchResult.Done("完成");
            source.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        }, null, source.Token);
        Assert.Equal(new[] { "A", "B", "C" }, started);
        Assert.Equal(BatchState.Failed, result["a"].State);
        Assert.True(result["B"].Changed);
        Assert.Equal(BatchState.Cancelled, result["C"].State);
        Assert.Equal(BatchState.Cancelled, result["D"].State);
        Assert.Equal(4, result.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" ")]
    [InlineData("bad.")]
    [InlineData(@"C:\Mods\Pack")]
    [InlineData(@"pack\sub")]
    [InlineData("pack:1")]
    [InlineData("dir/pack")]
    public void InvalidSelectionsNeverExpandToTheWholeDirectory(string? invalid) =>
        Assert.Empty(BatchQueue.Snapshot([invalid!]));

    [Fact]
    public async Task MixedSitesAreScopedAndPreserveExistingOrderFlagsAndDiscoveryWatermarks()
    {
        using var temp = new PackWorkspace();
        var first = Install(temp, "甲", 11, 95021);
        var second = Install(temp, "乙", -12, 95022);
        var hidden = Install(temp, "筛除项", 13, 95023);
        var ignored = Install(temp, "已忽略", 14, 95024);
        var manual = Install(temp, "未关联", 0, 95025);
        var firstConfig = Path.Combine(first, "config.toml");
        File.WriteAllText(firstConfig, File.ReadAllText(firstConfig).Replace("enabled = true", "enabled = false"));
        var loader = Path.Combine(temp.Root, "config.toml");
        const string order = "mods = 'Mods'\npriority = ['乙','甲'] # 用户设置\n";
        File.WriteAllText(loader, order);
        var one = Package(temp, 95021, 95026);
        var two = Package(temp, 95022, 95027);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(new PackPreferences().Change([14], p => p with { Ignored = true }));
        var start = DateTimeOffset.FromUnixTimeSeconds(101);
        store.Save(new PackCatalog { LastDivaId = 8, LastRefresh = start, LastDivaRefresh = start });
        using var network = Catalog(uri =>
        {
            if (uri.Host == "divamodarchive.com")
            {
                Assert.EndsWith("/posts/12", uri.AbsolutePath);
                return Json(Diva(12));
            }
            Assert.EndsWith("_csvRowIds=11", uri.Query);
            return Json(new[] { Banana(13), Banana(11), Banana(14) });
        });
        var session = Session(temp, network, store);
        int downloads = 0;
        var service = new BatchService(session, false, () => PackDownloadTests.Client(uri =>
        {
            downloads++;
            return uri.AbsolutePath switch
            {
                "/dl/111" => PackDownloadTests.Content(one, "Example.zip"),
                "/api/v1/posts/12/download/0" => PackDownloadTests.Content(two, "Example.zip"),
                _ => throw new InvalidOperationException("Unexpected download")
            };
        }));
        string[] chosen = ["乙", "甲", "已忽略", "未关联", "甲"];
        var results = await service.ExecuteAsync(chosen, false, null, null, default);
        foreach (var target in new[] { "甲", "乙" })
        {
            var item = results[target];
            Assert.True(item.State == BatchState.Succeeded, item.Message);
            Assert.Equal("1", LocalSongPack.Read(item.Backup).Version);
            Assert.Equal("2", LocalSongPack.Read(Path.Combine(temp.Mods, target)).Version);
        }
        Assert.False(new ModConfiguration(firstConfig).Enabled);
        Assert.True(new ModConfiguration(Path.Combine(second, "config.toml")).Enabled);
        Assert.Equal(order, File.ReadAllText(loader));
        Assert.Equal(2, downloads);
        Assert.Equal(4, results.Count);
        Assert.Equal(BatchState.Skipped, results["已忽略"].State);
        Assert.Equal(BatchState.NeedsReview, results["未关联"].State);
        Assert.All(new[] { hidden, ignored, manual }, folder => Assert.Equal("1", LocalSongPack.Read(folder).Version));
        Assert.Equal(8, session.Catalog.LastDivaId);
        Assert.Equal(start, session.Catalog.LastRefresh);
        Assert.Equal(start, session.Catalog.LastDivaRefresh);
        Assert.False(session.Catalog.Releases.ContainsKey(13));
        Assert.Empty(store.ReadPreferences().Get(13).History);
        Assert.Equal(results["乙"].Backup, Assert.Single(store.ReadPreferences().Get(-12).History).Backup);
        Assert.All(session.Rows.Where(row => row.Id is 11 or -12), row => Assert.False(row.UpdateAvailable));
        var again = await service.ExecuteAsync(["乙", "甲"], false, null, null, default);
        Assert.All(again.Values, item => Assert.Equal(BatchState.Skipped, item.State));
        Assert.Equal(2, downloads);
    }

    [Theory]
    [InlineData("decline", (int)BatchState.NeedsReview)]
    [InlineData("missing-confirmation", (int)BatchState.NeedsReview)]
    [InlineData("renamed", (int)BatchState.NeedsReview)]
    [InlineData("accepted", (int)BatchState.Succeeded)]
    [InlineData("cancelled", (int)BatchState.Cancelled)]
    public async Task DriveRequiresTheConfirmedFileAndNeverAppliesAnUnfinishedDownload(string scenario, int expected)
    {
        using var temp = new PackWorkspace();
        var root = Install(temp, "包", 5, 95170);
        var before = RepairTarget.Capture(temp.Mods, root, default);
        var zip = Package(temp, 95170, 95171);
        using var metadata = Catalog(_ => Json(new[] { Banana(5, drive: true) }));
        var session = Session(temp, metadata);
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        var service = new BatchService(session, true, () => PackDownloadTests.Client(uri =>
        {
            Assert.Contains("fakeExample", uri.Query);
            return uri.Query.Contains("confirm=t")
                ? PackDownloadTests.Content(zip, scenario == "renamed" ? "Other.zip" : "Example.zip")
                : PackDownloadTests.Html("""
                    <span class="uc-name-size">Example.zip (2G)</span>
                    <form action="https://drive.usercontent.google.com/download" id="download-form" method="get">
                    <input type="hidden" name="id" value="fakeExample">
                    <input type="hidden" name="export" value="download">
                    <input type="hidden" name="confirm" value="t"></form>
                    """);
        }), scenario == "missing-confirmation" ? null : label =>
        {
            calls++;
            Assert.Contains("Example.zip", label);
            if (scenario == "cancelled")
                cancellation.Cancel();
            return Task.FromResult(scenario != "decline");
        });
        var result = (await service.ExecuteAsync(["包"], false, null, null, cancellation.Token))["包"];
        Assert.True((int)result.State == expected, result.Message);
        Assert.Equal(scenario != "missing-confirmation" ? 1 : 0, calls);
        Assert.Equal(scenario == "accepted", result.Changed);
        if (result.Changed)
            Assert.Contains("Google Drive", Assert.Single(session.Preferences.Get(5).History).Source);
        else
        {
            before.Verify(default);
            Assert.Empty(session.Preferences.Get(5).History);
        }
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root, ".dmm-*"));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("script")]
    [InlineData("installed script")]
    [InlineData("installed plugin")]
    [InlineData("wrong version")]
    [InlineData("uncertain local")]
    [InlineData("same version")]
    [InlineData("pending")]
    [InlineData("ambiguous")]
    public async Task UncertainChangesStayForManualReviewAndOtherRowsContinue(string scenario)
    {
        using var temp = new PackWorkspace();
        var root = Install(temp, "需核对", 1, 96200, 96201);
        var destination = Install(temp, "正常", 2, 96203);
        var updated = Package(temp, 96203, 96204);
        if (scenario == "installed script")
            File.WriteAllText(Path.Combine(root, "example.lua"), "fixture");
        if (scenario == "installed plugin")
            File.AppendAllText(Path.Combine(root, "config.toml"), "\ndll=['plugin.dll']\n");
        if (scenario == "uncertain local")
            File.WriteAllText(Path.Combine(root, "config.toml"), "name='Example'\ninclude=['.']\n");
        if (scenario == "same version")
            File.WriteAllText(Path.Combine(root, "mod.json"),
                "{\"homepage\":\"https://gamebanana.com/mods/1\",\"lastupdate\":\"1970-01-01T00:01:40Z\"}");
        if (scenario == "ambiguous")
            Install(temp, "同页副本", 1, 96400);
        var before = RepairTarget.Capture(temp.Mods, root, default);
        var risky = Package(temp, 96200, scenario == "removed" ? 0 : 96201,
            scenario == "wrong version" ? "3" : "2", scenario == "script" ? "example.lua" : null);
        using var metadata = Catalog(_ => Json(new[] { Banana(1, scenario == "same version" ? "1" : "2"), Banana(2) }));
        var session = Session(temp, metadata);
        if (scenario == "pending")
            session.Change(1, p => p.Queue(new SongPackRelease { Id = 1, Version = "1", Updated = 40 }, "link"));
        var service = new BatchService(session, true, () => PackDownloadTests.Client(uri =>
            PackDownloadTests.Content(uri.AbsolutePath.EndsWith("/101") ? risky : updated, "Example.zip")));
        var results = await service.ExecuteAsync(["需核对", "正常"], false, null, null, default);
        Assert.True(results["需核对"].State == BatchState.NeedsReview, results["需核对"].Message);
        Assert.True(results["正常"].Changed, results["正常"].Message);
        before.Verify(default);
        Assert.Empty(session.Preferences.Get(1).History);
        Assert.Equal("2", LocalSongPack.Read(destination).Version);
    }

    [Fact]
    public async Task AnInterruptedTransferCanBeRetriedWithoutRedownloadingSuccessfulRows()
    {
        using var temp = new PackWorkspace();
        var first = Install(temp, "网络中断", 11, 95900);
        var second = Install(temp, "无需重试", 12, 95901);
        var one = Package(temp, 95900);
        var two = Package(temp, 95901);
        int calls = 0, other = 0;
        using var metadata = Catalog(_ => Json(new[] { Banana(11), Banana(12) }));
        var session = Session(temp, metadata);
        var service = new BatchService(session, true, () => PackDownloadTests.Client(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/111"))
            {
                if (++calls == 1)
                    throw new HttpRequestException("do not expose server error");
                if (calls == 2)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return PackDownloadTests.Content(one, "Example.zip");
            }
            other++;
            return PackDownloadTests.Content(two, "Example.zip");
        }));
        var result = await service.ExecuteAsync(["网络中断", "无需重试"], false, null, null, default);
        Assert.True(result["无需重试"].Changed);
        Assert.Equal("2", LocalSongPack.Read(second).Version);
        for (var i = 0; i < 2; i++)
        {
            var error = result["网络中断"];
            Assert.Equal(BatchState.Failed, error.State);
            Assert.False(error.Changed);
            Assert.DoesNotContain("server error", error.Message);
            Assert.Equal("1", LocalSongPack.Read(first).Version);
            result = await service.ExecuteAsync(result.Where(p => p.Value.State == BatchState.Failed).Select(p => p.Key),
                false, null, null, default);
        }
        Assert.True(result["网络中断"].Changed);
        Assert.Equal("2", LocalSongPack.Read(first).Version);
        Assert.Equal(3, calls);
        Assert.Equal(1, other);
    }

    [Fact]
    public async Task AnUnavailableChunkDoesNotMarkItDeletedOrBlockOtherChecks()
    {
        var calls = 0;
        using var http = Catalog(_ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Json(new[] { Banana(51) }));
        var result = await new SongPackClient(http).FetchTrackedAsync(Enumerable.Range(1, 51).ToArray(),
            null, default, continueAfterError: true);
        Assert.Equal(2, calls);
        Assert.Equal(51, Assert.Single(result.Releases).Id);
        Assert.Empty(result.Missing);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task OfflineSourceCannotUseAStaleCachedUrlAndDoesNotBlockTheOtherSite()
    {
        using var temp = new PackWorkspace();
        var offline = Install(temp, "甲", 70, 95306);
        var current = Install(temp, "乙", -40, 95307);
        var zip = Package(temp, 95307, 95308);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(new PackCatalog
        {
            Releases = new()
            {
                [70] = SongPackClient.Parse(JsonSerializer.SerializeToElement(Banana(70)))
            }
        });
        using var network = Catalog(uri => uri.Host == "gamebanana.com"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(Diva(40)));
        var session = Session(temp, network, store);
        var sites = new List<string>();
        var service = new BatchService(session, true, () => PackDownloadTests.Client(uri =>
        {
            sites.Add(uri.Host);
            return PackDownloadTests.Content(zip, "Example.zip");
        }));
        var result = await service.ExecuteAsync(["甲", "乙"], false, null, null, default);
        Assert.Equal(new[] { "divamodarchive.com" }, sites);
        Assert.Equal(BatchState.Failed, result["甲"].State);
        Assert.True(result["乙"].Changed, result["乙"].Message);
        Assert.Equal("1", LocalSongPack.Read(offline).Version);
        Assert.Equal("2", LocalSongPack.Read(current).Version);
        Assert.True(session.Catalog.Releases.ContainsKey(70));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachRepairStepHasItsOwnUndoAndProtectsSubsequentEdits(bool missingAudio)
    {
        using var temp = new PackWorkspace();
        var root = Install(temp, "示例", 0, 97309);
        var db = Path.Combine(root, "rom", "mod_pv_db.txt");
        var missing = missingAudio ? Path.Combine(root, "rom", "sound", "song", "pv_97309.ogg") :
            Path.Combine(root, "rom", "script", "pv_97309_hard.dsc");
        temp.CreatePack(".DivaModManager-Backups/SongPacks/20261224/示例", "1", 97309);
        File.AppendAllText(db, "pv_97309.sabi.start_time=8\n");
        File.Delete(missing);
        var before = RepairTarget.Capture(temp.Mods, root, default);
        var original = File.ReadAllBytes(db);
        using var offline = Catalog(_ => throw new InvalidOperationException("No linked releases"));
        var service = new BatchService(Session(temp, offline), true);
        var action = (await service.ExecuteAsync(["示例"], true, null, null, default))["示例"];
        Assert.True(action.Changed && action.PriorBackup != null, action.Message);
        Assert.True(File.Exists(missing));
        Assert.Contains("sabi.start_time=0", File.ReadAllText(db));
        var journal = UI.BatchWindow.BackupDirectory(temp.Mods, action.PriorBackup);
        Assert.True(File.Exists(Path.Combine(journal, "repair.json")));
        var edit = Path.Combine(root, "later.txt");
        File.WriteAllText(edit, "user data");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.UndoAsync("示例", action, default));
        Assert.Equal("user data", File.ReadAllText(edit));
        Assert.Contains("sabi.start_time=0", File.ReadAllText(db));
        File.Delete(edit);
        var remaining = await service.UndoAsync("示例", action, default);
        Assert.True(remaining.Changed);
        Assert.Equal(action.PriorBackup, remaining.Backup);
        Assert.Null(remaining.PriorBackup);
        Assert.True(File.Exists(missing));
        Assert.Equal(original, File.ReadAllBytes(db));
        var undone = await service.UndoAsync("示例", remaining, default);
        Assert.False(undone.Changed);
        Assert.False(File.Exists(missing));
        before.Verify(default);
    }

    [Fact]
    public async Task LocalRepairIsLimitedToSelectedFoldersRechecksAudioAndLeavesTrackingDisabled()
    {
        using var temp = new PackWorkspace();
        var a = Install(temp, "A", 0, 97300);
        var b = Install(temp, "B", 0, 97301);
        var c = Install(temp, "C", 0, 97302);
        var old = new Dictionary<string, RepairTarget>();
        var pv = 97300;
        foreach (var dir in new[] { a, b, c })
        {
            File.AppendAllText(Path.Combine(dir, "rom", "mod_pv_db.txt"), $"pv_{pv++}.sabi.start_time=8\n");
            old[dir] = RepairTarget.Capture(temp.Mods, dir, default);
        }
        using var network = Catalog(_ => throw new InvalidOperationException("No linked releases"));
        var store = new SongPackStore(temp.Mods, temp.Root);
        var session = Session(temp, network, store);
        var service = new BatchService(session, false, () => throw new InvalidOperationException("No downloads"));
        var results = await service.ExecuteAsync(["C", "A"], true, null, null, default);
        Assert.Equal(2, results.Count);
        foreach (var dir in new[] { a, c })
        {
            var item = results[Path.GetFileName(dir)];
            Assert.True(item.Changed, item.Message);
            Assert.Equal(BatchState.Succeeded, item.State);
            Assert.Contains("复查 1 首", item.Message);
            Assert.Contains("sabi.start_time=0", File.ReadAllText(Path.Combine(dir, "rom", "mod_pv_db.txt")));
            var target = RepairTarget.Capture(temp.Mods, dir, default);
            Assert.Equal(item.Backup, RepairJournal.Latest(target).Backup);
            await Assert.ThrowsAsync<InvalidDataException>(() => service.UndoAsync("B", item, default));
            var undone = await service.UndoAsync(Path.GetFileName(dir), item, default);
            Assert.False(undone.Changed);
            Assert.Equal(BatchState.Reverted, undone.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UndoAsync(Path.GetFileName(dir), undone, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => service.UndoAsync(Path.GetFileName(dir), item, default));
            Assert.Contains("sabi.start_time=8", File.ReadAllText(Path.Combine(dir, "rom", "mod_pv_db.txt")));
        }
        old[b].Verify(default);
        Assert.False(store.IsEnabled);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task DatedDivaPacksNeedBothAnInstalledReceiptAndAnActualFileChange(
        bool withReceipt, bool newFile, bool shouldInstall)
    {
        using var temp = new PackWorkspace();
        Install(temp, "包", -123, 98567);
        var archive = Package(temp, 98567, 98568);
        using var catalog = Catalog(_ => Json(Diva(123, null, newFile ? "Example.zip" : "Old.zip")));
        var session = Session(temp, catalog);
        var old = DivaPackClient.Parse(JsonSerializer.SerializeToElement(Diva(123, null, "Old.zip"))) with { Updated = 20 };
        if (withReceipt)
            session.Change(-123, p => p.Record(new InstalledPack("包", "1", PackRevision.From(old),
                "Diva 云盘  ·  Old.zip", DateTimeOffset.FromUnixTimeSeconds(30), null)));
        var service = new BatchService(session, true, () => PackDownloadTests.Client(_ =>
            PackDownloadTests.Content(archive, "Example.zip")));
        var item = (await service.ExecuteAsync(["包"], false, null, null, default))["包"];
        Assert.True(item.Changed == shouldInstall, item.Message);
    }

    [Fact]
    public async Task DirectoryChangedDuringDownloadIsNotReplaced()
    {
        using var temp = new PackWorkspace();
        var dir = Install(temp, "Item", 42, 98676);
        var archive = Package(temp, 98676, 98677);
        using var catalog = Catalog(_ => Json(new[] { Banana(42) }));
        var session = Session(temp, catalog);
        var service = new BatchService(session, true, () => PackDownloadTests.Client(_ =>
        {
            File.WriteAllText(Path.Combine(dir, "new.txt"), "new content");
            return PackDownloadTests.Content(archive, "Example.zip");
        }));
        var result = (await service.ExecuteAsync(["Item"], false, null, null, default))["Item"];
        Assert.False(result.Changed);
        Assert.Equal("1", LocalSongPack.Read(dir).Version);
        Assert.Equal("new content", File.ReadAllText(Path.Combine(dir, "new.txt")));
        Assert.Empty(session.Preferences.Get(42).History);
    }
}
