using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DivaModManager.Batch;
using Xunit;
using Update = System.Func<System.IProgress<string>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<DivaModManager.Batch.BatchResult>>;

namespace DivaModManager.Tests;

public sealed class ModBatchUpdateTests
{
    private const string Config = "name='Example'\nversion='1.10'\nenabled=true\ninclude=['.']\noption='default'\n";
    private const string Drive = "https://drive.google.com/file/d/drive-example/view";
    private const string Payload = "rom/assets/example.bin";

    private sealed class Server(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = reply(request.RequestUri!);
            result.RequestMessage = request;
            return Task.FromResult(result);
        }
    }

    private sealed class Report(Action<string> action) : IProgress<string>
    {
        void IProgress<string>.Report(string value) => action(value);
    }

    // Both provider pages and every transfer use in-memory handlers. The mod
    // contains dummy texture data and a small TOML file, never actual game files.
    private sealed class Scenario : IDisposable
    {
        internal PackWorkspace Temp { get; } = new();
        internal ConcurrentBag<Uri> Pages { get; } = [];
        internal ConcurrentBag<Uri> Transfers { get; } = [];
        internal List<string> Status { get; } = [];
        internal JsonObject Banana { get; } = JsonNode.Parse("""
            {
              "_idRow":42,"_sName":"Example","_aGame":{"_idRow":16522},
              "_sProfileUrl":"https://gamebanana.com/mods/42",
              "_bHasUpdates":true,"_tsDateUpdated":1704153600,
              "_aLatestUpdates":[{"_tsDateAdded":1704153600,"_sVersion":"v1.10"}],
              "_aFiles":[{"_idRow":6,"_sDownloadUrl":"https://gamebanana.com/dl/6",
                  "_sFile":"Example.zip","_tsDateAdded":1704150000}]
            }
            """)!.AsObject();
        internal JsonObject FileRow => Banana["_aFiles"]![0]!.AsObject();
        internal JsonObject Notice => Banana["_aLatestUpdates"]![0]!.AsObject();
        internal JsonObject Diva { get; } = JsonNode.Parse("""
            {"id":77,"name":"Example","time":"2024-01-02T00:00:00Z","post_type":"Module",
             "files":["https://divamodarchive.com/api/v1/posts/77/download/0"],"file_names":["Example.zip"]}
            """)!.AsObject();
        internal byte[] Data { get; set; }
        internal Func<Uri, HttpResponseMessage>? Intercept { get; set; }
        private readonly HttpClient metadata;
        private readonly ModTransferCatalog catalog;

        internal Scenario()
        {
            Data = Zip(("Example/config.toml", Config), ("Example/" + Payload, "new"));
            metadata = new HttpClient(new Server(uri =>
            {
                Pages.Add(uri);
                var json = uri.AbsolutePath switch
                {
                    "/apiv6/Mod/Multi" => "[" + Banana.ToJsonString() + "]",
                    "/api/v1/posts/77" => Diva.ToJsonString(),
                    _ => throw new InvalidOperationException("Unexpected lookup " + uri)
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }));
            catalog = new ModTransferCatalog(metadata, () => new Server(uri =>
            {
                Transfers.Add(uri);
                return Intercept?.Invoke(uri) ?? Response();
            }));
        }

        internal HttpResponseMessage Response(string name = "Example-1.10.zip")
        {
            var body = new ByteArrayContent(Data);
            body.Headers.ContentDisposition = new("attachment") { FileName = name };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        }

        internal byte[] Zip(params (string Name, string Data)[] files) =>
            File.ReadAllBytes(ModTransferInstallerTests.CreateZip(Temp, files));

        internal string Local(string name = "A", bool diva = false, Action<JsonObject>? edit = null)
        {
            var root = Directory.CreateDirectory(Path.Combine(Temp.Mods, name)).FullName;
            var json = JsonNode.Parse("""
                {"homepage":"https://gamebanana.com/mods/42","lastupdate":"2024-01-01T00:00:00",
                 "skippedupdate":"2023-11-28T01:02:03Z","custom":{"local":true},"submitter":"Original"}
                """)!.AsObject();
            if (diva)
            {
                json.Remove("homepage");
                json["id"] = 77;
            }
            edit?.Invoke(json);
            File.WriteAllText(Path.Combine(root, "mod.json"), json.ToJsonString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(root, "config.toml"),
                Config.Replace("1.10", "1.9").Replace("true", "false").Replace("default", "personal"));
            Directory.CreateDirectory(Path.Combine(root, "rom/assets"));
            File.WriteAllText(Path.Combine(root, Payload), "old");
            File.WriteAllText(Path.Combine(root, "preview.png"), "local preview");
            return root;
        }

        internal void UseDrive(string link = Drive)
        {
            Banana["_aFiles"] = new JsonArray();
            Banana["_aAlternateFileSources"] = new JsonArray(new JsonObject { ["url"] = link });
        }

        internal Task<IReadOnlyDictionary<string, Update>> Prepare(string[]? folders = null, int[]? tracked = null,
            Func<string, Task<bool>>? confirm = null, CancellationToken token = default) =>
            ModBatchUpdates.PrepareAsync(Temp.Mods, folders ?? ["A"], new HashSet<int>(tracked ?? []),
                new Report(Status.Add), token, catalog, confirm);

        internal async Task<BatchResult> Run(Func<string, Task<bool>>? confirm = null) =>
            await (await Prepare(confirm: confirm))["a"](new Report(Status.Add), default);

        internal void CheckUnchanged(string folder)
        {
            Assert.Equal("old", File.ReadAllText(Path.Combine(folder, Payload)));
            Assert.Contains("2024-01-01", File.ReadAllText(Path.Combine(folder, "mod.json")));
            Assert.False(Directory.Exists(Path.Combine(Temp.Root, ".DivaModManager-Backups")));
            Assert.Empty(Directory.GetFileSystemEntries(Temp.Root, ".dmm-*"));
        }

        public void Dispose()
        {
            metadata.Dispose();
            Temp.Dispose();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OneUnambiguousReleasePreservesTheUsersModAndBacksUpThePreviousFolder(bool diva, bool drive)
    {
        using var s = new Scenario();
        var root = s.Local(diva: diva);
        var previous = File.ReadAllBytes(Path.Combine(root, "mod.json"));
        if (drive && diva) s.Diva["files"]![0] = Drive;
        else if (drive) s.UseDrive();
        else if (!diva) s.FileRow["_nFilesize"] = s.Data.Length;
        var plan = await s.Prepare(["A", "a"]);
        Assert.Single(plan);
        Assert.Empty(s.Transfers);
        s.CheckUnchanged(root);
        var result = await plan["a"](new Report(s.Status.Add), default);
        Assert.Equal(BatchState.Succeeded, result.State);
        Assert.True(result.Changed);
        var backup = Assert.IsType<string>(result.Backup);
        Assert.StartsWith(Path.Combine(s.Temp.Root, ".DivaModManager-Backups", "Mods"), backup);
        Assert.Equal(previous, File.ReadAllBytes(Path.Combine(backup, "mod.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(backup, Payload)));
        Assert.Equal("new", File.ReadAllText(Path.Combine(root, Payload)));
        Assert.Equal("local preview", File.ReadAllText(Path.Combine(root, "preview.png")));
        var config = Path.Combine(root, "config.toml");
        Assert.False(new ModConfiguration(config).Enabled);
        Assert.Equal("1.10", new ModConfiguration(config).Version);
        Assert.Contains("personal", File.ReadAllText(config));
        var current = ModTransferMetadata.Read(File.ReadAllBytes(Path.Combine(root, "mod.json")));
        Assert.Equal(new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), current.lastupdate);
        Assert.Null(current.skippedupdate);
        Assert.Equal("Original", current.submitter);
        Assert.Contains("custom", File.ReadAllText(Path.Combine(root, "mod.json")));
        Assert.Equal(diva ? -77 : 42, ModTransferPage.From(current).PackKey);
        Assert.Contains(s.Status, line => line.Contains("备份", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(s.Temp.Root, ".dmm-*"));
        Assert.Equal(drive ? "drive.usercontent.google.com" : diva ? "divamodarchive.com" : "gamebanana.com",
            Assert.Single(s.Transfers).Host);
        Assert.Equal(BatchState.NeedsReview, (await plan["A"](new Report(_ => { }), default)).State);
        Assert.Single(s.Transfers);
    }

    [Fact]
    public async Task SelectedFoldersShareOneLookupAndDoNotContactUnselectedPages()
    {
        using var s = new Scenario();
        s.Local();
        s.Local("B", edit: json => json["skippedupdate"] = "2024-01-02T00:00:00Z");
        s.Local("C", edit: json => json["lastupdate"] = "2024-01-02T08:00:00+08:00");
        s.Local("Not selected", true);
        var plan = await s.Prepare(["A", "B", "C", "A", "unknown"]);
        Assert.Equal(4, plan.Count);
        Assert.Equal("/apiv6/Mod/Multi", Assert.Single(s.Pages).AbsolutePath);
        Assert.Equal(BatchState.Skipped, (await plan["b"](new Report(_ => { }), default)).State);
        Assert.Equal(BatchState.Skipped, (await plan["C"](new Report(_ => { }), default)).State);
        Assert.Equal(BatchState.NeedsReview, (await plan["unknown"](new Report(_ => { }), default)).State);
        Assert.Empty(s.Transfers);
    }

    [Fact]
    public async Task UnrelatedGameDoesNotBlockAnIndependentDivaUpdate()
    {
        using var s = new Scenario();
        var gb = s.Local();
        var diva = s.Local("Diva", true);
        s.Banana["_aGame"]!["_idRow"] = 1;
        var plan = await s.Prepare(["A", "Diva"]);
        Assert.Equal(2, s.Pages.Count);
        var bad = await plan["a"](new Report(_ => { }), default);
        Assert.Equal(BatchState.Failed, bad.State);
        Assert.False(bad.Changed);
        s.CheckUnchanged(gb);
        var good = await plan["DIVA"](new Report(_ => { }), default);
        Assert.Equal(BatchState.Succeeded, good.State);
        Assert.Equal("new", File.ReadAllText(Path.Combine(diva, Payload)));
        Assert.Equal("old", File.ReadAllText(Path.Combine(gb, Payload)));
        Assert.Equal("divamodarchive.com", Assert.Single(s.Transfers).Host);
    }

    [Fact]
    public async Task InvalidUnlinkedUnknownAndTrackedSelectionsGetLocalExplanationsOnly()
    {
        using var s = new Scenario();
        s.Local("Tracked");
        s.Local("Diva", true);
        s.Local("NoDate", edit: x => { x["homepage"] = "https://gamebanana.com/mods/3"; x.Remove("lastupdate"); });
        s.Local("Unlinked", edit: x => x.Remove("homepage"));
        s.Local("Mismatch", true, x => x["homepage"] = "https://divamodarchive.com/post/4");
        var bad = s.Local("Bad");
        File.WriteAllText(Path.Combine(bad, "mod.json"), "{");
        Directory.CreateDirectory(Path.Combine(s.Temp.Mods, "Bare"));
        var names = new[] { "Tracked", "Diva", "NoDate", "Unlinked", "Mismatch", "Bad", "Bare", "..", "../outside", "x:stream", "" };
        var plan = await s.Prepare(names, [42, -77]);
        Assert.Equal(names.Length, plan.Count);
        foreach (var run in plan.Values)
        {
            var result = await run(new Report(_ => { }), default);
            Assert.Equal(BatchState.NeedsReview, result.State);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
            Assert.False(result.Changed);
        }
        Assert.Empty(s.Pages);
        Assert.Empty(s.Transfers);
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("alternate-and-direct")]
    [InlineData("wrong-id")]
    [InlineData("exe")]
    [InlineData("patch")]
    [InlineData("old-file")]
    [InlineData("old-version")]
    [InlineData("file-version")]
    [InlineData("multi-volume")]
    [InlineData("unknown-version")]
    [InlineData("page-only")]
    [InlineData("future")]
    [InlineData("missing")]
    [InlineData("folder")]
    [InlineData("unsupported")]
    [InlineData("song")]
    [InlineData("local-plugin")]
    [InlineData("local-song")]
    [InlineData("local-no-version")]
    [InlineData("local-declares-plugin")]
    public async Task AmbiguousOrUnsafeUpdatesAreExplainedWithoutAnyDownload(string scenario)
    {
        using var s = new Scenario();
        var root = s.Local();
        var config = Path.Combine(root, "config.toml");
        switch (scenario)
        {
            case "multiple": s.Banana["_aFiles"]!.AsArray().Add(s.FileRow.DeepClone()); break;
            case "alternate-and-direct": s.Banana["_aAlternateFileSources"] = new JsonArray(new JsonObject { ["url"] = Drive }); break;
            case "wrong-id": s.FileRow["_idRow"] = 423; break;
            case "exe": s.FileRow["_bContainsExe"] = true; break;
            case "patch": s.FileRow["_sDescription"] = "incremental update"; break;
            case "old-file": s.FileRow["_tsDateAdded"] = 1600000000; break;
            case "old-version": s.Notice["_sVersion"] = "1.8"; break;
            case "file-version": s.FileRow["_sFile"] = "Example_v1.4.zip"; break;
            case "multi-volume": s.FileRow["_sFile"] = "Example.part02.rar"; break;
            case "unknown-version": s.Notice["_sVersion"] = "Release candidate"; break;
            case "page-only": s.Banana.Remove("_aLatestUpdates"); break;
            case "future": s.Notice["_tsDateAdded"] = 214748364000L; break;
            case "missing": s.Banana.Remove("_aFiles"); break;
            case "folder": s.UseDrive("https://drive.google.com/drive/folders/example"); break;
            case "unsupported": s.UseDrive("https://other.example.org/user.zip"); break;
            case "song": s.Banana["_aRootCategory"] = new JsonObject { ["_idRow"] = 17345 }; break;
            case "local-plugin": File.WriteAllText(Path.Combine(root, "plugin.dll"), "dummy"); break;
            case "local-song": File.WriteAllText(Path.Combine(root, "rom/mod_pv_db.txt"), "dummy"); break;
            case "local-no-version": File.WriteAllText(config, "name='Example'\n"); break;
            case "local-declares-plugin": File.AppendAllText(config, "dll=['hidden.bin']\n"); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        var result = await s.Run();
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Empty(s.Transfers);
        s.CheckUnchanged(root);
    }

    [Theory]
    [InlineData("script")]
    [InlineData("plugin")]
    [InlineData("declared-plugin")]
    [InlineData("nested")]
    [InlineData("different-name")]
    [InlineData("different-page")]
    [InlineData("missing-data")]
    [InlineData("missing-include")]
    [InlineData("empty-include")]
    [InlineData("unmounted")]
    [InlineData("same-version")]
    [InlineData("conflicting-version")]
    [InlineData("missing-version")]
    [InlineData("song")]
    [InlineData("size")]
    [InlineData("unsafe")]
    [InlineData("many")]
    public async Task DownloadedContentMustStillBeOneMatchingNewResourcePackage(string scenario)
    {
        using var s = new Scenario();
        var root = s.Local();
        var files = new List<(string, string)> { ("Example/config.toml", Config), ("Example/" + Payload, "new") };
        switch (scenario)
        {
            case "script": files.Add(("Example/tools/script.lua", "dummy")); break;
            case "plugin": files.Add(("Example/resource.DLL", "dummy")); break;
            case "declared-plugin": files[0] = ("Example/config.toml", Config + "dll=['rom/assets/example.bin']\n"); break;
            case "nested": files.Add(("Example/M/Config.toml", Config)); break;
            case "different-name": files[0] = ("Example/config.toml", Config.Replace("Example", "Other")); break;
            case "different-page": files.Add(("Example/mod.json", """{"id":77}""")); break;
            case "missing-data": files[1] = ("Example/README.md", "instructions"); break;
            case "missing-include": files[0] = ("Example/config.toml", Config.Replace("['.']", "['absent']")); break;
            case "empty-include": files[0] = ("Example/config.toml", Config.Replace("['.']", "[]")); break;
            case "unmounted":
                files[0] = ("Example/config.toml", Config.Replace("['.']", "['Assets']"));
                files.Add(("Example/Assets/readme.txt", "unrelated"));
                break;
            case "same-version": files[0] = ("Example/config.toml", Config.Replace("1.10", "1.9")); break;
            case "conflicting-version": files[0] = ("Example/config.toml", Config.Replace("1.10", "1.11")); break;
            case "missing-version": files[0] = ("Example/config.toml", "name='Example'\n"); break;
            case "song": files.Add(("Example/rom/nc_db.toml", "dummy")); break;
            case "size": s.FileRow["_nFilesize"] = 987654; break;
            case "unsafe": files.Add(("../escape.dat", "dummy")); break;
            case "many": files.Add(("Sibling/config.toml", Config)); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        s.Data = s.Zip(files.ToArray());
        var result = await s.Run();
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Single(s.Transfers);
        Assert.False(result.Changed);
        Assert.Null(result.Backup);
        s.CheckUnchanged(root);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DriveScanWarningRequiresAnExplicitBatchConfirmation(bool? accept)
    {
        using var s = new Scenario();
        var root = s.Local();
        s.UseDrive();
        s.Intercept = url => url.Query.Contains("confirm=", StringComparison.Ordinal) ? s.Response() :
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <span class="uc-name-size">Example-1.10.zip (500 MB)</span>
                    <form id="download-form" action="https://drive.usercontent.google.com/download">
                      <input type="hidden" name="id" value="drive-example">
                      <input type="hidden" name="export" value="download">
                      <input type="hidden" name="confirm" value="confirmed">
                    </form>
                    """, Encoding.UTF8, "text/html")
            };

        var calls = 0;
        var result = await s.Run(!accept.HasValue ? null : label =>
        {
            calls++;
            Assert.Contains("Example-1.10.zip", label);
            return Task.FromResult(accept == true);
        });
        Assert.Equal(accept.HasValue ? 1 : 0, calls);
        Assert.Equal(accept == true ? 2 : 1, s.Transfers.Count);
        Assert.Equal(accept == true ? BatchState.Succeeded : BatchState.NeedsReview, result.State);
        if (accept != true) s.CheckUnchanged(root);
    }

    [Theory]
    [InlineData("正在下载")]
    [InlineData("正在解压")]
    [InlineData("正在备份")]
    public async Task CancellingBeforeACommitNeverChangesTheFolderOrReceipt(string step)
    {
        using var s = new Scenario();
        var root = s.Local();
        var plan = await s.Prepare();
        using var cancellation = new CancellationTokenSource();
        var progress = new Report(text =>
        {
            if (text.StartsWith(step, StringComparison.Ordinal))
                cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan["A"](progress, cancellation.Token));
        s.CheckUnchanged(root);
    }

    [Fact]
    public async Task PreCancelledChecksAndExplanationsRespectTheirOwnToken()
    {
        using var s = new Scenario();
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Prepare(token: cancelled));
        var plan = await s.Prepare();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan["A"](new Report(_ => { }), cancelled));
        Assert.Empty(s.Pages);
        Assert.Empty(s.Transfers);
    }

    [Theory]
    [InlineData("Example_v1.1.zip")]
    [InlineData("optional.zip")]
    [InlineData("Example.part01.7z")]
    public async Task ResponseFileNameIsCheckedBeforeInstalling(string actual)
    {
        using var s = new Scenario();
        var root = s.Local();
        s.Intercept = _ => s.Response(actual);
        var result = await s.Run();
        Assert.Equal(BatchState.NeedsReview, result.State);
        s.CheckUnchanged(root);
    }

    [Fact]
    public async Task ANewLocalFileDuringDownloadPreventsTheSwap()
    {
        using var s = new Scenario();
        var root = s.Local();
        var path = Path.Combine(root, "new-file.bin");
        s.Intercept = _ =>
        {
            File.WriteAllText(path, "local");
            return s.Response();
        };
        var result = await s.Run();
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Equal("local", File.ReadAllText(path));
        s.CheckUnchanged(root);
    }

    [Fact]
    public async Task ABlockedFinalGuardReleasesTheCommitLockAndLeavesOriginalFilesUntouched()
    {
        using var s = new Scenario();
        var root = s.Local();
        var local = ModUpdater.ReadCandidate(root);
        var stamp = new ModConfiguration(Path.Combine(root, "config.toml")).ContentStamp;
        var zip = ModTransferInstallerTests.CreateZip(s.Temp, ("Example/config.toml", Config), ("Example/" + Payload, "new"));
        var blocked = false;
        using (var stage = ModTransferInstaller.Prepare([zip], s.Temp.Mods, null, default))
        {
            Assert.Throws<IOException>(() => stage.ReplaceChecked(root, local.Original, local.Metadata, stamp, default, () =>
            {
                Assert.True(ModTransferInstaller.CommitGate.IsHeldByCurrentThread);
                blocked = true;
                throw new IOException("模拟游戏已启动。");
            }));
        }
        Assert.True(blocked);
        Assert.False(ModTransferInstaller.CommitGate.IsHeldByCurrentThread);
        var installed = await Task.Run(() => ModTransferInstaller.Install([zip], s.Temp.Mods))
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Assert.Single(installed), Payload)));
        s.CheckUnchanged(root);
    }

    [Theory]
    [InlineData("config.toml")]
    [InlineData("mod.json")]
    public async Task AConcurrentEditDuringDownloadCannotBeSilentlyOverwritten(string name)
    {
        using var s = new Scenario();
        var root = s.Local();
        var path = Path.Combine(root, name);
        var before = File.ReadAllText(path);
        s.Intercept = _ =>
        {
            File.AppendAllText(path, "  ");
            return s.Response();
        };
        await Assert.ThrowsAsync<IOException>(() => s.Run());
        Assert.Equal(before + "  ", File.ReadAllText(path));
        s.CheckUnchanged(root);
    }
}
