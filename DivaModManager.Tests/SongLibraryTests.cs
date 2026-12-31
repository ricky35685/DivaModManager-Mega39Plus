using Xunit;
using DivaModManager.SongPacks;
using static DivaModManager.SongConcern;

namespace DivaModManager.Tests;

public sealed class SongLibraryTests
{
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Audio(string root, int id) => Path.Combine(root, "rom", "sound", "song", $"pv_{id}.ogg");
    private static string Chart(string root, int id) => Path.Combine(root, "rom", "script", $"pv_{id}_hard.dsc");
    private static void SetConfig(string path, string contents) => File.WriteAllText(Path.Combine(path, "config.toml"), contents);
    private static string Pack(PackWorkspace temp, string folder, params int[] ids)
    {
        var root = Path.GetFullPath(temp.CreatePack(Path.Combine("Mods", folder), "2.1", ids));
        SetConfig(root, $"name=\"{folder}\"\ninclude=[\".\"]\nversion=\"2.1\"\n");
        foreach (var id in ids)
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "calibration.ogg"), Audio(root, id), true);
            File.WriteAllBytes(Chart(root, id), new byte[] { 0x21, 0x09, 0x05, 0x14, 0, 0, 0, 0 });
        }
        return root;
    }

    [Fact]
    public void MalformedEnabledAndPriorityAreDiagnosedWithoutAssumingAWorkingConfiguration()
    {
        using var temp = new PackWorkspace();
        var root = Pack(temp, "Invalid", 9060);
        SetConfig(root, "enabled='false'\ninclude=['.']");
        SetConfig(temp.Root, "priority=[1,'Invalid']");
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        var pack = Assert.Single(library.Packs);
        Assert.False(pack.Active);
        Assert.Empty(library.Songs);
        Assert.Contains(pack.Notices, n => n.Advice.Contains("enabled"));
        Assert.Contains(pack.Notices, n => n.Advice.Contains("priority"));
        Assert.Equal(root, Assert.Single(pack.UnmountedRoots));
    }

    [Fact]
    public void CoverOnlyOverrideUsesPriorityOverAlphabeticalAndLocalMedia()
    {
        using var temp = new PackWorkspace();
        var main = Pack(temp, "A base", 9001);
        var cover = Pack(temp, "Z vocals", 9001);
        File.Delete(Db(cover));
        File.Delete(Chart(cover, 9001));
        SetConfig(temp.Root, "priority=[\"Z vocals\",\"A base\"]");
        var lib = SongCatalogService.ScanLibrary(temp.Mods);
        var song = Assert.Single(lib.Songs);
        Assert.Equal(2, song.Pack.Priority);
        Assert.Equal(Audio(cover, 9001), song.Entry.AudioPath);
        Assert.Equal(Audio(cover, 9001), Assert.Single(song.Audio).Path);
        Assert.Contains("Z vocals", song.AudioSource);
        Assert.DoesNotContain(song.Entry.OrphanResources, r => r.Path == Audio(main, 9001));
        SetConfig(temp.Root, "priority=[\"A base\",\"Z vocals\"]");
        Assert.Equal(Audio(main, 9001), Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs).Entry.AudioPath);
    }

    [Fact]
    public void MediaLookupUsesRankBeforeExtensionAndRefreshesWhenFilesMove()
    {
        using var temp = new PackWorkspace();
        var main = Pack(temp, "Main", 9081);
        var prior = Directory.CreateDirectory(Path.Combine(temp.Mods, "Movie")).FullName;
        SetConfig(prior, "include=[\".\"]");
        SetConfig(temp.Root, "priority=[\"Movie\",\"Main\"]");
        File.AppendAllText(Db(main), "pv_9081.movie_file_name=rom/movie/pv_9081.mp4\n");
        string WriteVideo(string dir, string extension)
        {
            var videos = Directory.CreateDirectory(Path.Combine(dir, "rom", "movie")).FullName;
            var path = Path.Combine(videos, "pv_9081." + extension);
            File.WriteAllText(path, "video");
            return path;
        }
        var local = WriteVideo(main, "mp4");
        var fallback = WriteVideo(prior, "usm");
        string Resolve() => Assert.Single(SongCatalogService.ScanModsWithoutArtwork(temp.Mods)).VideoPath;
        Assert.Equal(fallback, Resolve());
        var exact = WriteVideo(prior, "mp4");
        Assert.Equal(exact, Resolve());
        File.Delete(exact);
        File.Delete(fallback);
        Assert.Equal(local, Resolve());
    }

    [Fact]
    public void NonstandardSubfoldersAndBackslashesStillResolveAcrossPacks()
    {
        using var temp = new PackWorkspace();
        var main = Pack(temp, "Source", 9082);
        var earlier = Directory.CreateDirectory(Path.Combine(temp.Mods, "Alt")).FullName;
        SetConfig(earlier, "include=[\".\"]");
        File.Delete(Audio(main, 9082));
        var content = File.ReadAllText(Db(main)).Replace("rom/sound/song/pv_9082.ogg", @"rom\sound\song\alt\pv_9082.ogg");
        File.WriteAllText(Db(main), content);
        var sub = Directory.CreateDirectory(Path.Combine(earlier, "rom", "sound", "song", "alt")).FullName;
        var target = Path.Combine(sub, "pv_9082.ogg");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "calibration.ogg"), target);
        var song = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs);
        Assert.Equal(target, song.Entry.AudioPath);
        Assert.Equal(target, Assert.Single(song.Audio).Path);
    }

    [Fact]
    public void PriorityOrdersSamePvRegardlessOfStarsOrTitleAndOmitsUnlistedSources()
    {
        using var temp = new PackWorkspace();
        var a = Pack(temp, "A", 9002);
        var b = Pack(temp, "B", 9002);
        Pack(temp, "C", 9002);
        File.AppendAllText(Db(a), "pv_9002.difficulty.hard.0.level=PV_LV_07_5\n");
        File.AppendAllText(Db(b), "pv_9002.difficulty.hard.0.level=PV_LV_06_0\n");
        SetConfig(temp.Root, "priority=[\"B\",\"B\",\"A\"]");
        var result = SongCatalogService.ScanLibrary(temp.Mods);
        var songs = result.Songs;
        Assert.Equal(new[] { "B", "A", "C" }, songs.Select(t => t.Pack.Name));
        Assert.Equal(1, songs[0].Pack.Priority);
        Assert.False(songs[0].Shadowed);
        Assert.True(songs[0].Has(Conflict));
        Assert.True(songs[1].Shadowed);
        Assert.True(songs[1].Has(Visibility));
        Assert.Contains("B", songs[1].LoadDetail);
        Assert.False(songs[2].Entry.ModEnabled);
        Assert.False(songs[2].Has(Conflict));
        Assert.True(songs[2].Has(Visibility));
        Assert.Equal(Audio(songs[2].Pack.Root, 9002), songs[2].Entry.AudioPath);
        Assert.Equal(2, result.Problems(Conflict));
    }

    [Fact]
    public void ActiveMergePluginMakesTheEffectivePvUncertain()
    {
        using var temp = new PackWorkspace();
        Pack(temp, "A", 9002);
        Pack(temp, "B", 9002);
        var plugin = Directory.CreateDirectory(Path.Combine(temp.Mods, "Plugin")).FullName;
        SetConfig(plugin, "dll=[\"patch_pv_db.dll\"]");
        File.WriteAllText(Path.Combine(plugin, "patch_pv_db.dll"), "present, never executed");
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.All(library.Songs, row =>
        {
            Assert.False(row.Shadowed);
            Assert.Contains("Patch PV DB", row.LoadDetail);
            Assert.True(row.Has(Conflict));
        });
    }

    [Fact]
    public void PackWithoutCoversIsNotReportedAsACrashOrMissingSong()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "Solo", 9030);
        var before = File.ReadAllBytes(Db(pack));
        var library = SongCatalogService.ScanLibrary(temp.Mods, verifyAudio: true);
        var song = Assert.Single(library.Songs);
        Assert.True(song.Has(Artwork));
        Assert.False(song.Has(Selection));
        Assert.False(song.Has(Visibility));
        Assert.Contains("小图标、封面、背景", library.Report());
        Assert.Equal(before, File.ReadAllBytes(Db(pack)));
    }

    [Fact]
    public void CapturesNestedEmptyMalformedAndDisabledPackagesAndIgnoresOrdinaryPlugins()
    {
        using var temp = new PackWorkspace();
        Pack(temp, "outer/real", 9031);
        SetConfig(Pack(temp, "broken", 9032), "not valid [");
        SetConfig(Pack(temp, "disabled", 9033), "enabled=false\ninclude=[\".\"]");
        SetConfig(Pack(temp, "wrong", 9034), "include=[\"extra\"]");
        SetConfig(Pack(temp, "empty", 9035), "include=[]");
        File.WriteAllText(Db(Pack(temp, "blank", 9036)), "# no songs");
        SetConfig(Directory.CreateDirectory(Path.Combine(temp.Mods, "plugin")).FullName, "dll=[\"test.dll\"]");
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Equal(6, library.Packs.Count);
        Assert.All(library.Packs, pack => Assert.True(pack.Has(Visibility), pack.Folder));
        var outer = library.Packs.Single(p => p.Folder == "outer");
        Assert.Empty(outer.Songs);
        Assert.Contains("多层", outer.NoticeText);
        Assert.DoesNotContain("plugin", library.Report());
        Assert.Contains("real", library.Report(outer));
        Assert.DoesNotContain("disabled", library.Report(outer));
    }

    [Fact]
    public void UnmountedSubdirectoriesCanBePreviewedTogetherButStayOutOfTheLiveLibrary()
    {
        using var temp = new PackWorkspace();
        Pack(temp, "Nested/First", 9120);
        var optional = Pack(temp, "Nested/DLC optional", 9121);
        File.Delete(Path.Combine(optional, "config.toml"));
        var parent = Path.Combine(temp.Mods, "Nested");
        SetConfig(parent, "include=[\".\"]");
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        var pack = Assert.Single(library.Packs);
        Assert.False(pack.Active);
        Assert.Empty(library.Songs);
        Assert.Equal(2, pack.UnmountedRoots.Count);
        Assert.Contains("DLC optional", pack.NoticeText);
        Assert.Contains("First", pack.NoticeText);
        using var playlist = PackPlaylist.OpenUnmounted(pack, default);
        Assert.Equal(new[] { 9120, 9121 }, playlist.Tracks.Select(t => t.Id).OrderBy(id => id));
        Assert.All(playlist.Tracks, t => Assert.True(t.CanPlay));
        Assert.Equal("include=[\".\"]", File.ReadAllText(Path.Combine(parent, "config.toml")));
        Assert.False(File.Exists(Path.Combine(optional, "config.toml")));
        Assert.Empty(SongCatalogService.ScanMods(temp.Mods));
    }

    [Fact]
    public void SharedThumbnailWarningsReflectActualPluginOrderAndActivation()
    {
        using var temp = new PackWorkspace();
        foreach (var pair in new[] { ("A", 9122), ("B", 9123) })
        {
            var pack = Pack(temp, pair.Item1, pair.Item2);
            var two = Directory.CreateDirectory(Path.Combine(pack, "rom", "2d")).FullName;
            File.WriteAllBytes(Path.Combine(two, "spr_sel_pvtmb.farc"), Array.Empty<byte>());
        }
        var plugin = Directory.CreateDirectory(Path.Combine(temp.Mods, "Manager")).FullName;
        var dll = Path.Combine(plugin, "MegaMixThumbnailManager.dll");
        SetConfig(plugin, "include=[\".\"]\ndll=[\"MegaMixThumbnailManager.dll\"]");
        File.WriteAllText(dll, "never executed");
        SetConfig(temp.Root, "priority=[\"Manager\",\"A\",\"B\"]");
        static int Overlaps(SongLibrary lib) =>
            lib.Songs.Count(s => s.Findings.Any(f => f.Title.Contains("同名小图标")));
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Equal(0, Overlaps(library));
        Assert.Contains("尚未找到缓存", library.OrderNote);
        SetConfig(temp.Root, "priority=[\"A\",\"Manager\",\"B\"]");
        Assert.Equal(2, Overlaps(SongCatalogService.ScanLibrary(temp.Mods)));
        SetConfig(temp.Root, "priority=[\"Manager\",\"A\",\"B\"]");
        File.Delete(dll);
        Assert.Equal(2, Overlaps(SongCatalogService.ScanLibrary(temp.Mods)));
    }

    [Fact]
    public void DeclaredIncludesAndExplicitNestedPriorityDoNotCreateAnExtraWrapper()
    {
        using var temp = new PackWorkspace();
        var inner = Pack(temp, "outer/inner", 9010);
        SetConfig(temp.Root, "priority=[\"outer/inner\"]");
        var lib = SongCatalogService.ScanLibrary(temp.Mods);
        var pack = Assert.Single(lib.Packs);
        Assert.True(pack.Active);
        Assert.Equal(inner, pack.Root);
        Assert.Equal(1, pack.Count);
    }

    [Fact]
    public void BrokenPictureArchiveIsDistinguishedFromSimplyNotShippingArtwork()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "BrokenArt", 9042);
        var dir = Directory.CreateDirectory(Path.Combine(pack, "rom", "2d")).FullName;
        var path = Path.Combine(dir, "spr_sel_pv9042.farc");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var song = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs);
        Assert.True(song.Has(Artwork));
        Assert.True(song.Has(Selection));
        Assert.Contains(song.Findings, finding => finding.Path == path && finding.Title.Contains("无法读取"));
    }

    [Fact]
    public void BrokenAssetsUseExactPathsAndPersistWhenRunStatusIsManuallyOverridden()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "missing", 9040, 9041, 9042, 9043);
        File.Delete(Chart(pack, 9040));
        File.WriteAllBytes(Audio(pack, 9041), Array.Empty<byte>());
        File.WriteAllText(Audio(pack, 9042), "<html>Download quota exceeded</html>");
        File.AppendAllText(Db(pack), "pv_9043.movie_file_name=rom/movie/never.mp4\n");
        var lib = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Equal(4, lib.Problems(Selection));
        Assert.True(lib.Songs[0].Has(Visibility));
        Assert.Empty(lib.Songs[1].Audio);
        lib.Songs[2].Entry.ManualRunStatusOverride = SongRunStatus.Ready;
        Assert.True(lib.Songs[2].Has(Selection));
        Assert.Contains("0 字节", lib.Report());
        Assert.Contains("Ogg 文件头", lib.Report());
        Assert.Contains("never.mp4", lib.Report());
        Assert.Contains(Chart(pack, 9040), lib.Report());
    }

    [Fact]
    public void MenuCueAndTruncatedVorbisAreCheckedWithoutOpeningAnOutputDevice()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "sample", 9050, 9051, 9052, 9053);
        File.AppendAllText(Db(pack),
            "pv_9050.sabi.start_time=1.25\npv_9051.sabi.start_time=0.75\npv_9051.sabi.play_time=2\n" +
            "pv_9052.sabi.start_time=0.125\npv_9052.sabi.play_time=0.5\n");
        using (var file = File.OpenWrite(Audio(pack, 9053)))
            file.SetLength(68);
        var quick = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Equal(0, quick.Problems(Selection));
        var detailed = SongCatalogService.ScanLibrary(temp.Mods, verifyAudio: true);
        Assert.Contains(detailed.Songs[0].Findings, f => f.Title.Contains("起点超出"));
        Assert.Contains(detailed.Songs[1].Findings, f => f.Title.Contains("结尾"));
        Assert.False(detailed.Songs[2].Has(Selection));
        Assert.Contains(detailed.Songs[3].Findings, f => f.Title.Contains("无法解码"));
        Assert.True(detailed.Songs[3].AudioFailure);
        Assert.NotEqual(SongRunStatus.Ready, detailed.Songs[3].Entry.AutomaticRunStatus);
        Assert.Contains("无法解码", detailed.Songs[3].Entry.AutomaticRunStatusReasonsDisplay);
        Assert.Contains("解码失败", detailed.Packs.Single().Status);
        Assert.Equal(3, detailed.Problems(Selection));
        using var unlocked = File.Open(Audio(pack, 9053), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void QuickScanFlagsWholeMissingOggPagesButNotAShortZeroSuffix()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "Tail", 9070, 9071);
        foreach (var id in new[] { 9070, 9071 })
        {
            using var stream = File.OpenWrite(Audio(pack, id));
            stream.Position = 65536;
            stream.WriteByte(1);
            stream.SetLength(stream.Position + (id == 9070 ? 65536 : 256));
        }
        var lib = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Contains(lib.Songs[0].Findings, f => f.Advice.Contains("末尾") && f.Kind == Selection);
        Assert.False(lib.Songs[1].Has(Selection));
    }

    [Fact]
    public void ExtremeWithoutHardRequiresUnlockReviewOnlyWhenExPatchIsNotDetected()
    {
        using var temp = new PackWorkspace();
        var root = Pack(temp, "Extreme", 9075);
        File.WriteAllText(Db(root), File.ReadAllText(Db(root)).Replace("difficulty.hard.", "difficulty.extreme."));
        var lib = SongCatalogService.ScanLibrary(temp.Mods);
        var entry = lib.Songs.Single();
        Assert.Contains(entry.Findings, f => f.Advice.Contains("ExPatch") && f.Kind == (Dependency | Visibility));
        var plugin = Directory.CreateDirectory(Path.Combine(temp.Mods, "ExPatch")).FullName;
        SetConfig(plugin, "dll=['ExPatch.dll']");
        File.WriteAllText(Path.Combine(plugin, "ExPatch.dll"), "not a real dll, must never be executed");
        Assert.DoesNotContain(SongCatalogService.ScanLibrary(temp.Mods).Songs.Single().Findings, f => f.Advice.Contains("ExPatch"));
        SetConfig(temp.Root, "priority=['Extreme']");
        Assert.Contains(SongCatalogService.ScanLibrary(temp.Mods).Songs.Single().Findings, f => f.Advice.Contains("ExPatch"));
        File.AppendAllText(Db(root), "pv_9075.difficulty.normal.0.script_file_name=rom/script/pv_9075_hard.dsc\n");
        Assert.Contains(SongCatalogService.ScanLibrary(temp.Mods).Songs.Single().Findings, f => f.Advice.Contains("ExPatch") && f.Kind == Dependency);
    }

    [Fact]
    public void OnlyExtraSlotWithNoBaseFieldsDoesNotCreateAFalseMissingChart()
    {
        using var temp = new PackWorkspace();
        var root = Pack(temp, "Extra", 9054);
        var db = "pv_9054.song_name=Extra\npv_9054.song_file_name=rom/sound/song/pv_9054.ogg\n" +
            "pv_9054.difficulty.extreme.length=2\npv_9054.difficulty.extreme.1.attribute.extra=1\n" +
            "pv_9054.difficulty.extreme.1.script_file_name=rom/script/pv_9054_hard.dsc\n";
        File.WriteAllText(Db(root), db);
        var song = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs);
        Assert.True(Assert.Single(song.Entry.Difficulties).IsExtra);
        Assert.False(song.Has(Selection));
        File.AppendAllText(Db(root), "pv_9054.difficulty.extreme.0.level=PV_LV_07_0\n");
        Assert.True(Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs).Has(Selection));
    }

    [Fact]
    public void MetadataByItselfIsNotASongMissingItsAudioArtworkAndCharts()
    {
        using var temp = new PackWorkspace();
        var root = Pack(temp, "Metadata", 9055);
        File.AppendAllText(Db(root), "pv_9056.sudden_timing=1\npv_9057.songinfo.music_en=Test\n");
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Equal(1, Assert.Single(library.Packs).Count);
        Assert.Equal(3, library.Songs.Count);
        foreach (var song in library.Songs.Skip(1))
        {
            Assert.True(song.Has(Visibility));
            Assert.False(song.Has(Selection | Artwork));
            Assert.Contains("片段", song.Entry.AssetStatus);
        }
    }

    [Theory]
    [InlineData(0x14050921u, true)]
    [InlineData(0x15122517u, true)]
    [InlineData(0x13122519u, true)]
    [InlineData(0x15021718u, true)]
    [InlineData(0x11062018u, true)]
    [InlineData(0x14012316u, true)]
    [InlineData(0x16030121u, true)]
    [InlineData(0x12020220u, false)]
    [InlineData(0x25061313u, false)]
    [InlineData(0x43535650u, false)]
    [InlineData(0x99999999u, false)]
    [InlineData(0x15122525u, false)]
    [InlineData(0u, false)]
    public void ChartHeaderRecognizesMultipleDateStampsAndDedicatedFormats(uint signature, bool ft)
    {
        using var temp = new PackWorkspace();
        string path = Path.Combine(temp.Root, "sample.dsc");
        File.WriteAllBytes(path, BitConverter.GetBytes(signature).Concat(new byte[4]).ToArray());
        Assert.Equal(ft, ModClassifier.IsFutureToneSignature(signature));
        var recognized = ft || signature is 0x12020220 or 0x43535650 or 0x25061313;
        Assert.Equal(recognized, SongFileChecks.InspectHeader(path) == null);
    }

    [Fact]
    public void InvalidCueDoesNotConcealBrokenAudio()
    {
        using var temp = new PackWorkspace();
        var root = Pack(temp, "Cue", 9058);
        File.AppendAllText(Db(root), "pv_9058.sabi.start_time=00:14.749\npv_9058.sabi.play_time=3s\n");
        var data = File.ReadAllBytes(Audio(root, 9058));
        data[^2] ^= 1;
        File.WriteAllBytes(Audio(root, 9058), data);
        var song = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods, verifyAudio: true).Songs);
        Assert.Contains(song.Findings, finding => finding.Title.Contains("时间无效"));
        Assert.Contains(song.Findings, finding => finding.Advice.Contains("校验失败"));
    }

    [Fact]
    public void AdditionalDifficultyNeedsPluginButCanUseEnabledTargetsAudio()
    {
        using var temp = new PackWorkspace();
        var song = Pack(temp, "base", 9055);
        var chart = Pack(temp, "charts", 9055);
        File.Delete(Db(chart));
        File.Delete(Audio(chart, 9055));
        var nc = Path.Combine(chart, "rom", "nc_db.toml");
        File.WriteAllText(nc, "[[songs]]\nid=9055\n[[songs.hard]]\nstyle=\"CONSOLE\"\nscript_file_name=\"rom/script/pv_9055_hard.dsc\"");
        var result = SongCatalogService.ScanLibrary(temp.Mods);
        var extra = result.Songs.Single(item => item.Pack.Root == chart);
        Assert.True(extra.Has(Dependency));
        Assert.True(extra.Has(Visibility));
        Assert.False(extra.Has(Conflict));
        Assert.False(extra.Has(Artwork));
        Assert.Equal(Audio(song, 9055), Assert.Single(extra.Audio).Path);
        var plugin = Directory.CreateDirectory(Path.Combine(temp.Mods, "New Classics")).FullName;
        SetConfig(plugin, "dll=[\"NewClassics.dll\"]");
        File.WriteAllText(Path.Combine(plugin, "NewClassics.dll"), "Test DLL placeholder");
        var withPlugin = SongCatalogService.ScanLibrary(temp.Mods).Songs.Single(item => item.Pack.Root == chart);
        Assert.False(withPlugin.Has(Dependency));
        Assert.False(withPlugin.Has(Visibility));
        SetConfig(temp.Root, "priority=[\"base\",\"charts\"]");
        Assert.Equal(1, SongCatalogService.ScanLibrary(temp.Mods).Problems(Dependency));
    }

    [Fact]
    public void NcDetectsStyleOverflowAndCrossModSlotReplacements()
    {
        using var temp = new PackWorkspace();
        foreach (var folder in new[] { "Alpha", "Beta" })
        {
            var pack = Pack(temp, folder, 8);
            File.Delete(Db(pack));
            File.WriteAllText(Path.Combine(pack, "rom", "nc_db.toml"), "[[songs]]\nid=8\n" +
                String.Concat(Enumerable.Repeat("[[songs.extra.extreme]]\nstyle=\"MIXED\"\nscript_file_name=\"rom/script/pv_8_hard.dsc\"\n", 4)));
        }
        var library = SongCatalogService.ScanLibrary(temp.Mods);
        Assert.Contains("最多读取 3", library.Report());
        Assert.Contains("songs.ex_extreme", library.Report());
        Assert.Contains("多个包定义 New Classics", library.Report());
        Assert.All(library.Songs, entry => Assert.True(entry.Has(Conflict)));
    }

    [Fact]
    public async Task ExactExtraExtremeWithNoBaseReplacementsIsProtectedAndImportable()
    {
        using var temp = new PackWorkspace();
        var pack = temp.CreatePack("Extension", "1", 8);
        File.Delete(Audio(pack, 8));
        File.Delete(Chart(pack, 8));
        File.WriteAllText(Db(pack), "pv_008.song_name=Stock\npv_008.song_file_name=rom/sound/song/pv_008.ogg\n" +
            "pv_008.difficulty.extreme.length=2\npv_008.difficulty.extreme.0.script_file_name=rom/script/pv_008_extreme.dsc\n" +
            "pv_008.difficulty.extreme.1.attribute.extra=1\npv_008.difficulty.extreme.1.script_file_name=rom/script/pv_008_extreme_1.dsc\n");
        File.WriteAllBytes(Path.Combine(pack, "rom", "script", "pv_008_extreme_1.dsc"), new byte[] { 0x21, 9, 5, 0x14, 0, 0, 0, 0 });
        var edit = new SongEditService(Path.Combine(temp.Root, "Backups"));
        var result = await edit.ImportSongPackageAsync(pack, temp.Mods);
        Assert.True(result.Success, result.Message);
        var song = Assert.Single(SongCatalogService.ScanLibrary(temp.Mods).Songs);
        Assert.True(song.Entry.HasStockExtension);
        Assert.False(song.Entry.HasInvalidOfficialChartOverride);
        Assert.False(song.Has(Selection));
        Assert.False((await edit.DeleteSongAsync(song.Entry)).Success);
        Assert.True(File.Exists(song.Entry.DatabasePath));
    }

    [Fact]
    public async Task DeletePreservesAudioBorrowedByADifferentPack()
    {
        using var temp = new PackWorkspace();
        var source = Pack(temp, "Source", 9060);
        var borrower = Pack(temp, "Other", 9061);
        File.Delete(Audio(borrower, 9061));
        File.WriteAllText(Db(borrower), File.ReadAllText(Db(borrower)).Replace("pv_9061.ogg", "pv_9060.ogg"));
        var entries = SongCatalogService.ScanModsWithoutArtwork(temp.Mods);
        Assert.Equal(Audio(source, 9060), entries.Single(e => e.PvId == 9061).AudioPath);
        var edit = new SongEditService(Path.Combine(temp.Root, "Backups"));
        var result = await edit.DeleteSongAsync(entries.Single(e => e.PvId == 9060));
        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Audio(source, 9060)));
        Assert.False(File.Exists(Chart(source, 9060)));
        Assert.True(SongCatalogService.ScanModsWithoutArtwork(temp.Mods).Single(e => e.PvId == 9061).AudioExists);
    }

    [Fact]
    public void ScanCancellationDoesNotRewriteOrInstallAnything()
    {
        using var temp = new PackWorkspace();
        var pack = Pack(temp, "Example", 9070);
        var files = Directory.GetFiles(pack, "*", SearchOption.AllDirectories);
        Assert.Throws<OperationCanceledException>(() => SongCatalogService.ScanLibrary(temp.Mods, new CancellationToken(true)));
        Assert.Equal(files, Directory.GetFiles(pack, "*", SearchOption.AllDirectories));
    }
}
