using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairCuesTests
{
    private static string Db(string root) => Path.Combine(root, "rom", "mod_pv_db.txt");
    private static string AudioPath(string root, int id) => Path.Combine(root, "rom", "sound", "song", $"pv_{id}.ogg");
    private static LibraryPack Scan(PackWorkspace temp, bool deep = false) =>
        Assert.Single(SongCatalogService.ScanLibrary(temp.Mods, verifyAudio: deep).Packs);

    [Fact]
    public void OnlySelectedPvsChangeAndEachDatabaseGetsOneUndoableEdit()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9050, 9051, 9052, 9053);
        var db = Db(root);
        File.AppendAllText(db, "pv_9050.sabi.start_time=1.25\npv_9051.sabi.start_time=0.75\n" +
            "pv_9051.sabi.play_time=2.5\npv_9052.sabi.play_time=3\npv_9053.sabi.start_time=0.123\n");
        var original = File.ReadAllBytes(db);
        var pack = Scan(tmp);
        var choices = RepairCues.Options(pack, default);
        Assert.Equal(new[] { 9050, 9051, 9052 }, choices.Select(c => c.PvId));
        var change = Assert.Single(RepairCues.Prepare(pack, choices.Take(2).ToArray(), default));
        Assert.Equal(Path.GetFullPath(db), change.Path);
        Assert.Equal(original, File.ReadAllBytes(db));
        Assert.Equal(original, change.Before);
        var expected = Encoding.UTF8.GetString(original).Replace("start_time=1.25", "start_time=0")
            .Replace("play_time=2.5", "play_time=0.25");
        Assert.Equal(expected, Encoding.UTF8.GetString(change.After));
        change.Apply();
        var checkedPack = Scan(tmp, true);
        Assert.Equal(9052, Assert.Single(RepairCues.Options(checkedPack, default)).PvId);
        Assert.Equal(9052, Assert.Single(checkedPack.Songs, s => s.Has(SongConcern.Selection)).Entry.PvId);
        change.Undo();
        Assert.Equal(original, File.ReadAllBytes(db));
    }

    [Fact]
    public void UsesShortestDeclaredVoiceAndLeavesInactiveVoicesAlone()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9080);
        var main = AudioPath(root, 9080);
        var alt = Path.Combine(Path.GetDirectoryName(main)!, "duet.ogg");
        File.Copy(main, alt);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "trimmed-end.ogg"), main, true);
        File.AppendAllText(Db(root), "pv_9080.sabi.start_time=0.125\npv_9080.sabi.play_time=12\n" +
            "pv_9080.another_song.length=2\npv_9080.another_song.0.song_file_name=rom/sound/song/pv_9080.ogg\n" +
            "pv_9080.another_song.1.song_file_name=rom/sound/song/duet.ogg\n" +
            "pv_9080.another_song.2.song_file_name=rom/sound/song/unavailable.ogg\n");
        var pack = Scan(tmp, true);
        var option = Assert.Single(RepairCues.Options(pack, default));
        Assert.Contains("duet.ogg", option.Detail);
        Assert.Equal("时长 0.875", option.After);
        var change = Assert.Single(RepairCues.Prepare(pack, new[] { option }, default));
        change.Apply();
        Assert.False(Assert.Single(Scan(tmp, true).Songs).Has(SongConcern.Selection));
        Assert.Contains("pv_9080.sabi.start_time=0.125\npv_9080.sabi.play_time=0.875", File.ReadAllText(Db(root)));
        using var unlocked = File.Open(alt, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(65001, true)]
    [InlineData(65001, false)]
    [InlineData(1200, true)]
    [InlineData(1201, true)]
    [InlineData(12000, true)]
    [InlineData(12001, true)]
    public void PreservesEncodingSpacingCommentsAliasesAndMixedLineEndings(int codePage, bool bom)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/mixed", "1", 9054);
        var db = Db(root);
        var enc = bom ? Encoding.GetEncoding(codePage) : new UTF8Encoding(false);
        var text = File.ReadAllText(db) + "# 曲包注释\r\n// pv_9054.sabi.play_time=56\r" +
            "  pv_09054.SABI.START_TIME  =  0.12500  # 原始起点\r\n" +
            "pv_9054.sabi.play_time\t= \t12.34 \t// clip\npv_9054.sabi.other=ok";
        File.WriteAllText(db, text, enc);
        var pack = Scan(tmp);
        var option = Assert.Single(RepairCues.Options(pack, default));
        var change = Assert.Single(RepairCues.Prepare(pack, new[] { option }, default));
        var expected = text.Replace("12.34", "0.875");
        Assert.Equal(enc.GetPreamble().Concat(enc.GetBytes(expected)), change.After);
        change.Apply();
        var result = Scan(tmp, true);
        var song = Assert.Single(result.Songs);
        Assert.Equal("0.12500", song.Entry.PreviewStart);
        Assert.Equal("0.875", song.Entry.PreviewLength);
        Assert.DoesNotContain(song.Findings, f => f.Title.Contains("选歌"));
    }

    [Theory]
    [InlineData("0.5", "0.75", null, null)]
    [InlineData("0", "1.2501", null, "1")]
    [InlineData("1", "0.5", "0", null)]
    [InlineData("0.375", "0.625", null, null)]
    [InlineData("0.25", "-3", null, "0.75")]
    [InlineData("-1", "0.75", "0", null)]
    [InlineData("NaN", "Infinity", "0", "1")]
    [InlineData("00:00.25", "0.5s", "0.25", "0.5")]
    [InlineData("00:00.9999", "0", "0.999", null)]
    [InlineData("0", "0", null, null)]
    [InlineData("0.9999", "1", null, null)]
    public void MatchesDeepCheckToleranceAndLeavesValidValuesUntouched(string start, string length,
        string? newStart, string? newLength)
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060);
        File.AppendAllText(Db(root), $"pv_9060.sabi.start_time={start}\npv_9060.sabi.play_time={length} ; length");
        var pack = Scan(tmp);
        var choices = RepairCues.Options(pack, default);
        if (newStart == null && newLength == null)
        {
            Assert.Empty(choices);
            return;
        }
        var option = Assert.Single(choices);
        Assert.Equal(newStart, option.NewStart);
        Assert.Equal(newLength, option.NewLength);
        var change = Assert.Single(RepairCues.Prepare(pack, choices, default));
        change.Apply();
        var song = Assert.Single(Scan(tmp, true).Songs);
        Assert.Equal(newStart ?? start, song.Entry.PreviewStart);
        Assert.Equal(newLength ?? length, song.Entry.PreviewLength);
        Assert.DoesNotContain(song.Findings, f => f.Title.Contains("选歌"));
    }

    [Fact]
    public void SkipsCorruptionMissingAlternatesAndDuplicateFieldsButStillOffersOtherPvs()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060, 9061, 9062, 9063);
        var bytes = File.ReadAllBytes(AudioPath(root, 9060));
        bytes[^2] ^= 1;
        File.WriteAllBytes(AudioPath(root, 9060), bytes);
        File.AppendAllText(Db(root), "pv_9060.sabi.start_time=9\n" +
            "pv_9061.another_song.0.song_file_name=rom/sound/song/missing.ogg\npv_9061.sabi.start_time=9\n" +
            "pv_9062.sabi.start_time=2\npv_09062.sabi.start_time=4\npv_9063.sabi.start_time=3");
        foreach (var deep in new[] { false, true })
        {
            var pack = Scan(tmp, deep);
            var option = Assert.Single(RepairCues.Options(pack, default));
            Assert.Equal(9063, option.PvId);
        }
    }

    [Fact]
    public void TwoDatabasesWithSameIdOnlyChangeWhenTheirOwnEntryIsSelected()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060);
        var legacy = Db(root);
        var modern = Path.Combine(root, "rom", "mod_nc_pv_db.txt");
        File.AppendAllText(legacy, "pv_9060.sabi.play_time=9#legacy");
        File.WriteAllText(modern, File.ReadAllText(legacy).Replace("9#legacy", "4;modern"));
        var pack = Scan(tmp);
        var options = RepairCues.Options(pack, default);
        Assert.Equal(2, options.Count);
        var one = Assert.Single(RepairCues.Prepare(pack,
            options.Where(o => o.Database == Path.GetFullPath(modern)).ToArray(), default));
        Assert.Equal(Path.GetFullPath(modern), one.Path);
        Assert.EndsWith("sabi.play_time=1;modern", Encoding.UTF8.GetString(one.After));
        var both = RepairCues.Prepare(pack, options, default);
        Assert.Equal(2, both.Count);
        Assert.EndsWith("sabi.play_time=1#legacy",
            Encoding.UTF8.GetString(both.Single(c => c.Path == Path.GetFullPath(legacy)).After));
    }

    [Fact]
    public void NeverChangesCueOfPackWhoseMediaComesFromAnotherMod()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060);
        var other = tmp.CreatePack("Mods/audio", "1");
        File.Move(AudioPath(root, 9060), AudioPath(other, 9060));
        File.AppendAllText(Db(root), "pv_9060.sabi.start_time=9");
        var pack = SongCatalogService.ScanLibrary(tmp.Mods).Packs.Single(p => p.Root == Path.GetFullPath(root));
        var entry = Assert.Single(pack.Songs).Entry;
        Assert.Equal(Path.GetFullPath(AudioPath(other, 9060)), entry.AudioPath);
        Assert.Empty(RepairCues.Options(pack, default));
    }

    [Fact]
    public void RefusesForgedDuplicateOutOfDateOrCancelledSelectionsWithoutWritingAnything()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060);
        var db = Db(root);
        File.AppendAllText(db, "pv_9060.sabi.start_time=9");
        var bytes = File.ReadAllBytes(db);
        var pack = Scan(tmp);
        var choices = RepairCues.Options(pack, default);
        var item = Assert.Single(choices);
        Assert.Empty(RepairCues.Prepare(pack, Array.Empty<RepairCue>(), default));
        Assert.Throws<OperationCanceledException>(() => RepairCues.Options(pack, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => RepairCues.Prepare(pack, choices, new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => RepairCues.Prepare(pack, new[] { item, item }, default));
        Assert.Throws<InvalidDataException>(() => RepairCues.Prepare(pack, new[] { item with { NewStart = "0\nbad=1" } }, default));
        Assert.Throws<InvalidDataException>(() => RepairCues.Prepare(pack,
            new[] { item with { Database = Path.Combine(tmp.Root, "config.toml") } }, default));
        var audio = AudioPath(root, 9060);
        File.SetLastWriteTimeUtc(audio, DateTime.UtcNow.AddDays(-1));
        Assert.Throws<InvalidDataException>(() => RepairCues.Prepare(pack, choices, default));
        Assert.Equal(bytes, File.ReadAllBytes(db));
        var updated = RepairCues.Options(pack, default);
        File.AppendAllText(db, "\n# changed");
        Assert.Throws<InvalidDataException>(() => RepairCues.Prepare(pack, updated, default));
        Assert.Empty(RepairCues.Options(pack, default));
        Assert.EndsWith("# changed", File.ReadAllText(db));
    }

    [Fact]
    public void NonNumericValueWithCommentRemainsInvalidDuringScanAndMalformedBytesAreSkipped()
    {
        using var tmp = new PackWorkspace();
        var root = tmp.CreatePack("Mods/sample", "1", 9060);
        File.AppendAllText(Db(root), "pv_9060.sabi.start_time=bad # invalid\n");
        var pack = Scan(tmp);
        Assert.Contains(pack.Songs.Single().Findings, f => f.Title == "选歌试听时间无效");
        using (var stream = File.Open(Db(root), FileMode.Append)) stream.WriteByte(0xff);
        Assert.Empty(RepairCues.Options(Scan(tmp), default));
    }
}
