using System.IO.Compression;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PackPlaylistTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string Audio(string root, string name) => Path.Combine(root, "rom", "sound", "song", name + ".ogg");
    private static void Pulse(string root, string name) => File.Copy(Fixture("calibration.ogg"), Audio(root, name), true);
    private static string[] Workspaces(PackWorkspace temp) => Directory.GetDirectories(temp.Root, ".dmm-song-preview-*");

    [Fact]
    public void BundledSevenZipExtractsSongFromSolidArchive()
    {
        using var archive = ZipExtractor.OpenSevenZip(Fixture("preview-solid.7z"));
        var audio = Assert.Single(archive.Entries, entry => Path.GetFileName(entry.FileName) == "pv_9880.wav");
        using var output = new MemoryStream();
        audio.Extract(output);
        Assert.Equal(1644, output.Length);
        Assert.True(output.GetBuffer().AsSpan(0, 4).SequenceEqual("RIFF"u8));
    }

    [Fact]
    public void ReadsDisabledPackWithNamedVoicesSearchAndActiveArrayLengths()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("Mods/pack", "2.0", 9901, 9902);
        File.WriteAllBytes(Audio(root, "pv_9902"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(root, "config.toml"), "name=\"Sample\"\nversion=\"2.0\"\nenabled=false\ninclude=[\".\"]");
        File.AppendAllText(Db(root),
            "pv_9901.song_name_en=Blue Sky\npv_9901.song_name_reading=aozora\npv_9901.songinfo.music=Tester\n" +
            "pv_9901.difficulty.hard.0.level=PV_LV_07_5\npv_9901.another_song.length=2\n" +
            "pv_9901.another_song.0.name=主唱\npv_9901.another_song.1.name=合唱\n" +
            "pv_9901.another_song.1.song_file_name=rom/sound/song/duo.ogg\n" +
            "pv_9901.another_song.2.song_file_name=rom/sound/song/unused.ogg\n");
        foreach (var name in new[] { "pv_9901", "duo", "unused", "pv_9999" })
            Pulse(root, name);
        using var playlist = PackPlaylist.Open(root, temp.Mods, null, default);
        Assert.Equal("Sample", playlist.Title);
        Assert.Equal("2.0", playlist.Version);
        Assert.False(playlist.Compared);
        Assert.Equal(new[] { 9901, 9902 }, playlist.Tracks.Select(t => t.Id));
        var track = playlist.Tracks[0];
        Assert.Equal("Test 9901", track.Title);
        Assert.Equal(new[] { "主唱", "合唱" }, track.Files.Select(f => f.Label));
        Assert.Contains("7.5", track.Difficulty);
        foreach (var query in new[] { " aozora ", "合唱", "tester", "blue sky", "9901" })
            Assert.True(track.Matches(query), query);
        Assert.False(track.Matches("unused"));
        Assert.False(playlist.Tracks[1].CanPlay);
        Assert.Empty(Workspaces(temp));
    }

    [Fact]
    public void DoesNotBorrowInstalledAudioOrCountAnUnregisteredChartWhenComparing()
    {
        using var temp = new PackWorkspace();
        var old = temp.CreatePack("Mods/old", "1", 9901, 9902);
        Pulse(old, "pv_9901");
        var root = temp.CreatePack("incoming", "2", 9901, 9903);
        File.Delete(Audio(root, "pv_9901"));
        File.WriteAllText(Path.Combine(root, "rom", "script", "pv_9904_hard.dsc"), "draft");
        File.Move(Db(root), Path.Combine(root, "rom", "mod_nc_pv_db.txt"));
        File.WriteAllText(Path.Combine(root, "rom", "nc_db.toml"),
            "[[songs]]\nid=9903\n[[songs.hard]]\nstyle=\"MIXED\"\nscript_file_name=\"rom/script/pv_9903_hard.dsc\"");
        using var playlist = PackPlaylist.Open(root, temp.Mods, old, default);
        Assert.True(playlist.Compared);
        Assert.Equal(1, playlist.Removed);
        Assert.Equal(2, playlist.Tracks.Count);
        Assert.False(playlist.Tracks[0].CanPlay);
        Assert.Equal(9903, Assert.Single(playlist.Tracks, t => t.Added).Id);
    }

    [Fact]
    public void ZipReadsMetadataFirstAndOnlyExpandsTheChosenAudioForPlayback()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("incoming", "1", 9901);
        Pulse(root, "pv_9901");
        File.WriteAllText(Path.Combine(root, "ignore.dll"), "ignored");
        File.WriteAllText(Path.Combine(root, "rom", "movie.mp4"), "ignored");
        var file = Path.Combine(temp.Root, "test.zip");
        ZipFile.CreateFromDirectory(root, file);
        var bytes = File.ReadAllBytes(file);
        using (var playlist = PackPlaylist.Open(file, temp.Mods, null, default))
        {
            var audio = Assert.Single(Assert.Single(playlist.Tracks).Files);
            var extracted = Assert.Single(Workspaces(temp));
            var files = Directory.GetFiles(extracted, "*", SearchOption.AllDirectories);
            Assert.Equal(2, files.Length);
            Assert.False(File.Exists(audio.Path));
            using (var decoder = new PreviewDecoder(audio, default))
            {
                Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
                Assert.Equal(64, decoder.Read(new float[64], 0, 64));
            }
            Assert.Equal(2, Directory.GetFiles(extracted, "*", SearchOption.AllDirectories).Length);
        }
        Assert.Empty(Workspaces(temp));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("preview-solid.7z")]
    [InlineData("preview-store.rar")]
    public void SequentialArchivesSkipMoviesAndKeepAudioForPreview(string name)
    {
        using var temp = new PackWorkspace();
        using (var playlist = PackPlaylist.Open(Fixture(name), temp.Mods, null, default))
        {
            var track = Assert.Single(playlist.Tracks);
            Assert.Equal(9880, track.Id);
            var audio = Assert.Single(track.Files);
            Assert.True(File.Exists(audio.Path));
            var extracted = Assert.Single(Workspaces(temp));
            Assert.Empty(Directory.GetFiles(extracted, "*.mp4", SearchOption.AllDirectories));
            using var decoder = new PreviewDecoder(audio, default);
            Assert.Equal(TimeSpan.FromMilliseconds(100), decoder.Duration);
        }
        Assert.Empty(Workspaces(temp));
    }

    [Fact]
    public void ChangingZipAfterReadingMetadataInvalidatesDeferredMembers()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("incoming", "1", 9901);
        Pulse(root, "pv_9901");
        var file = Path.Combine(temp.Root, "changed.zip");
        ZipFile.CreateFromDirectory(root, file);
        using var playlist = PackPlaylist.Open(file, temp.Mods, null, default);
        var audio = Assert.Single(Assert.Single(playlist.Tracks).Files);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
        Assert.Throws<InvalidDataException>(() => audio.Open(default));
    }

    [Fact]
    public void PreviewArchiveIndexesSelectedArtworkOnlyAndDefersZipEntries()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.Root, "test.zip");
        using (ZipFile.Open(file, ZipArchiveMode.Create)) { }
        using var archive = new PreviewArchive(file, temp.Mods);
        string Art(string name) => Path.Combine(archive.Workspace, "rom", "2d", name);
        Assert.True(archive.ShouldExtract(Art("spr_sel_pv9901.farc"), 96));
        Assert.True(archive.ShouldExtract(Art("spr_sel_pvtmb_pack.farc"), 96));
        Assert.True(archive.ShouldExtract(Art("mod_spr_db.bin"), 96));
        Assert.False(archive.ShouldExtract(Art("spr_sel_pv9902.farc"), 0));
        Assert.False(archive.ShouldExtract(Art("spr_sel_pv9903.farc"), 129L * 1024 * 1024));
        Assert.False(archive.ShouldExtract(Art("spr_module.farc"), 96));
        Assert.False(archive.ShouldExtract(Path.Combine(archive.Workspace, "spr_sel_pv9904.farc"), 96));
        Assert.False(archive.ShouldExtract(Art("spr_sel_pv9905.farc"), 96, "member"));
        Assert.Throws<InvalidDataException>(() => archive.ShouldExtract(Art("SPR_SEL_PV9905.FARC"), 96, "other"));
    }

    [Fact]
    public void CorruptOptionalArtDoesNotPreventZipAudioPlayback()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("incoming", "1", 9901);
        Pulse(root, "pv_9901");
        var art = Directory.CreateDirectory(Path.Combine(root, "rom", "2d")).FullName;
        File.WriteAllText(Path.Combine(art, "mod_spr_db.bin"), "invalid");
        File.WriteAllText(Path.Combine(art, "spr_sel_pv9901.farc"), "invalid");
        var file = Path.Combine(temp.Root, "test.zip");
        ZipFile.CreateFromDirectory(root, file);
        using (var playlist = PackPlaylist.Open(file, temp.Mods, null, default))
        {
            var track = Assert.Single(playlist.Tracks);
            Assert.Null(playlist.ReadCover(track.Entry, default));
            using var decoder = new PreviewDecoder(Assert.Single(track.Files), default);
            Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
        }
        Assert.Empty(Workspaces(temp));
    }

    [Fact]
    public void MultiplePackagesAreKeptSeparateAndNotComparedAsOneUpdate()
    {
        using var temp = new PackWorkspace();
        var old = temp.CreatePack("Mods/old", "1", 9902);
        temp.CreatePack("bundle/pack1", "1", 9901);
        temp.CreatePack("bundle/pack2", "2", 9901);
        var file = Path.Combine(temp.Root, "bundle.zip");
        ZipFile.CreateFromDirectory(Path.Combine(temp.Root, "bundle"), file);
        using var playlist = PackPlaylist.Open(file, temp.Mods, old, default);
        Assert.True(playlist.MultiplePacks);
        Assert.False(playlist.Compared);
        Assert.Equal(2, playlist.Tracks.Count);
    }

    [Theory]
    [InlineData("../untrusted.dll")]
    [InlineData("rom/sound/song/PV_9901.OGG")]
    public void RejectsEscapesAndDuplicateAudioAndCleansUpAfterFailure(string name)
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("incoming", "1", 9901);
        Pulse(root, "pv_9901");
        var file = Path.Combine(temp.Root, "test.zip");
        ZipFile.CreateFromDirectory(root, file);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
            zip.CreateEntryFromFile(Fixture("calibration.ogg"), name);
        Assert.Throws<InvalidDataException>(() => PackPlaylist.Open(file, temp.Mods, null, default));
        Assert.Empty(Workspaces(temp));
        Assert.False(File.Exists(Path.Combine(temp.Root, "untrusted.dll")));
    }

    [Fact]
    public void RejectsTruncatedOrOverlongEntriesAndSupportsCancellation()
    {
        foreach (var expected in new[] { 1, 3 })
            Assert.Throws<InvalidDataException>(() =>
                PreviewArchive.Copy(new MemoryStream(new byte[2]), Stream.Null, expected, default));
        using var temp = new PackWorkspace();
        var token = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() =>
            PackPlaylist.Open(Fixture("preview-solid.7z"), temp.Mods, null, token));
        Assert.Empty(Workspaces(temp));
    }
}
