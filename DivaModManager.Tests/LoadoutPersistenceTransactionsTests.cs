using Xunit;

namespace DivaModManager.Tests;

public sealed class LoadoutPersistenceTransactionsTests
{
    private static string Write(string folder, string content)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void BriefSharingViolationDuringReplaceIsRetried()
    {
        using var temp = new PackWorkspace();
        var path = Write(temp.Root, "enabled = true");
        var change = new ModConfiguration(path).SetEnabled(false)!;
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() => { Thread.Sleep(55); held.Dispose(); });
        release.Start();
        try { change.Apply(); }
        finally { release.Join(); }

        Assert.Equal("enabled = false", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp"));
    }

    [Fact]
    public void ConcurrentWriterDuringRetryCannotBeOverwritten()
    {
        using var temp = new PackWorkspace();
        var path = Write(temp.Root, "enabled = true");
        var change = new ModConfiguration(path).SetEnabled(false)!;
        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = new Thread(() =>
        {
            Thread.Sleep(55);
            held.SetLength(0);
            held.Write("enabled = true # another process"u8);
            held.Dispose();
        });
        release.Start();
        IOException error;
        try { error = Assert.Throws<IOException>(change.Apply); }
        finally { release.Join(); }

        Assert.Contains("修改", error.Message);
        Assert.Equal("enabled = true # another process", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp"));
    }

    [Fact]
    public void ReadingTheLocalListWarnsOnceIfTheLoaderFileIsMissing()
    {
        using var temp = new PackWorkspace();
        Write(Path.Combine(temp.Mods, "A"), "enabled=true");
        Write(Path.Combine(temp.Mods, "B"), "enabled=false");
        var warnings = new List<string>();

        var rows = ModLoader.Read(temp.Mods, null, false, warnings.Add);

        Assert.Equal("A", Assert.Single(rows, row => row.enabled).name);
        Assert.Contains("加载器", Assert.Single(warnings));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
    }

    [Fact]
    public void SwitchingOrSortingNeedsTheLoaderButIndividualSwitchesStillWork()
    {
        using var temp = new PackWorkspace();
        var path = Write(Path.Combine(temp.Mods, "A"), "enabled=false");
        var rows = ModLoader.Read(temp.Mods, new[] { new Mod { name = "A", enabled = true } }, true, null);
        Assert.True(Assert.Single(rows).enabled);
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, rows, rows, requirePriority: true));
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, rows, [], requirePriority: true));
        Assert.False(new ModConfiguration(path).Enabled);

        ModLoader.Apply(temp.Mods, rows, rows);

        Assert.True(new ModConfiguration(path).Enabled);
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
    }

    [Fact]
    public void OnlyConfirmedNewConfigsAreCreatedAndTheFirstEntryRestrictsAnEmptyPriority()
    {
        using var temp = new PackWorkspace();
        var loader = Write(temp.Root, "priority=[] # keep");
        var disabled = Write(Path.Combine(temp.Mods, "A"), "enabled=false");
        var b = Directory.CreateDirectory(Path.Combine(temp.Mods, "B")).FullName;
        var c = Directory.CreateDirectory(Path.Combine(temp.Mods, "C")).FullName;
        var rows = ModLoader.Read(temp.Mods, null, false, null);
        var selected = Assert.Single(rows, row => row.name == "B");
        selected.enabled = true;

        ModLoader.Apply(temp.Mods, rows, [selected], createConfigs: [selected]);

        Assert.True(selected.ValidConfig);
        Assert.Equal("enabled = true\r\ninclude = [\".\"]\r\n", File.ReadAllText(Path.Combine(b, "config.toml")));
        Assert.False(File.Exists(Path.Combine(c, "config.toml")));
        Assert.Equal("enabled=false", File.ReadAllText(disabled));
        Assert.Equal("B", Assert.Single(new ModConfiguration(loader).Priority));
        Assert.EndsWith("# keep", File.ReadAllText(loader));
    }

    [Fact]
    public void PersistentLoaderLockRollsBackTheNewFileAndTheOldSwitch()
    {
        using var temp = new PackWorkspace();
        const string initial = "priority=['Existing']";
        var loader = Write(temp.Root, initial);
        var existing = Write(Path.Combine(temp.Mods, "Existing"), "enabled=true # source");
        var added = Directory.CreateDirectory(Path.Combine(temp.Mods, "New")).FullName;
        var rows = ModLoader.Read(temp.Mods, null, false, null);
        var selected = Assert.Single(rows, row => row.name == "New");
        foreach (var row in rows)
            row.enabled = !row.enabled;
        using var held = File.Open(loader, FileMode.Open, FileAccess.Read, FileShare.Read);

        var error = Assert.Throws<IOException>(() => ModLoader.Apply(temp.Mods, rows, rows, [selected]));

        Assert.Contains("占用", error.Message);
        Assert.False(selected.ValidConfig);
        Assert.False(File.Exists(Path.Combine(added, "config.toml")));
        Assert.Equal("enabled=true # source", File.ReadAllText(existing));
        Assert.Equal(initial, File.ReadAllText(loader));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("priority = ['Existing', 5]")]
    [InlineData("mods='Other'")]
    [InlineData("enabled='invalid'")]
    [InlineData("not valid TOML")]
    public void UnusableLoaderRejectsTheWholeChangeBeforeCreatingAnyFile(string loaderText)
    {
        using var temp = new PackWorkspace();
        var loader = Write(temp.Root, loaderText);
        var added = Directory.CreateDirectory(Path.Combine(temp.Mods, "New")).FullName;
        var row = new Mod { name = "New", enabled = true };

        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, [row], [row], [row]));

        Assert.False(File.Exists(Path.Combine(added, "config.toml")));
        Assert.False(row.ValidConfig);
        Assert.Equal(loaderText, File.ReadAllText(loader));
    }

    [Fact]
    public void ExistingOrConcurrentlyCreatedFilesAreNeverOverwritten()
    {
        using var temp = new PackWorkspace();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Mods, "New")).FullName;
        var row = new Mod { name = "New", enabled = true };
        var path = Path.Combine(folder, "config.toml");
        var newConfig = new ModConfiguration.Change(path, null, "enabled=true"u8.ToArray());
        var other = Path.Combine(temp.Root, "other.toml");
        var otherConfig = new ModConfiguration.Change(other, null, "enabled=true"u8.ToArray());
        Write(folder, "enabled=false # concurrent writer");

        Assert.Throws<IOException>(() => ModLoader.Apply(temp.Mods, [row], [row], [row]));
        Assert.Throws<IOException>(() => ModConfiguration.ApplyAll([otherConfig, newConfig]));

        Assert.False(File.Exists(other));
        Assert.Equal("enabled=false # concurrent writer", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void RollbackNeverDeletesAConfigChangedAfterCreation()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Mods, "config.toml");
        var edit = new ModConfiguration.Change(path, null, "enabled=true"u8.ToArray());
        edit.Apply();
        Write(temp.Mods, "enabled=true # user change");

        Assert.Throws<IOException>(edit.Undo);

        Assert.Equal("enabled=true # user change", File.ReadAllText(path));
    }

    [Fact]
    public void MissingConfigsRequireExplicitApprovalAndARealFolderInsideTheList()
    {
        using var temp = new PackWorkspace();
        var directory = Directory.CreateDirectory(Path.Combine(temp.Mods, "New")).FullName;
        var row = new Mod { name = "New", enabled = true };
        var outside = new Mod { name = "..", enabled = true };
        Assert.Throws<FileNotFoundException>(() => ModLoader.Apply(temp.Mods, [row], [row]));
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, [row], [], [outside]));
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, [outside], [], [outside]));
        row.enabled = false;
        Assert.Throws<InvalidDataException>(() => ModLoader.Apply(temp.Mods, [row], [], [row]));
        Assert.False(File.Exists(Path.Combine(directory, "config.toml")));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
    }
}
