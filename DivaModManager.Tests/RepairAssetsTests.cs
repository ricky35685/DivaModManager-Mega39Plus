using DivaModManager.SongPacks;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairAssetsTests
{
    private const int Pv = 9901;
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Audio(string root, string name = "pv_9901.ogg") => Path.Combine(root, "rom", "sound", "song", name);
    private static string Chart(string root) => Path.Combine(root, "rom", "script", "pv_9901_hard.dsc");
    private static string Cover(string root) => Path.Combine(root, "rom", "2d", "spr_sel_pv9901.farc");
    private static string Movie(string root, string extension = ".usm") =>
        Path.Combine(root, "rom", "movie", "pv_9901" + extension);

    private static (string Target, string Source) Setup(PackWorkspace temp, string sourceVersion = "1.2") =>
        (temp.CreatePack(Path.Combine("Mods", "Installed"), "1.2", Pv),
         temp.CreatePack(Path.Combine("Incoming", "Original"), sourceVersion, Pv));

    private static LibraryPack Scan(string root) => SongCatalogService.ScanLibrary(
        Directory.GetParent(root)!.FullName).Packs.Single(pack => pack.Root == root);

    private static IReadOnlyList<RepairAsset> Check(string target, string source) =>
        RepairAssets.Compare(Scan(target), Scan(source), default);

    [Fact]
    public void OnlyMissingOrBrokenDeclarationsAreRestoredAndComparisonNeverWrites()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp, "v1.2");
        foreach (var root in new[] { local, source })
            File.AppendAllText(Db(root),
                "pv_9901.movie_file_name=rom/movie/pv_9901.usm\n" +
                "pv_9901.another_song.length=2\npv_9901.another_song.0.name=Main\n" +
                "pv_9901.another_song.1.name=Duet\npv_9901.another_song.1.song_file_name=rom/sound/song/duet.ogg\n");
        Directory.CreateDirectory(Path.GetDirectoryName(Movie(source))!);
        File.WriteAllBytes(Movie(source), new byte[] { 67, 82, 73, 68, 0, 0, 0, 0 });
        File.Copy(Audio(source), Audio(source, "duet.ogg"));
        File.WriteAllText(Path.Combine(source, "plugin.dll"), "dummy");
        File.WriteAllText(Path.Combine(source, "rom", "script", "unrelated.dsc"), "not referenced");
        File.Delete(Chart(local));
        var invalid = File.ReadAllBytes(Audio(local));
        invalid[^2] ^= 7;
        File.WriteAllBytes(Audio(local), invalid);

        var edits = Check(local, source);

        Assert.Equal(4, edits.Count);
        Assert.Equal(new[] { Audio(source), Audio(source, "duet.ogg"), Chart(source), Movie(source) }.OrderBy(s => s),
            edits.Select(e => e.SourcePath).OrderBy(s => s));
        Assert.All(edits, edit =>
        {
            Assert.Equal(Pv, edit.PvId);
            Assert.Equal(Path.GetRelativePath(source, edit.SourcePath), edit.RelativePath);
            Assert.Contains(edit.SourcePath == Audio(source) ? "损坏" : "缺失", edit.Reason);
        });
        Assert.Equal(invalid, File.ReadAllBytes(Audio(local)));
        Assert.False(File.Exists(Chart(local)));
        Assert.False(File.Exists(Movie(local)));
    }

    [Fact]
    public void HealthyCustomFilesAndInvalidSourcesRemainUntouched()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "trimmed-end.ogg"), Audio(local), true);
        File.WriteAllText(Chart(local), "unrecognized chart revision");
        Assert.Empty(Check(local, source));

        File.Delete(Audio(local));
        File.Delete(Chart(local));
        var data = File.ReadAllBytes(Audio(source));
        data[^1] ^= 1;
        File.WriteAllBytes(Audio(source), data);
        File.WriteAllText(Chart(source), "unrecognized chart revision");
        Assert.Empty(Check(local, source));
    }

    [Fact]
    public void InvalidLocalChartAndPageTruncationAreRecoverableButUnknownAudioAndBlockedPathsAreSkipped()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        File.WriteAllBytes(Chart(local), new byte[16]);
        using (var audio = File.OpenWrite(Audio(local)))
            audio.SetLength(68);
        Assert.Equal(2, Check(local, source).Count);

        File.Delete(Chart(local));
        Directory.CreateDirectory(Chart(local));
        var unknown = File.ReadAllBytes(Audio(source));
        System.Text.Encoding.ASCII.GetBytes("OpusHead").CopyTo(unknown, 27 + unknown[26]);
        File.WriteAllBytes(Audio(local), unknown);
        Assert.Empty(Check(local, source));
    }

    [Fact]
    public void FilesUpdatedAfterScanAreRevalidatedAtComparison()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        File.Delete(Chart(local));
        File.Delete(Audio(local));
        var before = Scan(local);
        var after = Scan(source);
        Assert.Equal(2, RepairAssets.Compare(before, after, default).Count);
        File.Copy(Chart(source), Chart(local));
        File.WriteAllText(Audio(source), "quota exceeded");
        Assert.Empty(RepairAssets.Compare(before, after, default));
    }

    [Fact]
    public void ExistingFallbackMovieIsPreservedAndMissingOneKeepsTheSourceExtension()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        foreach (var root in new[] { local, source })
        {
            File.AppendAllText(Db(root), "pv_9901.movie_file_name=rom/movie/pv_9901.mp4\n");
            Directory.CreateDirectory(Path.GetDirectoryName(Movie(root))!);
            File.WriteAllBytes(Movie(root), new byte[] { 67, 82, 73, 68, 0, 0, 0, 0 });
        }
        Assert.Empty(Check(local, source));
        File.Delete(Movie(local));
        var edit = Assert.Single(Check(local, source));
        Assert.Equal(Movie(source), edit.SourcePath);
        Assert.Equal(Path.GetRelativePath(local, Movie(local)), edit.RelativePath);
    }

    [Fact]
    public void CrossPackOverrideIsNeverUsedAsARepairDestination()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        var other = temp.CreatePack(Path.Combine("Mods", "Vocals"), "1.2", Pv);
        File.Delete(Chart(other));
        File.Delete(Db(other));
        File.WriteAllBytes(Audio(other), Array.Empty<byte>());
        File.Delete(Audio(local));
        File.WriteAllText(Path.Combine(temp.Root, "config.toml"), "priority=['Vocals','Installed']");
        Assert.Equal(Audio(other), Assert.Single(Scan(local).Songs).Entry.AudioPath);
        Assert.Empty(Check(local, source));
    }

    [Fact]
    public void MatchingNamesAloneNeverRedirectFilesAcrossVersionsPvOrDifficulty()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp, "1.3");
        File.Delete(Chart(local));
        var old = Scan(local);
        Assert.Empty(RepairAssets.Compare(old, Scan(source), default));
        File.WriteAllText(Path.Combine(source, "config.toml"), "name='Example'\nversion='1.2'\ninclude=['.']");
        File.WriteAllText(Db(source), File.ReadAllText(Db(source)).Replace("pv_9901.", "pv_9902."));
        Assert.Empty(Check(local, source));
        File.WriteAllText(Db(source), File.ReadAllText(Db(local)).Replace("difficulty.hard", "difficulty.easy"));
        Assert.Empty(Check(local, source));
        var duplicate = Scan(local);
        duplicate.Songs.Add(duplicate.Songs[0]);
        File.Copy(Db(local), Db(source), true);
        Assert.Empty(RepairAssets.Compare(duplicate, Scan(source), default));
        Assert.Single(Check(local, source));
        Assert.Throws<OperationCanceledException>(() =>
            RepairAssets.Compare(old, Scan(source), new CancellationToken(true)));
    }

    [Fact]
    public void TraversalAlternateStreamsNonMediaAndGameAssetsAreExcluded()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        File.Delete(Audio(local));
        var target = Scan(local);
        var from = Scan(source);
        var a = Assert.Single(target.Songs).Entry;
        var b = Assert.Single(from.Songs).Entry;
        var valid = b.AudioReference;
        foreach (var unsafeName in new[] { "../pv_9901.ogg", "rom/../rom/sound/song/pv_9901.ogg",
                     "rom/sound/song/file:stream.ogg", "game://rom/sound/song/pv_9901.ogg", "rom/plugin.dll" })
        {
            a.AudioReference = b.AudioReference = unsafeName;
            Assert.Empty(RepairAssets.Compare(target, from, default));
        }
        a.AudioReference = b.AudioReference = valid;
        a.AudioPath = "game://" + valid;
        Assert.Empty(RepairAssets.Compare(target, from, default));
    }

    [Fact]
    public void MountedSubdirectoriesAreKeptInTheRelativePath()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        foreach (var root in new[] { local, source })
        {
            Directory.CreateDirectory(Path.Combine(root, "A"));
            SongEditService.MovePackageDirectory(Path.Combine(root, "rom"), Path.Combine(root, "A", "rom"));
            File.WriteAllText(Path.Combine(root, "config.toml"), "version='1.2'\ninclude=['A']");
        }
        File.Delete(Chart(Path.Combine(local, "A")));
        var edit = Assert.Single(Check(local, source));
        Assert.Equal(Chart("A"), edit.RelativePath);
    }

    [Fact]
    public void IndividualArchiveMayBeRecoveredWithoutReplacingSharedOrWorkingPictures()
    {
        using var temp = new PackWorkspace();
        var (local, source) = Setup(temp);
        WriteCover(source, "SPR_SEL_PV9901_SONG_JK9901");
        var shared = Path.Combine(source, "rom", "2d", "spr_sel_pvtmb.farc");
        File.Copy(Cover(source), shared);
        var missing = Assert.Single(Check(local, source));
        Assert.Equal(Cover(source), missing.SourcePath);
        Assert.Contains("缺失", missing.Reason);
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(local))!);
        File.WriteAllBytes(Cover(local), Array.Empty<byte>());
        var corrupt = Assert.Single(Check(local, source));
        Assert.Contains("损坏", corrupt.Reason);

        WriteCover(local, 1, "SPR_SEL_PV9901_SONG_JK9901");
        Assert.Single(Check(local, source));
        WriteCover(local, "SPR_SEL_PV9901_SONG_BG9901");
        Assert.Empty(Check(local, source));
        File.Delete(Cover(local));
        WriteCover(source, "SPR_SEL_PV9901_SONG_JK9901", "SPR_SEL_PV9902_SONG_BG9902");
        Assert.Empty(Check(local, source));
        WriteCover(source, "SPR_SEL_PV9902_SONG_JK9901");
        Assert.Empty(Check(local, source));
        File.WriteAllText(Cover(source), "not an image");
        Assert.Empty(Check(local, source));
    }

    private static void WriteCover(string root, params string[] labels) => WriteCover(root, 0, labels);

    private static void WriteCover(string root, uint textureIndex, params string[] labels)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Cover(root))!);
        using var set = new SpriteSet();
        set.TextureSet.Textures.Add(new Texture(8, 8, TextureFormat.RGBA8));
        foreach (var label in labels)
            set.Sprites.Add(new Sprite { Name = label, TextureIndex = textureIndex, X = 0, Y = 0, Width = 8, Height = 8 });
        using var stream = new MemoryStream();
        set.Save(stream, true);
        stream.Position = 0;
        using var archive = new FarcArchive { IsCompressed = true };
        archive.Add("spr_sel_pv9901.bin", stream, true, ConflictPolicy.Replace);
        archive.Save(Cover(root));
    }
}
