using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongLibraryUiTests
{
    [Fact]
    public void DifficultyLabelsUseTheSameKeysAndOrderAsFilters()
    {
        var names = new[] { "简单", "普通", "困难", "极限", "安可", "追加简单", "追加普通", "追加困难", "追加极限", "追加安可" };
        Assert.Equal(names.Length, SongDifficulty.KnownNames.Count);
        for (var i = 0; i < names.Length; i++)
        {
            var key = SongDifficulty.KnownNames[i];
            var difficulty = new SongDifficulty { NormalizedName = key, NumericLevel = 8.5m };
            var entry = new SongEntry { Difficulties = new[] { difficulty } };
            Assert.Equal(i, SongDifficulty.OrderOf(key));
            Assert.Equal(names[i], SongDifficulty.NameForDisplay(key.ToUpperInvariant()));
            Assert.StartsWith(names[i] + "（★ 8.5", entry.DifficultiesDisplay);
            Assert.True(SongManagerWindow.MatchesDifficultyFilters(entry, key, 8.5m, false));
            Assert.Contains(names[i], entry.SearchText);
            Assert.Contains(key, entry.SearchText);
            Assert.Contains(key.Replace('_', ' '), entry.SearchText);
        }
    }

    [Theory]
    [InlineData("ARCADE", "街机")]
    [InlineData("CONSOLE", "主机")]
    [InlineData("MIXED", "混合")]
    public void ChartStyleIsLocalizedWithoutLosingAuthorOrEnglishSearch(string key, string label)
    {
        var chart = new SongDifficulty
        {
            NormalizedName = "ex_extreme", NumericLevel = 10m, Style = key, Charter = "Charter X"
        };
        var song = new SongEntry
        {
            SongName = "Untranslated Title",
            SongNameEnglish = "Other Title",
            SongNameReading = "読み",
            Format = SongFormat.LegacyWithNewClassics,
            Difficulties = new[] { chart }
        };
        Assert.Equal($"追加极限（★ 10，{label}，Charter X）", chart.DisplayName);
        Assert.Equal(key, chart.Style);
        Assert.Equal("传统与新经典谱面", song.FormatDisplayName);
        foreach (var term in new[] { "Charter X", "Untranslated Title", "Other Title", "読み", label, key,
            "追加极限", "ex_extreme", "ex extreme", "Legacy + New Classics", "新经典谱面" })
            Assert.Contains(term, song.SearchText);
        Assert.Same(song.SearchText, song.SearchText);
    }

    [Fact]
    public void CustomLabelsAndResolvedSourcesSurviveIndexing()
    {
        var entry = new SongEntry
        {
            IsSongPatch = true,
            IsMega39PlusOfficialPvId = true,
            Format = SongFormat.Legacy,
            Difficulties = new[] { new SongDifficulty { NormalizedName = "Custom_Chart", Style = "作者自定义" } },
            PatchSources = new[] { new SongSourcePath { ModName = "补丁来源", SourcePath = @"Example\mod_pv_db.txt" } }
        };
        Assert.Equal("官曲补丁", entry.FormatDisplayName);
        Assert.Contains("Official Song Patch", entry.SearchText);
        Assert.Contains("补丁来源", entry.SearchText);
        Assert.Contains(@"Example\mod_pv_db.txt", entry.SearchText);
        Assert.Contains("Custom_Chart", entry.DifficultiesDisplay);
        Assert.Contains("作者自定义", entry.DifficultiesDisplay);
    }

    [Fact]
    public void SongSearchIncludesTranslatedDifficultyAndUnchangedDatabaseKeyAfterScan()
    {
        using var workspace = new PackWorkspace();
        var root = workspace.CreatePack(Path.Combine("Mods", "Sample"), "1.0", 92041);
        var db = Path.Combine(root, "rom", "mod_pv_db.txt");
        var original = File.ReadAllText(db);
        var song = Assert.Single(SongCatalogService.ScanLibrary(workspace.Mods).Songs);
        Assert.Contains("传统谱面", song.SearchText);
        Assert.Contains("Legacy", song.SearchText);
        Assert.Contains("困难", song.SearchText);
        Assert.Contains("hard", song.SearchText);
        Assert.Equal("hard", Assert.Single(song.Entry.Difficulties).NormalizedName);
        Assert.Equal(original, File.ReadAllText(db));
    }
}
