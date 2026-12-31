using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DivaModManager.Tests;

public sealed class LoadoutPersistenceTests
{
    private static string Write(string folder, string text)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, text, new UTF8Encoding(true));
        return path;
    }

    [Fact]
    public void RenameChangesOnlyTheIntendedPriorityTokens()
    {
        using var temp = new PackWorkspace();
        const string text = "# 用户设置 🎵\r\n'priority' = [\r\n\t'包 A', # 本体\r\n" +
            "\t\"包 A/扩展\",  # 组合\r\n\t# '暂时停用',\r\n\t'D',  'Other\\Chart',\r\n] # 保留\r\n" +
            "[advanced]\r\npriority = ['包 A']\r\n";
        var path = Write(temp.Root, text);
        var before = File.ReadAllBytes(path);
        var configuration = new ModConfiguration(path);
        var next = new[] { "新包", "新包/扩展", "D", "Other\\Chart" };

        var change = configuration.SetPriority(next)!;
        change.Apply();

        Assert.Equal(text.Replace("'包 A',", "'新包',").Replace("\"包 A/扩展\"", "\"新包/扩展\""),
            File.ReadAllText(path));
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(next, new ModConfiguration(path).Priority);
        change.Undo();
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void CaseOnlyRenameAndApostropheSurviveEscapedKeyAndBlankSlots()
    {
        using var temp = new PackWorkspace();
        const string text = "\"\\u0070riority\" = [ 'a', '', 'X', 'emoji 🎵', \"\\u0043\" ] # 用户";
        var file = Write(temp.Root, text);
        var desired = new[] { "A", "Miku's\\Song", "emoji 🎵", "C" };

        new ModConfiguration(file).SetPriority(desired)!.Apply();

        Assert.Equal(text.Replace("'a'", "'A'").Replace("'X'", "\"Miku's\\\\Song\""), File.ReadAllText(file));
        Assert.Null(new ModConfiguration(file).SetPriority(desired));
    }

    [Theory]
    [InlineData("priority = [\n  # inactive\n  'Alpha' # keep this annotation\n]\n")]
    [InlineData("priority=[\r\n\t'Alpha', # keep this annotation\r\n\t# 'Skipped',\r\n]\r\n")]
    [InlineData("priority = [ 'Alpha' ] # keep this annotation")]
    [InlineData("priority=['Alpha',] # keep this annotation")]
    public void AppendingAndRemovingNeverDropsUserComments(string text)
    {
        using var temp = new PackWorkspace();
        var file = Write(temp.Root, text);
        var desired = new[] { "Alpha", "New", "Plus' pack" };

        new ModConfiguration(file).SetPriority(desired)!.Apply();

        Assert.Equal(desired, new ModConfiguration(file).Priority);
        var addedText = File.ReadAllText(file);
        Assert.Contains("'Alpha',", addedText);
        Assert.Contains("# keep this annotation", addedText);
        if (text.Contains("'Skipped'"))
            Assert.Contains("\r\n\t# 'Skipped',\r\n", addedText);
        new ModConfiguration(file).SetPriority(new[] { "Alpha", "Plus' pack" })!.Apply();

        Assert.Equal(new[] { "Alpha", "Plus' pack" }, new ModConfiguration(file).Priority);
        Assert.Contains("# keep this annotation", File.ReadAllText(file));
        Assert.DoesNotContain("New", File.ReadAllText(file));
    }

    [Fact]
    public void RemovingOneEntryKeepsItsNeighboursAndInlineComments()
    {
        using var temp = new PackWorkspace();
        const string before = "priority = [\n  'Alpha', # 第一\n  'Beta', # 第二\n  'Gamma' # 第三\n]\n";
        var file = Write(temp.Root, before);
        new ModConfiguration(file).SetPriority(new[] { "Alpha", "Gamma" })!.Apply();

        var after = File.ReadAllText(file);
        Assert.Contains("'Alpha', # 第一", after);
        Assert.Contains("# 第二", after);
        Assert.Contains("'Gamma' # 第三", after);
        Assert.DoesNotContain("Beta", after);
    }

    [Fact]
    public void EnablingAModInTheMiddleKeepsItsNeighboursInPlace()
    {
        using var temp = new PackWorkspace();
        const string text = "priority = [\r\n  'A',  # 第一\r\n  'C'   # 第三\r\n]\r\n";
        var file = Write(temp.Root, text);

        new ModConfiguration(file).SetPriority(new[] { "A", "B", "C" })!.Apply();

        Assert.Equal(text.Replace("  'C'", "  'B',\r\n  'C'"), File.ReadAllText(file));
    }

    [Fact]
    public void InsertingAMissingPriorityFieldDoesNotModifyNestedTables()
    {
        using var temp = new PackWorkspace();
        const string source = "# 已有注释\n[other]\npriority=['Nested']\n";
        var file = Write(temp.Root, source);
        var desired = new[] { @"A\B", "Author's Disc", "歌曲🎵" };

        new ModConfiguration(file).SetPriority(desired)!.Apply();

        Assert.Equal(desired, new ModConfiguration(file).Priority);
        Assert.EndsWith(source, File.ReadAllText(file));
    }

    [Fact]
    public void ReorderingRetainsTheOriginalSpellingOfExistingAliasesAndNestedEntries()
    {
        using var temp = new PackWorkspace();
        const string before = "mods='Mods'\npriority = [ './a/', 'Plugins/Sub', '.\\b', 'Other\\Nested' ] # 用户\n";
        var file = Write(temp.Root, before);
        Write(Path.Combine(temp.Mods, "A"), "enabled=true");
        Write(Path.Combine(temp.Mods, "B"), "enabled=true");
        var order = ModLoader.Read(temp.Mods, Array.Empty<Mod>(), false, null);

        ModLoader.Apply(temp.Mods, order, Array.Empty<Mod>());
        Assert.Equal(before, File.ReadAllText(file));
        order.Reverse();
        ModLoader.Apply(temp.Mods, order, Array.Empty<Mod>());

        Assert.Equal(new[] { ".\\b", "Plugins/Sub", "./a/", "Other\\Nested" }, new ModConfiguration(file).Priority);
        Assert.Equal(new[] { "B", "A" }, ModLoader.Read(temp.Mods, order, false, null).Select(row => row.name));
    }

    [Fact]
    public void ReadReturnsDisplayOnlyMetadataAndKeepsDisabledInvalidRows()
    {
        using var temp = new PackWorkspace();
        Write(temp.Root, "mods='Mods'");
        Write(Path.Combine(temp.Mods, "A"), "author = [' 夏 ', '  ', '初音']\nversion=2.70 # 版本\nenabled=false");
        Write(Path.Combine(temp.Mods, "B"), "author='铃'\nversion = 3\nenabled = 'invalid'");
        Write(Path.Combine(temp.Mods, "C"), "version=' 1.20 '\n[author]\nname = 'x'");
        var warnings = new List<string>();
        var rows = ModLoader.Read(temp.Mods, Array.Empty<Mod>(), false, warnings.Add);

        Assert.Equal("夏、初音", rows[0].Author);
        Assert.Equal("2.70", rows[0].Version);
        Assert.False(rows[0].enabled);
        Assert.False(rows[1].ValidConfig);
        Assert.False(rows[1].enabled);
        Assert.Equal("3", rows[1].Version);
        Assert.True(String.IsNullOrEmpty(rows[2].Author));
        Assert.Equal("1.20", rows[2].Version);
        Assert.Contains("启用", Assert.Single(warnings));
    }

    [Fact]
    public void DisabledLoaderIsReportedWithoutRewritingModSwitches()
    {
        using var temp = new PackWorkspace();
        const string text = "enabled = false\npriority = [ 'Demo' ]\n";
        var file = Write(temp.Root, text);
        var path = Write(Path.Combine(temp.Mods, "Demo"), "enabled=true");
        var warnings = new List<string>();

        var row = Assert.Single(ModLoader.Read(temp.Mods, null, false, warnings.Add));

        Assert.True(row.enabled);
        Assert.Contains("加载器已关闭", Assert.Single(warnings));
        Assert.Equal(text, File.ReadAllText(file));
        Assert.Equal("enabled=true", File.ReadAllText(path));
    }

    [Fact]
    public void InvalidPriorityPathCannotActivateUnlistedFoldersOrBeWrittenOver()
    {
        using var temp = new PackWorkspace();
        const string text = "priority = [\"A\", \"invalid\\u0000path\"]\n";
        var file = Write(temp.Root, text);
        var enabled = Write(Path.Combine(temp.Mods, "A"), "enabled = true");
        Write(Path.Combine(temp.Mods, "B"), "enabled = true");
        var warnings = new List<string>();

        var rows = ModLoader.Read(temp.Mods, Array.Empty<Mod>(), false, warnings.Add);

        var active = Assert.Single(rows, mod => mod.enabled);
        Assert.Equal("A", active.name);
        Assert.Contains("无效", Assert.Single(warnings));
        active.enabled = false;
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, rows, new[] { active }));
        Assert.Equal(text, File.ReadAllText(file));
        Assert.True(new ModConfiguration(enabled).Enabled);
    }

    [Fact]
    public void InvalidEncodingReportsTheReasonWithoutReplacingTheMod()
    {
        using var temp = new PackWorkspace();
        Write(temp.Root, "mods='Mods'");
        var file = Write(Path.Combine(temp.Mods, "Demo"), "");
        byte[] invalid = [0x80, 0xFF, 0xCA];
        File.WriteAllBytes(file, invalid);
        var warnings = new List<string>();

        var row = Assert.Single(ModLoader.Read(temp.Mods, null, false, warnings.Add));

        Assert.False(row.enabled);
        Assert.Contains("UTF-8", Assert.Single(warnings));
        Assert.Equal(invalid, File.ReadAllBytes(file));
    }

    [Fact]
    public void RefreshRoundTripsExtraSettingsWithoutSavingDisplayOnlyFields()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "Config.json");
        const string source = """
        {"CurrentGame":"Test","Extra":{"value":"原样保留"},"Configs":{"Test":{
          "FirstOpen":true,"LauncherOptionConverted":true,"CurrentLoadout":"Default",
          "ActiveProfile":42,"Loadouts":{"Default":[{"name":"Demo","enabled":true,"data":[1,2,3]}],
          "Other":[{"name":"Demo","enabled":false,"extra":false}]}}}}
        """;
        File.WriteAllText(path, source, new UTF8Encoding(true));
        var original = File.ReadAllBytes(path);
        Write(Path.Combine(temp.Mods, "Demo"), "enabled=true\nversion='hello'\nauthor='demo'");
        var settings = new ManagerConfigFile(path);
        var data = settings.Read();
        var game = data.Configs["Test"];
        var refreshed = ModLoader.Read(temp.Mods, game.Loadouts["Default"], false, null);
        game.Loadouts["Default"] = new ObservableCollection<Mod>(refreshed);

        settings.Save(data);

        Assert.Equal(original, File.ReadAllBytes(path));
        game.LauncherOptionIndex = 1;
        settings.Save(data);

        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        Assert.Equal("原样保留", root.GetProperty("Extra").GetProperty("value").GetString());
        var config = root.GetProperty("Configs").GetProperty("Test");
        Assert.Equal(42, config.GetProperty("ActiveProfile").GetInt32());
        var loadouts = config.GetProperty("Loadouts");
        Assert.False(loadouts.GetProperty("Other")[0].GetProperty("extra").GetBoolean());
        var row = loadouts.GetProperty("Default")[0];
        Assert.Equal(3, row.GetProperty("data").GetArrayLength());
        Assert.False(row.TryGetProperty("Author", out _));
        Assert.False(row.TryGetProperty("Version", out _));
        Assert.False(row.TryGetProperty("LoadIndex", out _));
    }
}
