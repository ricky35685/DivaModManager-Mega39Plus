using DivaModManager.Batch;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class BatchLocalRepairTests
{
    private const int Id = 97010;
    private static string Config(string root) => Path.Combine(root, "config.toml");
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Root(PackWorkspace tmp) => Path.Combine(tmp.Mods, "Pack");

    private static string Wrapper(PackWorkspace tmp, string label = "Pack")
    {
        var child = tmp.CreatePack(Path.Combine("Mods", "Pack", label), "1", Id, Id + 1);
        File.WriteAllText(Config(Root(tmp)), "enabled=true\ninclude=['.']\n");
        return child;
    }

    private static Task<BatchResult> Run(PackWorkspace tmp, IProgress<string>? progress = null,
        CancellationToken token = default, SongLibrary? scan = null)
    {
        scan ??= SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true);
        return BatchLocalRepair.RunAsync(scan, scan.Packs.Single(p => p.Root == Root(tmp)), progress!, token);
    }

    private static RepairTarget Target(PackWorkspace tmp) => RepairTarget.Capture(tmp.Mods, Root(tmp), default);

    private static async Task Undo(PackWorkspace tmp)
    {
        var target = Target(tmp);
        var journal = RepairJournal.Latest(target);
        Assert.NotNull(journal);
        Assert.True((await new SongEditService().UndoRepairAsync(target, journal, default)).Success);
        Assert.Null(RepairJournal.Latest(Target(tmp)));
    }

    [Fact]
    public async Task AllSafeCuesAcrossDatabasesAreOneUndoableEdit()
    {
        using var tmp = new PackWorkspace();
        var a = tmp.CreatePack("Mods/Pack/A", "1", Id, Id + 1);
        var b = tmp.CreatePack("Mods/Pack/B", "1", Id + 2, Id + 3);
        File.WriteAllText(Config(Root(tmp)), "enabled=true\ninclude=['A','B']\n");
        File.AppendAllText(Db(a), $"pv_{Id}.sabi.start_time=20\npv_{Id + 1}.sabi.play_time=12\n");
        File.AppendAllText(Db(b), $"pv_{Id + 2}.sabi.start_time=0.25\npv_{Id + 2}.sabi.play_time=3\n" +
            $"pv_{Id + 3}.sabi.play_time=0.5\n");
        var original = new[] { File.ReadAllText(Db(a)), File.ReadAllText(Db(b)) };
        var result = await Run(tmp);
        Assert.True(result.Changed, result.Message);
        Assert.Equal(BatchState.Succeeded, result.State);
        Assert.Contains("3 首", result.Message);
        Assert.True(Directory.Exists(result.Backup));
        Assert.Equal(original[0].Replace("=20\n", "=0\n").Replace("=12\n", "=1\n"), File.ReadAllText(Db(a)));
        Assert.Equal(original[1].Replace("=3\n", "=0.75\n"), File.ReadAllText(Db(b)));
        Assert.Equal(BatchState.Skipped, (await Run(tmp)).State);
        await Undo(tmp);
        Assert.Equal(original[0], File.ReadAllText(Db(a)));
        Assert.Equal(original[1], File.ReadAllText(Db(b)));
    }

    [Fact]
    public async Task EmbeddedCodeAndUnrelatedJournalsRequireReviewBeforeCueEdits()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", Id);
        File.AppendAllText(Db(root), $"pv_{Id}.sabi.start_time=5\n");
        var library = SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true);
        var pack = Assert.Single(library.Packs);
        var unrelated = await BatchLocalRepair.RunAsync(library, pack, null, default, "unrelated");
        Assert.Equal(BatchState.NeedsReview, unrelated.State);
        File.WriteAllText(Path.Combine(root, "hook.lua"), "fixture");
        var result = await Run(tmp);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.False(result.Changed);
        Assert.Contains("sabi.start_time=5", File.ReadAllText(Db(root)));
    }

    [Fact]
    public async Task ACorruptRecordingDoesNotBlockOtherCuesOrGetChanged()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", Id, Id + 1);
        File.AppendAllText(Db(root), $"pv_{Id}.sabi.start_time=2\npv_{Id + 1}.sabi.start_time=2\n");
        var broken = Path.Combine(root, "rom", "sound", "song", $"pv_{Id + 1}.ogg");
        File.WriteAllBytes(broken, new byte[32]);
        var result = await Run(tmp);
        Assert.True(result.Changed, result.Message);
        Assert.Contains($"pv_{Id}.sabi.start_time=0", File.ReadAllText(Db(root)));
        Assert.Contains($"pv_{Id + 1}.sabi.start_time=2", File.ReadAllText(Db(root)));
        Assert.Equal(new byte[32], File.ReadAllBytes(broken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnUnambiguousMissingRootOrSameNameDoubleFolderIsMounted(bool direct)
    {
        using var tmp = new PackWorkspace();
        if (direct)
        {
            tmp.CreatePack("Mods/Pack", "1", Id, Id + 1);
            File.WriteAllText(Config(Root(tmp)), "# Author note\r\nname='Example'\r\nenabled=true\r\n", new System.Text.UTF8Encoding(true));
        }
        else
            Wrapper(tmp);
        File.WriteAllText(Config(tmp.Root), "enabled=true\npriority=['Pack']\n");
        var original = File.ReadAllBytes(Config(Root(tmp)));
        var result = await Run(tmp);
        Assert.True(result.Changed, result.Message);
        Assert.Equal(BatchState.Succeeded, result.State);
        Assert.Equal(original, File.ReadAllBytes(Config(result.Backup!)));
        if (direct)
        {
            Assert.True(File.ReadAllBytes(Config(Root(tmp))).AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble));
            Assert.EndsWith("# Author note\r\nname='Example'\r\nenabled=true\r\n", File.ReadAllText(Config(Root(tmp))));
        }
        Assert.Equal("enabled=true\npriority=['Pack']\n", File.ReadAllText(Config(tmp.Root)));
        var pack = Assert.Single(SongCatalogService.ScanLibrary(tmp.Mods).Packs);
        Assert.True(pack.Active);
        Assert.Equal(2, pack.Count);
        Assert.Equal(direct ? new[] { "." } : new[] { ".", "Pack" },
            new ModConfiguration(Config(Root(tmp))).ResourceIncludes);
        Assert.Equal(BatchState.Skipped, (await Run(tmp)).State);
        await Undo(tmp);
        Assert.Equal(original, File.ReadAllBytes(Config(Root(tmp))));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("outer-code")]
    [InlineData("inner-code")]
    [InlineData("config-plugin")]
    [InlineData("inner-disabled")]
    [InlineData("optional")]
    [InlineData("multiple")]
    [InlineData("excluded")]
    [InlineData("loader-off")]
    [InlineData("extra-media")]
    [InlineData("stock")]
    [InlineData("incomplete")]
    [InlineData("corrupt")]
    [InlineData("pv-overlap")]
    [InlineData("virtual-overlap")]
    [InlineData("commented")]
    [InlineData("conflicts")]
    [InlineData("duplicate-field")]
    [InlineData("ambiguous-version")]
    [InlineData("undeclared-reference")]
    [InlineData("metadata-dependency")]
    [InlineData("shared-reference")]
    public async Task AmbiguousOrUnsafeWrapperGoesToReviewWithoutChanges(string scenario)
    {
        using var tmp = new PackWorkspace();
        var child = Wrapper(tmp, scenario == "optional" ? "Optional" : "Pack");
        var outer = Config(Root(tmp));
        var audio = Path.Combine(child, "rom", "sound", "song", $"pv_{Id}.ogg");
        switch (scenario)
        {
            case "disabled": File.WriteAllText(outer, "enabled=false\ninclude=['.']"); break;
            case "outer-code": File.WriteAllText(Path.Combine(Root(tmp), "script.ps1"), ""); break;
            case "inner-code": File.WriteAllText(Path.Combine(child, "plugin.dll"), ""); break;
            case "config-plugin": File.AppendAllText(outer, "dll=['a.dll']\n"); break;
            case "inner-disabled": File.WriteAllText(Config(child), "enabled=false\ninclude=['.']"); break;
            case "multiple": tmp.CreatePack("Mods/Pack/Other", "1", Id + 2); break;
            case "excluded": File.WriteAllText(Config(tmp.Root), "priority=['Elsewhere']\n"); break;
            case "loader-off": File.WriteAllText(Config(tmp.Root), "enabled=false\n"); break;
            case "extra-media": File.Copy(audio, Path.Combine(child, "rom", "extra.ogg")); break;
            case "stock": File.WriteAllText(Db(child), File.ReadAllText(Db(child)).Replace($"pv_{Id}.", "pv_001.")); break;
            case "incomplete": File.Delete(audio); break;
            case "corrupt":
                var bytes = File.ReadAllBytes(audio);
                bytes[^1] ^= 1;
                File.WriteAllBytes(audio, bytes);
                break;
            case "pv-overlap": tmp.CreatePack("Mods/Another", "1", Id + 1); break;
            case "virtual-overlap":
                var other = Directory.CreateDirectory(Path.Combine(tmp.Mods, "Media")).FullName;
                File.WriteAllText(Config(other), "include=['.']\n");
                var folder = Directory.CreateDirectory(Path.Combine(other, "rom", "sound", "song"));
                File.Copy(audio, Path.Combine(folder.FullName, $"PV_{Id}.OGG"));
                break;
            case "commented": File.AppendAllText(outer, "# 'Pack' disabled\n"); break;
            case "conflicts": File.AppendAllText(outer, "conflicts=['another pack']"); break;
            case "duplicate-field": File.AppendAllText(Db(child), $"pv_0{Id}.song_name=Other\n"); break;
            case "ambiguous-version": File.AppendAllText(outer, "version='2'\n"); break;
            case "undeclared-reference":
                File.Copy(audio, Path.Combine(child, "rom", "extra.ogg"));
                File.AppendAllText(Db(child), $"pv_{Id}.unused=rom/extra.ogg\n");
                break;
            case "metadata-dependency": File.WriteAllText(Path.Combine(child, "mod.json"), """{"dependencies":["Required"]}"""); break;
            case "shared-reference":
                var otherDb = Db(tmp.CreatePack("Mods/Other", "1", Id + 5));
                File.AppendAllText(otherDb, $"pv_{Id + 5}.song_file_name=./rom/sound/song/pv_{Id}.ogg\n");
                break;
        }
        var before = Target(tmp);
        var result = await Run(tmp);
        Assert.False(result.Changed, result.Message);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Equal(before, Target(tmp));
        Assert.Null(RepairJournal.Latest(before));
    }

    [Theory]
    [InlineData("enabled=true\ninclude=[]")]
    [InlineData("enabled=false")]
    [InlineData("enabled=true\n# include = ['.']")]
    [InlineData("enabled=true\nname='Optional pack'")]
    public async Task ExplicitOrPossiblyIntentionalExclusionsArePreserved(string config)
    {
        using var tmp = new PackWorkspace();
        tmp.CreatePack("Mods/Pack", "1", Id);
        File.WriteAllText(Config(Root(tmp)), config);
        var result = await Run(tmp);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Equal(config, File.ReadAllText(Config(Root(tmp))));
        Assert.Null(RepairJournal.Latest(Target(tmp)));
    }

    [Fact]
    public async Task ExistingSongsPreventAutoMountEvenWhenOptionalFilesArePresent()
    {
        using var tmp = new PackWorkspace();
        tmp.CreatePack("Mods/Pack", "1", Id);
        tmp.CreatePack("Mods/Pack/Pack", "1", Id + 1);
        var target = Target(tmp);
        var result = await Run(tmp);
        Assert.False(result.Changed);
        Assert.Equal(target, Target(tmp));
    }

    [Fact]
    public async Task ResourceOnlyIncludeWithNoRecognizablePvCanStillOverrideAnUnnumberedTrack()
    {
        using var tmp = new PackWorkspace();
        var child = Wrapper(tmp);
        var audioFolder = Path.Combine("rom", "sound", "song");
        var oldPath = Path.Combine(child, audioFolder, $"pv_{Id}.ogg");
        File.Move(oldPath, Path.Combine(child, audioFolder, "shared.ogg"));
        File.WriteAllText(Db(child), File.ReadAllText(Db(child)).Replace($"pv_{Id}.ogg", "shared.ogg"));
        var other = Path.Combine(tmp.Mods, "Media");
        var folder = Directory.CreateDirectory(Path.Combine(other, "alternate", audioFolder));
        File.WriteAllText(Config(other), "include=['alternate']\n");
        File.Copy(Path.Combine(child, audioFolder, "shared.ogg"), Path.Combine(folder.FullName, "SHARED.OGG"));
        var result = await Run(tmp);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Contains("SHARED.OGG", result.Message);
        Assert.Null(RepairJournal.Latest(Target(tmp)));
    }

    [Fact]
    public async Task AVideoInTheAlternateFormatCouldAlsoOverrideAnotherSong()
    {
        using var tmp = new PackWorkspace();
        var child = Wrapper(tmp);
        var folder = Directory.CreateDirectory(Path.Combine(child, "rom", "movie"));
        File.WriteAllBytes(Path.Combine(folder.FullName, "clip.usm"), "CRID000000000000"u8.ToArray());
        File.AppendAllText(Db(child), $"pv_{Id}.movie_file_name=rom/movie/clip.usm\n");
        var other = Path.Combine(tmp.Mods, "Videos");
        var alternate = Directory.CreateDirectory(Path.Combine(other, "rom", "movie"));
        File.WriteAllText(Config(other), "include=['.']\n");
        File.WriteAllBytes(Path.Combine(alternate.FullName, "clip.mp4"), "0000ftyp00000000"u8.ToArray());
        var result = await Run(tmp);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Contains("clip.mp4", result.Message);
        Assert.Null(RepairJournal.Latest(Target(tmp)));
    }

    [Fact]
    public async Task StaleLibraryDoesNotOverwriteExternalDatabaseEdit()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", Id);
        File.AppendAllText(Db(root), $"pv_{Id}.sabi.start_time=42\n");
        var scan = SongCatalogService.ScanLibrary(tmp.Mods, verifyAudio: true);
        File.AppendAllText(Db(root), $"pv_{Id}.song_name_en=My title\n");
        var before = Target(tmp);
        var result = await Run(tmp, scan: scan);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Equal(before, Target(tmp));
        Assert.Null(RepairJournal.Latest(before));
    }

    [Fact]
    public async Task DisabledAlreadyMountedSongHasNoLocalRepairSuggestion()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", Id);
        File.WriteAllText(Config(root), "enabled=false\ninclude=['.']\n");
        var before = Target(tmp);
        var result = await Run(tmp);
        Assert.Equal(BatchState.Skipped, result.State);
        Assert.Equal(before, Target(tmp));
    }

    [Fact]
    public async Task RechecksLoaderAfterInspectionWithoutResettingUserChoices()
    {
        using var tmp = new PackWorkspace();
        Wrapper(tmp);
        var before = Target(tmp);
        var progress = new Callback(text =>
        {
            if (text.Contains("复核并"))
                File.WriteAllText(Config(tmp.Root), "priority=['Different']\n");
        });
        var result = await Run(tmp, progress);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Equal(before, Target(tmp));
        Assert.Equal("priority=['Different']\n", File.ReadAllText(Config(tmp.Root)));
        Assert.Null(RepairJournal.Latest(before));
    }

    [Fact]
    public async Task NewlyArrivedConflictIsCheckedInsideTheWriteLock()
    {
        using var tmp = new PackWorkspace();
        Wrapper(tmp);
        var before = Target(tmp);
        var progress = new Callback(text =>
        {
            if (text.Contains("复核并"))
                tmp.CreatePack("Mods/Late", "1", Id);
        });
        var result = await Run(tmp, progress);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Contains($"{Id}", result.Message);
        Assert.Equal(before, Target(tmp));
        Assert.Null(RepairJournal.Latest(before));
    }

    [Fact]
    public async Task CancellationBeforeWritingLeavesNoJournalOrEdit()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/Pack", "1", Id);
        File.AppendAllText(Db(root), $"pv_{Id}.sabi.start_time=42\n");
        var before = Target(tmp);
        using var cancel = new CancellationTokenSource();
        var progress = new Callback(text => { if (text.Contains("复核并")) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(tmp, progress, cancel.Token));
        Assert.Equal(before, Target(tmp));
        Assert.Null(RepairJournal.Latest(before));
    }

    private sealed class Callback(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }
}
