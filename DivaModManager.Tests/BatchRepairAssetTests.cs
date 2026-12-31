using System.IO.Compression;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using Xunit;

namespace DivaModManager.Tests;

public sealed class BatchRepairAssetTests
{
    private const int Pv = 96500;
    private const string Drive = "https://drive.google.com/file/d/mockExample/view";
    private const string Warning =
        "<span class='uc-name-size'>Example.zip (2G)</span>" +
        "<form action='https://drive.usercontent.google.com/download' id='download-form' method='get'>" +
        "<input type='hidden' name='id' value='mockExample'><input type='hidden' name='export' value='download'>" +
        "<input type='hidden' name='confirm' value='t'></form>";

    private static string Chart(string root) => Path.Combine(root, "rom", "script", $"pv_{Pv}_hard.dsc");
    private static string Audio(string root) => Path.Combine(root, "rom", "sound", "song", $"pv_{Pv}.ogg");
    private static string Cover(string root) => Path.Combine(root, "rom", "2d", $"spr_sel_pv{Pv}.farc");
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Config(string root) => Path.Combine(root, "config.toml");
    private static string Info(string root) => Path.Combine(root, "mod.json");
    private static string Installed(PackWorkspace tmp, params int[] more)
    {
        var root = tmp.CreatePack(Path.Combine("Mods", "Installed"), "1.0", new[] { Pv }.Concat(more).ToArray());
        File.WriteAllText(Info(root), "{\"homepage\":\"https://gamebanana.com/mods/68000\"}");
        return root;
    }

    private static string Backup(PackWorkspace tmp, string version = "v1.0") =>
        tmp.CreatePack(Path.Combine(".DivaModManager-Backups", "SongPacks", "20261224", "Installed"), version, Pv);

    private static LibraryPack Scan(PackWorkspace tmp) => Assert.Single(SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true).Packs);

    private static SongPackRow Online(string root, string version = "1.0", bool ignored = false, bool multiple = false)
    {
        var release = new SongPackRelease
        {
            Id = 68000, Title = "Example", Version = version, Updated = 1790900000,
            Sources = new[] { new PackSource("Full", Drive) }
        };
        var local = LocalSongPack.Read(root);
        return new SongPackRow(release.Id, release, new PackPreference { Ignored = ignored },
            multiple ? new[] { local, local with { Folder = "Other" } } : new[] { local }, 0, false);
    }

    private static PackDownloadClient NoNetwork() => throw new Xunit.Sdk.XunitException("Unexpected online lookup.");
    private static RepairTarget Target(PackWorkspace tmp, string root) => RepairTarget.Capture(tmp.Mods, root, default);

    private static byte[] Zip(string source)
    {
        using var stream = new MemoryStream();
        ZipFile.CreateFromDirectory(source, stream, CompressionLevel.NoCompression, true);
        return stream.ToArray();
    }

    [Fact]
    public async Task UsesSameVersionLocalBackupBeforeNetworkAndCanUndoBothRepairs()
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        var source = Backup(tmp);
        File.AppendAllText(Db(root), $"pv_{Pv}.song_name_en=Local name\n");
        File.AppendAllText(Config(root), "# my local options\n");
        var db = File.ReadAllBytes(Db(root));
        var config = File.ReadAllBytes(Config(root));
        var info = File.ReadAllBytes(Info(root));
        var bad = File.ReadAllBytes(Audio(root));
        bad[^2] ^= 2;
        File.WriteAllBytes(Audio(root), bad);
        File.Delete(Chart(root));

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), Online(root), NoNetwork, null!, default);

        Assert.Equal(BatchState.Succeeded, result.State);
        Assert.True(result.Changed);
        Assert.Contains("本地备份", result.Message);
        Assert.Equal(File.ReadAllBytes(Chart(source)), File.ReadAllBytes(Chart(root)));
        Assert.Equal(File.ReadAllBytes(Audio(source)), File.ReadAllBytes(Audio(root)));
        Assert.Equal(bad, File.ReadAllBytes(Audio(result.Backup!)));
        Assert.Equal(config, File.ReadAllBytes(Config(root)));
        Assert.Equal(db, File.ReadAllBytes(Db(root)));
        Assert.Equal(info, File.ReadAllBytes(Info(root)));
        var target = Target(tmp, root);
        var journal = RepairJournal.Latest(target);
        Assert.NotNull(journal);
        Assert.False(journal.Record.Whole);
        Assert.Equal(2, journal.Record.Files.Length);
        Assert.True((await new SongEditService().UndoRepairAsync(target, journal, default)).Success);
        Assert.Equal(bad, File.ReadAllBytes(Audio(root)));
        Assert.False(File.Exists(Chart(root)));
    }

    [Fact]
    public async Task AVerifiedLocalArchiveCanFillUnindexedArtworkWithoutEditingSharedFilesOrHealthyMedia()
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        var source = Backup(tmp);
        WriteCover(source);
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(root))!);
        var shared = Path.Combine(Path.GetDirectoryName(Cover(root))!, "spr_sel_pvtmb.farc");
        File.WriteAllText(shared, "custom atlas");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "trimmed-end.ogg"), Audio(root), true);
        var custom = File.ReadAllBytes(Audio(root));

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), null!, NoNetwork, null!, default);

        Assert.Equal(BatchState.Succeeded, result.State);
        Assert.Equal(File.ReadAllBytes(Cover(source)), File.ReadAllBytes(Cover(root)));
        Assert.Equal(custom, File.ReadAllBytes(Audio(root)));
        Assert.Equal("custom atlas", File.ReadAllText(shared));
        Assert.Single(RepairJournal.Latest(Target(tmp, root)).Record.Files);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("cue")]
    [InlineData("unknown chart")]
    [InlineData("unlinked")]
    [InlineData("ignored")]
    [InlineData("pending")]
    [InlineData("wrong version")]
    [InlineData("duplicate folder")]
    [InlineData("changed local page")]
    [InlineData("plugin")]
    [InlineData("shared")]
    public async Task HealthyAmbiguousOrUnlinkedPacksDoNotStartNetworkRequests(string scenario)
    {
        using var tmp = new PackWorkspace();
        var root = scenario == "shared" ? Installed(tmp, Pv + 1) : Installed(tmp);
        if (scenario == "cue")
            File.AppendAllText(Db(root), $"pv_{Pv}.sabi.start_time=777\n");
        else if (scenario == "unknown chart")
            File.WriteAllText(Chart(root), "custom chart format");
        else if (scenario != "healthy")
            File.Delete(Chart(root));
        if (scenario == "shared")
            File.WriteAllText(Db(root), File.ReadAllText(Db(root)).Replace($"pv_{Pv + 1}_hard.dsc", $"pv_{Pv}_hard.dsc"));
        if (scenario == "plugin")
            File.WriteAllText(Path.Combine(root, "ignored.dll"), "dummy");
        if (scenario == "unlinked")
            File.Delete(Info(root));
        var row = Online(root, scenario == "wrong version" ? "2.0" : "1.0", scenario == "ignored", scenario == "duplicate folder");
        if (scenario == "pending")
            row = new SongPackRow(row.Id, row.Release, row.Preference.Queue(row.Release, "manual"), row.Locals, 0, false);
        if (scenario == "changed local page")
            File.WriteAllText(Info(root), "{\"homepage\":\"https://gamebanana.com/mods/99000\"}");
        var before = Target(tmp, root);

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), row, NoNetwork, null!, default);

        Assert.True(result.State is BatchState.Skipped or BatchState.NeedsReview, result.Message);
        Assert.False(result.Changed);
        Assert.Equal(before, Target(tmp, root));
        Assert.Null(RepairJournal.Latest(before));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoogleDriveConfirmationIsNeverImplicitAndOnlyVerifiedFilesAreApplied(bool? approve)
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        Backup(tmp, "2.0");
        File.Delete(Chart(root));
        var source = tmp.CreatePack("download", "1.0", Pv);
        var zip = Zip(source);
        var requests = 0;
        var prompts = 0;
        PackDownloadClient Client() => PackDownloadTests.Client(uri =>
        {
            requests++;
            Assert.Equal("drive.usercontent.google.com", uri.Host);
            return uri.Query.Contains("confirm=t")
                ? PackDownloadTests.Content(zip, "Example.zip") : PackDownloadTests.Html(Warning);
        });
        Task<bool> Confirm(string description)
        {
            prompts++;
            Assert.Contains("Example.zip", description);
            return Task.FromResult(approve == true);
        }

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), Online(root), Client, null!, default,
            approve.HasValue ? Confirm : null!);

        Assert.Equal(approve == true ? BatchState.Succeeded : BatchState.NeedsReview, result.State);
        Assert.Equal(approve.HasValue ? 1 : 0, prompts);
        Assert.Equal(approve == true ? 2 : 1, requests);
        Assert.Equal(approve == true, File.Exists(Chart(root)));
        Assert.Equal(approve == true, result.Changed);
        Assert.Empty(Directory.GetDirectories(tmp.Root, ".dmm-pack-repair-*"));
        if (approve == true)
            Assert.Single(RepairJournal.Latest(Target(tmp, root)).Record.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindsLatestWholeBackupBehindAFileRepairWithoutChangingUndoOrder(bool tampered)
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        var fresh = tmp.CreatePack("replacement", "1.0", Pv);
        var whole = RepairJournal.ReplacePack(Target(tmp, root), fresh, default);
        var db = File.ReadAllBytes(Db(root));
        var edit = new ModConfiguration.Change(Db(root), db, db.Append((byte)'\n').ToArray());
        var partial = RepairJournal.ReplaceFiles(Target(tmp, root), "模拟之前的修复",
            new[] { edit }, Array.Empty<RepairAsset>(), null!, default);
        var target = Target(tmp, root);
        Assert.Equal(partial.DirectoryPath, RepairJournal.Latest(target).DirectoryPath);
        Assert.Equal(whole.DirectoryPath, RepairJournal.Latest(target, wholeOnly: true).DirectoryPath);
        if (tampered)
            File.AppendAllText(Chart(whole.Backup), "external change");
        File.Delete(Chart(root));

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), null!, NoNetwork, null!, default);

        Assert.Equal(tampered ? BatchState.NeedsReview : BatchState.Succeeded, result.State);
        Assert.Equal(!tampered, File.Exists(Chart(root)));
        if (!tampered)
        {
            var installed = Target(tmp, root);
            var latest = RepairJournal.Latest(installed);
            Assert.False(latest.Record.Whole);
            Assert.True((await new SongEditService().UndoRepairAsync(installed, latest, default)).Success);
            Assert.False(File.Exists(Chart(root)));
        }
        Assert.Equal(partial.DirectoryPath, RepairJournal.Latest(Target(tmp, root)).DirectoryPath);
    }

    [Theory]
    [InlineData(68000, "https://gamebanana.com/dl/1234")]
    [InlineData(-68000, "https://divamodarchive.com/api/v1/posts/68000/download/0")]
    public async Task DirectProvidersCanRestoreBrokenIndividualCoverWithoutReplacingPackage(int id, string url)
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        File.WriteAllText(Info(root), "{\"homepage\":\"" + PackPage.Url(id) + "\"}");
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(root))!);
        File.WriteAllBytes(Cover(root), Array.Empty<byte>());
        var source = tmp.CreatePack("download", "1.0", Pv);
        WriteCover(source);
        // Both services exclude very small, instruction-only archives.
        File.WriteAllText(Path.Combine(source, "notes.txt"), new string('a', 4096));
        var zip = Zip(source);
        var release = Online(root).Release with
        {
            Id = id,
            Sources = new[] { new PackSource("Full.zip", url, true, "Full.zip", zip.Length) }
        };
        var row = new SongPackRow(id, release, new PackPreference(), new[] { LocalSongPack.Read(root) }, 0, false);
        PackDownloadClient Client() => PackDownloadTests.Client(uri =>
        {
            Assert.Equal(url, uri.AbsoluteUri);
            return PackDownloadTests.Content(zip, "Full.zip");
        });

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), row, Client, null!, default);

        Assert.True(result.Changed, result.Message);
        Assert.Equal(File.ReadAllBytes(Cover(source)), File.ReadAllBytes(Cover(root)));
        Assert.Empty(File.ReadAllBytes(Cover(result.Backup!)));
        Assert.Equal(id, LocalSongPack.Read(root).PageId);
        Assert.False(File.Exists(Path.Combine(root, "notes.txt")));
        Assert.Single(RepairJournal.Latest(Target(tmp, root)).Record.Files);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("filename version")]
    [InlineData("code")]
    [InlineData("different pv")]
    [InlineData("extra pv")]
    [InlineData("different version")]
    [InlineData("corrupt source")]
    [InlineData("changed while downloading")]
    public async Task RemoteFileMustMatchTheInstalledPackageAndStillBeSafeAfterDownload(string issue)
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        File.Delete(Chart(root));
        var source = tmp.CreatePack("download", issue == "different version" ? "2.0" : "1.0",
            issue == "extra pv" ? new[] { Pv, Pv + 1 } : new[] { issue == "different pv" ? Pv + 1 : Pv });
        if (issue == "corrupt source")
            File.WriteAllBytes(Audio(source), new byte[32]);
        if (issue == "code")
            File.WriteAllText(Path.Combine(source, "plugin.dll"), "dummy");
        var zip = Zip(source);
        var count = 0;
        PackDownloadClient Client() => PackDownloadTests.Client(_ =>
        {
            count++;
            if (issue == "changed while downloading")
                File.AppendAllText(Db(root), "# user edit");
            return PackDownloadTests.Content(zip, issue switch
            {
                "patch" => "Patch.zip",
                "filename version" => "Example v2.0.zip",
                _ => "Example.zip"
            });
        });

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), Online(root), Client, null!, default);

        Assert.Equal(1, count);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(result.Changed);
        Assert.False(File.Exists(Chart(root)));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
        Assert.Empty(Directory.GetDirectories(tmp.Root, ".dmm-pack-repair-*"));
    }

    [Fact]
    public async Task AuthorizingOneDriveFilenameDoesNotAuthorizeAnother()
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        File.Delete(Chart(root));
        var zip = Zip(tmp.CreatePack("download", "1.0", Pv));
        var requests = 0;
        PackDownloadClient Client() => PackDownloadTests.Client(_ => ++requests == 1
            ? PackDownloadTests.Html(Warning) : PackDownloadTests.Content(zip, "Other.zip"));

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), Online(root), Client, null!, default,
            name => Task.FromResult(name.Contains("Example.zip")));

        Assert.Equal(2, requests);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(File.Exists(Chart(root)));
        Assert.Null(RepairJournal.Latest(Target(tmp, root)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyUniquelyRegisteredMissingCoversTriggerDownload(bool shared)
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        var source = tmp.CreatePack("download", "1.0", Pv);
        WriteCover(source);
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(root))!);
        string Index(string path) => Path.Combine(path, "rom", "2d", "mod_spr_db.bin");
        using (var db = new SpriteDatabase())
        {
            var set = new SpriteSetInfo { Id = 1, Name = "JACKET", FileName = $"spr_sel_pv{Pv}.bin" };
            set.Sprites.Add(new SpriteInfo { Id = 1, Index = 0, Name = $"SPR_SEL_PV{Pv}_SONG_JK{Pv}" });
            if (shared)
                set.Sprites.Add(new SpriteInfo { Id = 2, Index = 0, Name = $"SPR_SEL_PV{Pv+1}_SONG_JK{Pv+1}" });
            db.SpriteSets.Add(set);
            db.Save(Index(root));
        }
        File.Copy(Index(root), Index(source));
        var index = File.ReadAllBytes(Index(root));
        var zip = Zip(source);
        var requests = 0;
        PackDownloadClient Client() => PackDownloadTests.Client(_ =>
        {
            requests++;
            return PackDownloadTests.Content(zip, "Example.zip");
        });

        var result = await BatchRepairAssets.RunAsync(Scan(tmp), Online(root), Client, null!, default);

        Assert.Equal(shared ? 0 : 1, requests);
        Assert.Equal(!shared, result.Changed);
        Assert.Equal(!shared, File.Exists(Cover(root)));
        Assert.Equal(index, File.ReadAllBytes(Index(root)));
        if (!shared)
            Assert.True(Assert.Single(Scan(tmp).Songs).Entry.JacketExists);
    }

    [Fact]
    public async Task CancellationIsNotADeclinedDriveConfirmation()
    {
        using var tmp = new PackWorkspace();
        var root = Installed(tmp);
        File.Delete(Chart(root));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BatchRepairAssets.RunAsync(Scan(tmp), Online(root), () =>
                PackDownloadTests.Client(_ => PackDownloadTests.Html(Warning)), null!, stop.Token, _ =>
                {
                    stop.Cancel();
                    return Task.FromResult(false);
                }));
        Assert.False(File.Exists(Chart(root)));
    }

    private static void WriteCover(string root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(root))!);
        using var set = new SpriteSet();
        set.TextureSet.Textures.Add(new Texture(8, 8, TextureFormat.RGBA8));
        set.Sprites.Add(new Sprite { Name = $"SPR_SEL_PV{Pv}_SONG_JK{Pv}", TextureIndex = 0, Width = 8, Height = 8 });
        using var stream = new MemoryStream();
        set.Save(stream, true);
        stream.Position = 0;
        using var archive = new FarcArchive { IsCompressed = true };
        archive.Add($"spr_sel_pv{Pv}.bin", stream, true, ConflictPolicy.Replace);
        archive.Save(Cover(root));
    }
}
