using System.Diagnostics;
using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairMountsTests
{
    private static string Config(string root) => Path.Combine(root, "config.toml");

    private static string Parent(PackWorkspace workspace, string text = "enabled=true\ninclude=['.']\n")
    {
        var root = Directory.CreateDirectory(Path.Combine(workspace.Mods, "Pack")).FullName;
        File.WriteAllText(Config(root), text, new UTF8Encoding(true));
        return root;
    }

    private static string Inner(PackWorkspace workspace, string label, int id, bool nested = false)
    {
        var root = workspace.CreatePack(Path.Combine("Mods", "Pack", label), "1.0", id);
        if (!nested)
            File.Delete(Config(root));
        return root;
    }

    private static LibraryPack Find(PackWorkspace workspace) =>
        SongCatalogService.ScanLibrary(workspace.Mods).Packs.Single(p => p.Folder == "Pack");

    [Fact]
    public void ExtraWrapperCanBeMountedWithoutMovingAssetsOrChangingTheLoader()
    {
        using var temp = new PackWorkspace();
        var root = Parent(temp);
        const string priority = "priority=['Pack']\n";
        File.WriteAllText(Config(temp.Root), priority);
        var child = Inner(temp, "Pack", 9201, true);
        var template = Directory.CreateDirectory(Path.Combine(child, "Sprite Templates (DELETE WHEN DONE)")).FullName;
        File.WriteAllText(Path.Combine(template, "example.psd"), "metadata");
        var nested = File.ReadAllBytes(Config(child));
        var original = File.ReadAllBytes(Config(root));

        var pack = Find(temp);
        Assert.Equal(0, pack.Count);
        var item = Assert.Single(RepairMounts.Options(pack, default, out var warnings));
        Assert.Empty(warnings);
        Assert.True(item.Recommended);
        Assert.Equal("Pack", item.Label);
        Assert.Equal(9201, Assert.Single(item.PvIds));
        var change = RepairMounts.Prepare(pack, new[] { item }, default);
        Assert.Equal(original, File.ReadAllBytes(Config(root)));
        Assert.Equal(original, change.Before);
        change.Apply();

        var result = Find(temp);
        Assert.True(result.Active);
        var song = Assert.Single(result.Songs);
        Assert.Equal(9201, song.Entry.PvId);
        Assert.True(song.Entry.AudioExists);
        Assert.Equal(child, song.Entry.ContentRoot);
        Assert.Equal(new[] { ".", "Pack" }, new ModConfiguration(Config(root)).ResourceIncludes);
        Assert.Empty(RepairMounts.Options(result, default));
        Assert.Equal(nested, File.ReadAllBytes(Config(child)));
        Assert.Equal(priority, File.ReadAllText(Config(temp.Root)));
        change.Undo();
        Assert.Equal(original, File.ReadAllBytes(Config(root)));
        Assert.False(Find(temp).Active);
    }

    [Fact]
    public void OptionalDlcAndCutSongFoldersAreNeverSelectedAsASideEffect()
    {
        using var temp = new PackWorkspace();
        var root = Parent(temp, "# remove DLC if not owned\r\ninclude = [\".\"]  # resource files\r\n");
        Inner(temp, "Base Songs", 9300);
        Inner(temp, "DLC Songs", 9301);
        Inner(temp, "Restore Cut Songs", 9302);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Equal(3, options.Count);
        Assert.All(options, item => Assert.False(item.Recommended));
        Assert.Contains("已拥有", options.Single(m => m.Label == "DLC Songs").Detail);
        var change = RepairMounts.Prepare(pack, options.Where(m => m.Label == "Base Songs").ToArray(), default);
        change.Apply();
        Assert.Equal(new[] { ".", "Base Songs" }, new ModConfiguration(Config(root)).ResourceIncludes);
        Assert.Contains("# remove DLC if not owned\r\n", File.ReadAllText(Config(root)));
        Assert.Contains("  # resource files", File.ReadAllText(Config(root)));

        var remaining = Find(temp);
        Assert.Single(remaining.Songs);
        Assert.Empty(remaining.UnmountedRoots);
        var found = RepairMounts.Options(remaining, default);
        Assert.Equal(new[] { "DLC Songs", "Restore Cut Songs" }, found.Select(m => m.Label));
        RepairMounts.Prepare(remaining, found.Reverse().ToArray(), default).Apply();
        Assert.Equal(new[] { ".", "Base Songs", "Restore Cut Songs", "DLC Songs" },
            new ModConfiguration(Config(root)).ResourceIncludes);
        Assert.Equal(3, Find(temp).Count);
    }

    [Theory]
    [InlineData("'include' = [\r\n  '.' # base\r\n  # 'DLC Songs',\r\n] # end\r\n")]
    [InlineData("include = [\r\n  '.', # base\r\n  # 'DLC Songs',\r\n] # end\r\n")]
    [InlineData("include = [ '.',  ] # end\r\n")]
    [InlineData("include = [\r\n  # 'DLC Songs',\r\n  '.'] # end\r\n")]
    [InlineData("include = [\r\n  # 'DLC Songs',\r\n] # end\r\n")]
    public void IncludeArrayCommentsEscapingAndOtherTablesSurvive(string include)
    {
        using var temp = new PackWorkspace();
        const string begin = "# 💽 Original author\r\nenabled=false\r\n";
        const string end = "[section]\r\ninclude = ['not DML']\r\n";
        var root = Parent(temp, begin + include + end);
        const string child = "日本語 #1's Songs";
        Inner(temp, "Samples/" + child, 9401);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default, out var notes);
        var choice = Assert.Single(options);
        Assert.False(choice.Recommended);
        Assert.Equal("Samples/" + child, choice.Label);
        Assert.Contains(notes, n => n.Contains("停用"));
        var before = new ModConfiguration(Config(root)).ResourceIncludes;
        RepairMounts.Prepare(pack, options, default).Apply();
        var result = File.ReadAllText(Config(root));
        Assert.StartsWith(begin, result);
        Assert.EndsWith("# end\r\n" + end, result);
        if (include.Contains("# base"))
            Assert.Contains("# base\r\n", result);
        if (include.Contains("# 'DLC Songs'"))
            Assert.Contains("# 'DLC Songs',\r\n", result);
        Assert.True(File.ReadAllBytes(Config(root)).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.DoesNotContain("\n", result.Replace("\r\n", ""));
        var config = new ModConfiguration(Config(root));
        Assert.Equal(before.Append(choice.Label), config.ResourceIncludes);
        Assert.False(config.Enabled);
    }

    [Theory]
    [InlineData("name = 'Root'")]
    [InlineData("enabled = true\ninclude=[]")]
    public void ExistingRootDatabaseWithoutAMountCanBeSelectedExplicitly(string text)
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("Mods/Pack", "1.0", 9500);
        File.WriteAllText(Config(root), text);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Equal(".", Assert.Single(options).Label);
        Assert.False(pack.Active);
        RepairMounts.Prepare(pack, options, default).Apply();
        Assert.Equal(".", Assert.Single(new ModConfiguration(Config(root)).ResourceIncludes));
        Assert.True(Find(temp).Active);
    }

    [Theory]
    [InlineData("enabled=true\ninclude=['.']\ndll=['run.dll']")]
    [InlineData("enabled='true'\ninclude=['.']")]
    [InlineData("include=['../another']")]
    [InlineData("include=['C:/another']")]
    [InlineData("include=['.',1]")]
    [InlineData("include='.'")]
    [InlineData("include=[")]
    public void InvalidOrPluginConfigurationCannotBeSilentlyRewritten(string text)
    {
        using var temp = new PackWorkspace();
        var outer = Parent(temp, text);
        Inner(temp, "child", 9600);
        var pack = Find(temp);
        Assert.Empty(RepairMounts.Options(pack, default, out var warnings));
        Assert.NotEmpty(warnings);
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, Array.Empty<RepairMount>(), default));
        Assert.Equal(text, File.ReadAllText(Config(outer)));
    }

    [Theory]
    [InlineData("enabled=false\ninclude=['.']")]
    [InlineData("enabled=true")]
    [InlineData("include=['.','optional']")]
    [InlineData("include=['..']")]
    [InlineData("include=['.']\ndll=['extension.dll']")]
    [InlineData("include=['.']\ndll='extension.dll'")]
    public void InnerPluginsOrSeparateMountRulesAreNotBypassed(string text)
    {
        using var temp = new PackWorkspace();
        Parent(temp);
        var child = Inner(temp, "blocked", 9610, true);
        File.WriteAllText(Config(child), text);
        Inner(temp, "permitted", 9611);
        var choices = RepairMounts.Options(Find(temp), default, out var warnings);
        Assert.Equal("permitted", Assert.Single(choices).Label);
        Assert.Contains(warnings, w => w.Contains("blocked"));
    }

    [Theory]
    [InlineData("extension.DLL")]
    [InlineData("run.exe")]
    [InlineData("audio.ogg.lnk")]
    [InlineData("installer.ps1")]
    [InlineData("unknown.data")]
    public void RecheckRejectsNewNonResourcesEvenIfTheFileWasAddedAfterInspection(string file)
    {
        using var temp = new PackWorkspace();
        var parent = Parent(temp);
        var child = Inner(temp, "folder", 9660);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Single(options);
        File.WriteAllText(Path.Combine(child, "rom", "script", file), "");
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default));
        Assert.Empty(RepairMounts.Options(pack, default, out var warnings));
        Assert.Contains(warnings, warning => warning.Contains(file));
        Assert.Equal(".", Assert.Single(new ModConfiguration(Config(parent)).ResourceIncludes));
    }

    [Fact]
    public void RefusesOverlappingOrDuplicateSelectionsAndDoesNotReofferTheSamePv()
    {
        using var temp = new PackWorkspace();
        var root = Parent(temp);
        Inner(temp, "A", 9712);
        Inner(temp, "B", 9712);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Equal(2, options.Count);
        Assert.Contains("9712", Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default)).Message);
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, new[] { options[0], options[0] }, default));
        var original = File.ReadAllBytes(Config(root));
        var change = RepairMounts.Prepare(pack, new[] { options[0] }, default);
        Assert.Equal(original, File.ReadAllBytes(Config(root)));
        change.Apply();
        Assert.Empty(RepairMounts.Options(Find(temp), default, out var warnings));
        Assert.Contains(warnings, message => message.Contains("9712"));
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, new[] { options[0] }, default));
    }

    [Fact]
    public void SeparatePvIdsCanStillConflictWhenMediaUsesTheSameVirtualPath()
    {
        using var temp = new PackWorkspace();
        var root = Parent(temp);
        var earlier = Inner(temp, "A", 9722);
        var later = Inner(temp, "B", 9723);
        File.Copy(Path.Combine(earlier, "rom", "script", "pv_9722_hard.dsc"),
            Path.Combine(later, "rom", "script", "pv_9722_HARD.dsc"));
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Equal(2, options.Count);
        Assert.Contains("同一路径", Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default)).Message);
        Assert.Equal(".", Assert.Single(new ModConfiguration(Config(root)).ResourceIncludes));
    }

    [Fact]
    public void DoesNotRemountAChildAlreadyIncludedByAnotherActiveMod()
    {
        using var temp = new PackWorkspace();
        Parent(temp);
        Inner(temp, "Base", 9724);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Single(options);
        var other = Directory.CreateDirectory(Path.Combine(temp.Mods, "Other")).FullName;
        File.WriteAllText(Config(other), "include=['../Pack/Base']");
        Assert.Empty(RepairMounts.Options(pack, default, out var warnings));
        Assert.Contains(warnings, message => message.Contains("其他模组加载"));
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default));
    }

    [Fact]
    public void SnapshotRejectsChangedOuterInnerOrPvMetadataWithoutRelyingOnIdChanges()
    {
        using var temp = new PackWorkspace();
        var root = Parent(temp);
        var inner = Inner(temp, "Pack", 9742, true);
        var pack = Find(temp);
        foreach (var path in new[] { Config(root), Config(inner), Path.Combine(inner, "rom", "mod_pv_db.txt") })
        {
            var options = RepairMounts.Options(pack, default);
            Assert.Single(options);
            File.AppendAllText(path, "\n# changed\n");
            Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default));
        }
        var change = RepairMounts.Prepare(pack, RepairMounts.Options(pack, default), default);
        File.AppendAllText(Config(root), "# another process\n");
        Assert.Throws<IOException>(change.Apply);
        Assert.EndsWith("# another process\n", File.ReadAllText(Config(root)));
    }

    [Fact]
    public void RejectsForeignRootAndMaliciousRelativeNameAndHonorsCancellation()
    {
        using var temp = new PackWorkspace();
        Parent(temp);
        Inner(temp, "child", 9800);
        var foreign = temp.CreatePack("unrelated", "1", 9801);
        var pack = Find(temp);
        pack.UnmountedRoots.Add(foreign);
        var option = Assert.Single(RepairMounts.Options(pack, default, out var warnings));
        Assert.NotEmpty(warnings);
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, new[] { option with { Root = foreign } }, default));
        Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, new[] { option with { Label = "../outside" } }, default));
        Assert.Throws<OperationCanceledException>(() => RepairMounts.Options(pack, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => RepairMounts.Prepare(pack, new[] { option }, new CancellationToken(true)));
    }

    [Fact]
    public void LinkedSubtreeInsideTheContentDirectoryIsNotEligible()
    {
        using var temp = new PackWorkspace();
        Parent(temp);
        var inner = Inner(temp, "nested", 9840);
        var pack = Find(temp);
        var options = RepairMounts.Options(pack, default);
        Assert.Single(options);
        var other = Directory.CreateDirectory(Path.Combine(temp.Root, "other")).FullName;
        var link = Path.Combine(inner, "rom", "linked");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{other}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        });
        Assert.True(process?.WaitForExit(10000));
        Assert.Equal(0, process!.ExitCode);
        try
        {
            Assert.Empty(RepairMounts.Options(pack, default, out var warnings));
            Assert.Contains(warnings, w => w.Contains("联接"));
            Assert.Throws<InvalidDataException>(() => RepairMounts.Prepare(pack, options, default));
        }
        finally
        {
            Directory.Delete(link);
        }
    }
}
