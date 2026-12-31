using System.Text;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModConfigurationTests
{
    private static string Write(string folder, string contents)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, contents, new UTF8Encoding(true));
        return path;
    }

    [Fact]
    public void ReadingPortableSettingsDoesNotResetOlderLauncherChoiceOrSavedLoadouts()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "Config.json");
        const string json = "{\"CurrentGame\":\"Test\",\"Configs\":{\"Test\":{\"FirstOpen\":true,\"LauncherOption\":true," +
            "\"CurrentLoadout\":\"Songs\",\"Loadouts\":{\"Songs\":[{\"name\":\"Song\",\"enabled\":true}]}}}}";
        File.WriteAllText(path, json, new UTF8Encoding(true));
        var settings = new ManagerConfigFile(path);
        var config = settings.Read();
        Assert.Equal(json, File.ReadAllText(path));
        Assert.True(config.Configs["Test"].LauncherOptionConverted);
        Assert.Equal(1, config.Configs["Test"].LauncherOptionIndex);
        settings.Save(config);
        Assert.True(Assert.Single(new ManagerConfigFile(path).Read().Configs["Test"].Loadouts["Songs"]).enabled);
        File.WriteAllText(path, "external new configuration");
        config.Width = 1111;
        Assert.Throws<IOException>(() => settings.Save(config));
        Assert.Equal("external new configuration", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Configs\":{\"Test\":null},\"CurrentGame\":\"Test\"}")]
    public void FailingToLoadAConfigPreventsAutomaticOverwrite(string data)
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "Config.json");
        File.WriteAllText(path, data);
        var settings = new ManagerConfigFile(path);
        Assert.True(Record.Exception(() => settings.Read()) is System.Text.Json.JsonException or InvalidDataException);
        Assert.False(settings.Loaded);
        Assert.Throws<InvalidDataException>(() => settings.Save(new Config()));
        Assert.Equal(data, File.ReadAllText(path));
    }

    [Fact]
    public void ReadingAllRowsRespectsActualPriorityAndNeverRewritesAuthorsFiles()
    {
        using var temp = new PackWorkspace();
        var files = new[]
        {
            Write(temp.Root, "# loaded by DML\nmods='Mods'\npriority=['B', 'A', 'D']\n"),
            Write(Path.Combine(temp.Mods, "A"), "include=['Base','DLC']\n"),
            Write(Path.Combine(temp.Mods, "B"), "dll=['Extension.dll']\n"),
            Write(Path.Combine(temp.Mods, "C"), "enabled=true\ninclude=['.']\n"),
            Write(Path.Combine(temp.Mods, "D"), "enabled=false\ninclude=['.']\n"),
            Write(Path.Combine(temp.Mods, "E"), "include=[\n"),
            Write(Path.Combine(temp.Mods, "F"), "")
        };
        var before = files.Select(path => (File.ReadAllText(path), File.GetLastWriteTimeUtc(path))).ToArray();
        var saved = new[] { new Mod { name = "A", enabled = false }, new Mod { name = "C", enabled = true } };
        var warnings = new List<string>();
        var read = ModLoader.Read(temp.Mods, saved, false, warnings.Add);
        Assert.Equal(new[] { "B", "A" }, read.Where(m => m.enabled).Select(m => m.name));
        Assert.Equal(2, warnings.Count);
        Assert.Equal(before, files.Select(path => (File.ReadAllText(path), File.GetLastWriteTimeUtc(path))));
    }

    [Fact]
    public void EnablingPreservesBOMCommentsIncludesAndNestedValues()
    {
        using var temp = new PackWorkspace();
        const string original = "# Song 👋\r\n'enabled' = false  # original\r\ninclude = ['Base', 'DLC']\r\n[options]\r\nenabled=false\r\n";
        var file = Write(Path.Combine(temp.Mods, "Demo"), original);
        var config = new ModConfiguration(file);
        Assert.False(config.Enabled);
        Assert.Null(config.SetEnabled(false));
        var change = config.SetEnabled(true);
        change.Apply();
        Assert.True(new ModConfiguration(file).Enabled);
        Assert.Equal(original.Replace("= false  #", "= true  #"), File.ReadAllText(file));
        Assert.True(File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        change.Undo();
        Assert.Equal(original, File.ReadAllText(file));
    }

    [Fact]
    public void DisablingPluginWithoutAnEnabledFieldDoesNotMountItsFiles()
    {
        using var temp = new PackWorkspace();
        var file = Write(Path.Combine(temp.Mods, "D"), "# comment\ndll=['NewClassics.dll']\n[sub]\nenabled=true\n");
        var config = new ModConfiguration(file);
        Assert.True(config.Enabled);
        Assert.Null(config.SetEnabled(true));
        config.SetEnabled(false).Apply();
        Assert.Equal("enabled = false\n# comment\ndll=['NewClassics.dll']\n[sub]\nenabled=true\n", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n  ")]
    [InlineData("enabled=2")]
    [InlineData("include=[oops")]
    [InlineData("enabled = 'false'")]
    public void UnexpectedValuesAreNotReplacedByDefaults(string text)
    {
        using var temp = new PackWorkspace();
        var file = Write(Path.Combine(temp.Mods, "D"), text);
        var original = File.ReadAllBytes(file);
        Assert.Throws<InvalidDataException>(() => new ModConfiguration(file).SetEnabled(false)?.Apply());
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public void ExternalEditRollsBackOtherFilesAndDoesNotOverwriteNewerContent()
    {
        using var temp = new PackWorkspace();
        var first = Write(Path.Combine(temp.Mods, "A"), "enabled=true\n");
        var second = Write(Path.Combine(temp.Mods, "B"), "enabled=true\n");
        var edits = new[] { first, second }.Select(path => new ModConfiguration(path).SetEnabled(false)).ToList();
        File.WriteAllText(second, "enabled=true # external edit");
        Assert.Throws<IOException>(() => ModConfiguration.ApplyAll(edits));
        Assert.Equal("enabled=true\n", File.ReadAllText(first));
        Assert.Equal("enabled=true # external edit", File.ReadAllText(second));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void RestrictedInstallAppendsOnceAndKeepsNestedMountAndPluginOptions()
    {
        using var temp = new PackWorkspace();
        var file = Write(temp.Root, "mods='Mods'\npriority = [\n 'First',\n 'Outer/Inner',\n] # keep\nconsole=true\n");
        var pack = temp.CreatePack("Mods/Name's Test", "2", 9001);
        Assert.Empty(ModLoader.RegisterInstall(pack));
        Assert.EndsWith("# keep\nconsole=true\n", File.ReadAllText(file));
        var after = File.GetLastWriteTimeUtc(file);
        Assert.Empty(ModLoader.RegisterInstall(pack));
        Assert.Empty(ModLoader.RegisterInstall(Path.GetFullPath(pack) + Path.DirectorySeparatorChar));
        Assert.Equal(after, File.GetLastWriteTimeUtc(file));
        var rows = ModLoader.Read(temp.Mods + Path.DirectorySeparatorChar, Array.Empty<Mod>(), false, null);
        Assert.True(Assert.Single(rows).enabled);
        Assert.Equal(new[] { "First", "Outer/Inner", "Name's Test" }, new ModConfiguration(file).Priority);
        Write(Path.Combine(temp.Mods, "Skip"), "enabled=false\n");
        Assert.Contains("停用", ModLoader.RegisterInstall(Path.Combine(temp.Mods, "Skip")));
        Assert.Equal(3, new ModConfiguration(file).Priority.Length);
    }

    [Fact]
    public void WrongDirectoryAndMalformedPriorityCannotBeWritten()
    {
        using var temp = new PackWorkspace();
        var pack = temp.CreatePack("Mods/Test", "1", 9002);
        foreach (var config in new[] { "priority=false", "mods='Elsewhere'\npriority=['Only']", "priority=['A',1]", "bad =[" })
        {
            var path = Write(temp.Root, config);
            Assert.Contains("未能同步", ModLoader.RegisterInstall(pack));
            Assert.Equal(config, File.ReadAllText(path));
        }
    }

    [Fact]
    public void ReorderingKeepsSubfolderPriorityAndOnlySwitchingChangesIndividualFiles()
    {
        using var temp = new PackWorkspace();
        var file = Write(temp.Root, "priority=['A', 'Parent/Nested', 'B']");
        var a = Write(Path.Combine(temp.Mods, "A"), "enabled=true\ninclude=['.']");
        var b = Write(Path.Combine(temp.Mods, "B"), "enabled=true\ninclude=['.']");
        var order = ModLoader.Read(temp.Mods, Array.Empty<Mod>(), false, null);
        order.Reverse();
        ModLoader.Apply(temp.Mods, order, Array.Empty<Mod>());
        Assert.Equal(new[] { "B", "Parent/Nested", "A" }, new ModConfiguration(file).Priority);
        Assert.Equal("enabled=true\ninclude=['.']", File.ReadAllText(a));
        order[0].enabled = false;
        var switched = ModLoader.Read(temp.Mods, order, true, null);
        ModLoader.Apply(temp.Mods, switched, switched);
        Assert.True(new ModConfiguration(a).Enabled);
        Assert.False(new ModConfiguration(b).Enabled);
        Assert.Equal(new[] { "A", "Parent/Nested" }, new ModConfiguration(file).Priority);
    }

    [Fact]
    public void TurningOffLastListedModDoesNotActivateEveryExcludedFolder()
    {
        using var temp = new PackWorkspace();
        var file = Write(temp.Root, "priority=['Only']");
        Write(Path.Combine(temp.Mods, "Only"), "enabled=true");
        var hidden = Write(Path.Combine(temp.Mods, "Hidden"), "enabled=true");
        var rows = ModLoader.Read(temp.Mods, Array.Empty<Mod>(), false, null);
        var mod = Assert.Single(rows.Where(m => m.enabled));
        mod.enabled = false;
        ModLoader.Apply(temp.Mods, rows, new[] { mod });
        Assert.True(new ModConfiguration(hidden).Enabled);
        Assert.NotEmpty(new ModConfiguration(file).Priority);
        Assert.DoesNotContain(ModLoader.Read(temp.Mods, rows, false, null), m => m.enabled);
    }
}
