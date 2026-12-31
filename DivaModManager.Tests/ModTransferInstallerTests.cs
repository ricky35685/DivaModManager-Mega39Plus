using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModTransferInstallerTests
{
    private const string Config = "enabled=true\ninclude=['.']\n";

    internal static string CreateZip(PackWorkspace temp, params (string Name, string Data)[] files)
    {
        var path = Path.Combine(temp.Root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
        return path;
    }

    private static void NoStaging(PackWorkspace temp) =>
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root, ".dmm-mod-*"));

    private sealed class CancelAfterWrite(CancellationTokenSource cancel) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            cancel.Cancel();
        }
    }

    [Fact]
    public void CopyStopsBeforeReadingAnotherChunkWhenCancelledMidEntry()
    {
        using var cancel = new CancellationTokenSource();
        using var input = new MemoryStream(new byte[1024 * 1024]);
        using var output = new CancelAfterWrite(cancel);
        var buffer = new byte[64 * 1024];
        Assert.Throws<OperationCanceledException>(() =>
            StreamExtensions.CopyExact(input, output, input.Length, buffer, cancel.Token));
        Assert.Equal(buffer.Length, output.Length);
        Assert.Equal(buffer.Length, input.Position);
    }

    [Theory]
    [InlineData(6, 5)]
    [InlineData(5, 6)]
    public void CopyChecksTheExpandedLengthAndNeverWritesPastTheLimit(int actual, int expected)
    {
        using var input = new MemoryStream(new byte[actual]);
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() =>
            StreamExtensions.CopyExact(input, output, expected, new byte[4], default));
        Assert.True(output.Length <= expected);
    }

    [Fact]
    public void ZipExtractionPreservesContentsAndModificationDateAcrossChunks()
    {
        using var temp = new PackWorkspace();
        var data = new string('字', 200000);
        var zip = CreateZip(temp, ("A/config.toml", Config), ("A/assets/test.txt", data));
        var stamp = new DateTime(2023, 6, 2, 3, 4, 6, DateTimeKind.Local);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            archive.GetEntry("A/assets/test.txt")!.LastWriteTime = stamp;
        var folder = Assert.Single(ModTransferInstaller.Install([zip], temp.Mods));
        var file = Path.Combine(folder, "assets/test.txt");
        Assert.Equal(data, File.ReadAllText(file));
        Assert.Equal(stamp, File.GetLastWriteTime(file));
        NoStaging(temp);
    }

    [Fact]
    public void ZipEntryWithReparseFlagAbortsWholeInstall()
    {
        using var temp = new PackWorkspace();
        var zip = CreateZip(temp, ("A/config.toml", Config), ("A/link", "target"));
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            archive.GetEntry("A/link")!.ExternalAttributes = (int)FileAttributes.ReparsePoint;
        Assert.Throws<InvalidDataException>(() => ModTransferInstaller.Install([zip], temp.Mods));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        NoStaging(temp);
    }

    [Fact]
    public void BatchInstallsRootsAndSiblingsOnlyAndKeepsLocalOriginals()
    {
        using var temp = new PackWorkspace();
        var existing = temp.CreatePack("Mods/A", "1");
        var directory = temp.CreatePack("Source/A", "2");
        var zip = CreateZip(temp, ("A/config.toml", Config), ("A/Sub/config.toml", Config),
            ("B/config.toml", Config), ("__MACOSX/A/config.toml", Config));
        var root = CreateZip(temp, ("config.toml", Config + "name='单独模组'\n"));
        File.WriteAllText(Path.Combine(temp.Root, "config.toml"), "priority=['A']\nenabled=true\n");
        var paths = ModTransferInstaller.Install([directory, zip, root, zip], temp.Mods);
        Assert.Equal(["A (2)", "A (3)", "B", "单独模组"], paths.Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(paths[1], "Sub/config.toml")));
        Assert.Contains("\"1\"", File.ReadAllText(Path.Combine(existing, "config.toml")));
        Assert.Contains("\"2\"", File.ReadAllText(Path.Combine(directory, "config.toml")));
        Assert.True(File.Exists(zip));
        Assert.True(File.Exists(root));
        Assert.Equal(["A", "A (2)", "A (3)", "B", "单独模组"],
            new ModConfiguration(Path.Combine(temp.Root, "config.toml")).Priority);
        NoStaging(temp);
    }

    [Theory]
    [InlineData("preview-solid.7z")]
    [InlineData("preview-store.rar")]
    public void InstallsArchiveWithRootConfigWithoutDeletingSource(string fixture)
    {
        using var temp = new PackWorkspace();
        var source = Path.Combine(temp.Root, fixture);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), source);
        var bytes = File.ReadAllBytes(source);
        var directory = Assert.Single(ModTransferInstaller.Install(source, temp.Mods, "模组"));
        Assert.Equal(temp.Mods, Path.GetDirectoryName(directory));
        Assert.True(File.Exists(Path.Combine(directory, "rom/mod_pv_db.txt")));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        NoStaging(temp);
    }

    [Theory]
    [InlineData("../escaped.txt", "a")]
    [InlineData("NoConfig/readme.txt", "a")]
    [InlineData("Invalid/config.toml", "version=[")]
    [InlineData("Invalid/config.toml", "enabled=true\ninclude=['../another-mod']")]
    [InlineData("Invalid/config.toml", "dll=['../other.dll']")]
    public void InvalidBatchDoesNotPartiallyInstallOrChangeLoadOrder(string name, string text)
    {
        using var temp = new PackWorkspace();
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['A']");
        var valid = CreateZip(temp, ("A/config.toml", Config));
        var invalid = CreateZip(temp, (name, text));
        Assert.Throws<InvalidDataException>(() => ModTransferInstaller.Install([valid, invalid], temp.Mods));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        Assert.False(File.Exists(Path.Combine(temp.Root, "escaped.txt")));
        Assert.Equal("priority=['A']", File.ReadAllText(loader));
        Assert.True(File.Exists(valid));
        Assert.True(File.Exists(invalid));
        NoStaging(temp);
    }

    [Fact]
    public void InstallRejectsOverlappingInputAndNeverRecursesIntoWorkspace()
    {
        using var temp = new PackWorkspace();
        var existing = temp.CreatePack("Mods/A", "1");
        foreach (var folder in new[] { temp.Root, temp.Mods, existing })
            Assert.Throws<InvalidDataException>(() => ModTransferInstaller.Install([folder], temp.Mods));
        Assert.Equal([Path.GetFullPath(existing)], Directory.GetDirectories(temp.Mods));
        NoStaging(temp);
    }

    [Fact]
    public async Task ConcurrentInstallsOfSameNameKeepEveryPayloadAndRegisterEachFolderOnce()
    {
        using var temp = new PackWorkspace();
        var existing = temp.CreatePack("Mods/A", "1");
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['A']\nenabled=true\n");
        var original = File.ReadAllBytes(Path.Combine(existing, "config.toml"));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installs = Enumerable.Range(0, 4).Select(async index =>
        {
            var zip = CreateZip(temp, ("A/config.toml", Config), ("A/source.txt", $"copy-{index}"));
            using var stage = ModTransferInstaller.Prepare([zip], temp.Mods, null, default);
            await start.Task.ConfigureAwait(false);
            return Assert.Single(stage.InstallNew(null, default));
        }).ToArray();

        // All packages are staged before any can choose its destination.
        start.SetResult();
        var paths = await Task.WhenAll(installs).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["A (2)", "A (3)", "A (4)", "A (5)"], paths.Select(Path.GetFileName).Order());
        for (var i = 0; i < paths.Length; i++)
            Assert.Equal($"copy-{i}", File.ReadAllText(Path.Combine(paths[i], "source.txt")));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(existing, "config.toml")));
        Assert.Equal(["A", "A (2)", "A (3)", "A (4)", "A (5)"], new ModConfiguration(loader).Priority);
        NoStaging(temp);
    }

    [Fact]
    public void CancelAfterUnpackingLeavesNoNewFolders()
    {
        using var temp = new PackWorkspace();
        var source = CreateZip(temp, ("A/config.toml", Config), ("B/config.toml", Config));
        using (var stage = ModTransferInstaller.Prepare([source], temp.Mods, null, default))
            Assert.Throws<OperationCanceledException>(() => stage.InstallNew(null, new CancellationToken(true)));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        NoStaging(temp);
    }

    [Theory]
    [InlineData("Audio/asset.bin", false)]
    [InlineData("plugin.DLL", true)]
    [InlineData("scripts/install.ps1", true)]
    public void ProgramWarningsInspectOnlyTheContentToBeInstalled(string member, bool warning)
    {
        using var temp = new PackWorkspace();
        var zip = CreateZip(temp, ("A/config.toml", Config), ("A/" + member, "dummy"), ("outside.exe", "unrelated"));
        using var stage = ModTransferInstaller.Prepare([zip], temp.Mods, null, default);
        Assert.Equal(warning, stage.ContainsPrograms(default));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
    }

    [Fact]
    public void DeclaredPluginsAreFlaggedRegardlessOfTheirExtension()
    {
        using var temp = new PackWorkspace();
        var zip = CreateZip(temp, ("A/config.toml", Config + "dll=['plugin.data']\n"), ("A/plugin.data", "dummy"));
        using var stage = ModTransferInstaller.Prepare([zip], temp.Mods, null, default);
        Assert.True(stage.ContainsPrograms(default));
    }

    [Fact]
    public void FailureMovingSecondFolderRollsBackFirstWithoutTouchingExistingDirectories()
    {
        using var temp = new PackWorkspace();
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['Active']");
        var current = temp.CreatePack("Mods/Active", "1");
        var source = CreateZip(temp, ("A/config.toml", Config), ("B/config.toml", Config));
        using (var stage = ModTransferInstaller.Prepare([source], temp.Mods, null, default))
        {
            // Simulate an extracted directory disappearing between preflight and commit.
            var workspace = Assert.Single(Directory.GetDirectories(temp.Root, ".dmm-mod-*"));
            var second = Assert.Single(Directory.GetDirectories(workspace, "B", SearchOption.AllDirectories));
            SongEditService.MovePackageDirectory(second, Path.Combine(workspace, "held"));
            Assert.ThrowsAny<IOException>(() => stage.InstallNew(null, default));
        }
        Assert.Equal([Path.GetFullPath(current)], Directory.GetDirectories(temp.Mods));
        Assert.Equal("priority=['Active']", File.ReadAllText(loader));
        Assert.True(File.Exists(source));
        NoStaging(temp);
    }

    private static (string Folder, byte[] Bytes, Metadata Updated) Existing(PackWorkspace temp)
    {
        var target = temp.CreatePack("Mods/My mod", "1");
        File.WriteAllText(Path.Combine(target, "config.toml"),
            "name='旧版'\nversion=1\nenabled=false\ninclude=['.']\noption='custom'\n[plugin.graphics]\n'level'=5\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(target, "preview.png"), "previous");
        File.WriteAllText(Path.Combine(target, "local"), "personal data");
        File.WriteAllText(Path.Combine(target, "mod.json"),
            """{"id":314,"homepage":"https://divamodarchive.com/post/314","skippedupdate":"2025-01-01","custom":{"v":2}}""", Encoding.UTF8);
        var bytes = File.ReadAllBytes(Path.Combine(target, "mod.json"));
        var current = ModTransferMetadata.Read(bytes);
        current.skippedupdate = null;
        current.lastupdate = DateTime.UnixEpoch.AddDays(9000);
        return (target, bytes, current);
    }

    [Fact]
    public void ReplacementUsesOnlyMatchingRootKeepsSettingsAndBacksUpTheWholeOldFolder()
    {
        using var temp = new PackWorkspace();
        var old = Existing(temp);
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['B','My mod']\n");
        var zip = CreateZip(temp,
            ("Other/config.toml", Config), ("Other/ignore", "other"),
            ("My mod/config.toml", "name='新版'\nversion=2\ninclude=['new']\noption='default' # note\n[plugin.graphics]\nlevel=2 # setting\nextra=6\n"),
            ("My mod/new/asset", "new"), ("My mod/mod.json", """{"id":999}"""));
        string backup;
        using (var stage = ModTransferInstaller.Prepare([zip], temp.Mods, null, default))
            backup = stage.Replace(old.Folder, old.Bytes, old.Updated, default);

        Assert.StartsWith(Path.Combine(temp.Root, ".DivaModManager-Backups", "Mods"), backup);
        Assert.Equal(old.Bytes, File.ReadAllBytes(Path.Combine(backup, "mod.json")));
        Assert.Equal("personal data", File.ReadAllText(Path.Combine(backup, "local")));
        Assert.False(File.Exists(Path.Combine(old.Folder, "local")));
        Assert.False(File.Exists(Path.Combine(old.Folder, "ignore")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(old.Folder, "new/asset")));
        Assert.Equal("previous", File.ReadAllText(Path.Combine(old.Folder, "preview.png")));
        var text = File.ReadAllText(Path.Combine(old.Folder, "config.toml"));
        Assert.Contains("name='新版'", text);
        Assert.Contains("version=2", text);
        Assert.Contains("enabled = false", text);
        Assert.Contains("include=['new']", text);
        Assert.Contains("custom", text);
        Assert.Contains("level=5 # setting", text);
        Assert.Contains("extra=6", text);
        Assert.Contains("# note", text);
        Assert.Equal("priority=['B','My mod']\n", File.ReadAllText(loader));
        var after = File.ReadAllBytes(Path.Combine(old.Folder, "mod.json"));
        Assert.True(after.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var meta = ModTransferMetadata.Read(after);
        Assert.Equal(314, meta.id);
        Assert.Equal(old.Updated.lastupdate, meta.lastupdate);
        Assert.Null(meta.skippedupdate);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(old.Folder, "mod.json")));
        Assert.Equal(2, doc.RootElement.GetProperty("custom").GetProperty("v").GetInt32());
        NoStaging(temp);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("changed")]
    [InlineData("ambiguous")]
    [InlineData("other-directory")]
    [InlineData("different-page")]
    public void CancelledAmbiguousOrStaleUpdateLeavesOriginalFiles(string mode)
    {
        using var temp = new PackWorkspace();
        var old = Existing(temp);
        var zip = mode == "ambiguous"
            ? CreateZip(temp, ("A/config.toml", Config), ("B/config.toml", Config))
            : CreateZip(temp, ("config.toml", Config), ("new", "data"));
        var file = Path.Combine(old.Folder, "mod.json");
        using (var stage = ModTransferInstaller.Prepare([zip], temp.Mods, null, default))
        {
            if (mode == "changed")
                File.AppendAllText(file, " ");
            var before = File.ReadAllBytes(file);
            var destination = mode == "other-directory" ? temp.Root : old.Folder;
            if (mode == "different-page")
                old.Updated.homepage = new Uri("https://divamodarchive.com/post/222");
            var error = Record.Exception(() => stage.Replace(destination, old.Bytes, old.Updated, new CancellationToken(mode == "cancel")));
            Assert.True(error is InvalidDataException or IOException or OperationCanceledException);
            Assert.Equal(before, File.ReadAllBytes(file));
        }
        Assert.Equal("personal data", File.ReadAllText(Path.Combine(old.Folder, "local")));
        Assert.False(File.Exists(Path.Combine(old.Folder, "new")));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, ".DivaModManager-Backups")));
        NoStaging(temp);
    }
}
