using System.IO.Compression;
using System.Text;
using Xunit;

namespace DivaModManager.Tests;

public sealed class LoaderSetupTests
{
    private const string DefaultConfig = "enabled = true\nmods = \"mods\"\n";
    private static string Launcher(PackWorkspace temp)
    {
        var file = Path.Combine(temp.Root, "DivaMegaMix.exe");
        File.WriteAllText(file, "dummy launcher");
        return file;
    }

    // Exercise a real x64 PE header without executing a DLL or obtaining a loader.
    private static byte[] SampleDll(string architecture = "x64") =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, architecture, "7z.dll"));

    private static string Archive(PackWorkspace temp, params (string Name, byte[] Bytes)[] files)
    {
        var path = Path.Combine(temp.Root, "package.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var item in files)
        {
            using var entry = archive.CreateEntry(item.Name, CompressionLevel.NoCompression).Open();
            entry.Write(item.Bytes);
        }
        return path;
    }

    private static string Release(PackWorkspace temp) => Archive(temp, ("dinput8.dll", SampleDll()),
        ("config.toml", Encoding.UTF8.GetBytes(DefaultConfig)));

    [Fact]
    public void ExistingInstallationPreservesCustomConfigAndDoesNotResetDisabledState()
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        var config = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(config, "# 作者注释\r\nenabled = false\r\nmods = \"曲包\"\r\npriority = ['A', 'B']\r\n",
            new UTF8Encoding(true));
        var original = File.ReadAllBytes(config);
        var dll = Path.Combine(temp.Root, "dinput8.dll");
        File.WriteAllBytes(dll, SampleDll());
        var files = new LoaderSetupFiles(launcher);
        var mods = Path.Combine(temp.Root, "曲包");
        Assert.Equal(mods, files.UseExisting());
        Assert.True(Directory.Exists(mods));
        Assert.Equal(mods, files.Install(Release(temp), default));
        Assert.Equal(original, File.ReadAllBytes(config));
        Assert.Equal(SampleDll(), File.ReadAllBytes(dll));
    }

    [Fact]
    public void DefaultModsPathIsInferredWithoutRewritingLoaderConfig()
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        var config = Path.Combine(temp.Root, "config.toml");
        const string source = "# preserve\nenabled = false\nconsole = true\n";
        File.WriteAllText(config, source);
        File.WriteAllBytes(Path.Combine(temp.Root, "dinput8.dll"), SampleDll());
        Assert.Equal(Path.Combine(temp.Root, "mods"), new LoaderSetupFiles(launcher).UseExisting());
        Assert.Equal(source, File.ReadAllText(config));
    }

    [Theory]
    [InlineData("")]
    [InlineData("broken = [")]
    [InlineData("mods = false")]
    [InlineData("mods = ''")]
    [InlineData("mods = '../outside'")]
    [InlineData("mods = 'nested/mods'")]
    [InlineData("mods = '.'")]
    [InlineData("mods = 'mods:stream'")]
    public void InvalidConfigurationIsLeftUntouched(string source)
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        var config = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(config, source);
        Assert.Throws<InvalidDataException>(() => new LoaderSetupFiles(launcher));
        Assert.Equal(source, File.ReadAllText(config));
        Assert.False(File.Exists(Path.Combine(temp.Root, "dinput8.dll")));
    }

    [Fact]
    public void SetupAcceptsOnlyTheGameExecutableAndQuotedProtocolCommand()
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        Assert.True(LoaderSetupFiles.IsLauncher(launcher, "DIVAMEGAMIX.EXE"));
        Assert.False(LoaderSetupFiles.IsLauncher(launcher, "wrong.exe"));
        Assert.False(LoaderSetupFiles.IsLauncher(null!, "DivaMegaMix.exe"));
        Assert.Equal("\"C:\\游戏 管理器\\DivaModManager.exe\" -download \"%1\"",
            RegistryConfig.DownloadCommand(@"C:\游戏 管理器\"));
    }

    [Fact]
    public void OnlyTheRunningManagerCanRegisterItsOwnExistingExecutable()
    {
        using var temp = new PackWorkspace();
        var manager = Path.Combine(temp.Root, "DivaModManager.exe");
        Assert.False(RegistryConfig.CanRegister(temp.Root, manager));
        File.WriteAllText(manager, "test fixture");
        Assert.False(RegistryConfig.CanRegister(temp.Root, null!));
        Assert.False(RegistryConfig.CanRegister(temp.Root, Environment.ProcessPath!));
        Assert.False(RegistryConfig.CanRegister(temp.Mods, manager));
        Assert.True(RegistryConfig.CanRegister(temp.Root, manager));
    }

    [Fact]
    public void FirstInstallWritesOnlyKnownFilesAfterValidation()
    {
        using var temp = new PackWorkspace();
        var files = new LoaderSetupFiles(Launcher(temp));
        var dll = SampleDll();
        var archive = Archive(temp, ("./DINPUT8.DLL", dll),
            ("CONFIG.TOML", Encoding.UTF8.GetBytes(DefaultConfig)), ("unwanted.exe", [1, 2, 3]));
        Assert.Equal(Path.Combine(temp.Root, "mods"), files.Install(archive, default));
        Assert.Equal(DefaultConfig, File.ReadAllText(Path.Combine(temp.Root, "config.toml")));
        Assert.Equal(dll, File.ReadAllBytes(Path.Combine(temp.Root, "dinput8.dll")));
        Assert.False(File.Exists(Path.Combine(temp.Root, "unwanted.exe")));
    }

    [Fact]
    public void MissingOrInvalidPayloadCannotReplaceAnInstalledLoader()
    {
        using var temp = new PackWorkspace();
        var previous = Path.Combine(temp.Root, "dinput8.dll");
        File.WriteAllText(previous, "original");
        var files = new LoaderSetupFiles(Launcher(temp));
        var archive = Archive(temp, ("dinput8.dll", [0, 1, 2]), ("config.toml", Encoding.UTF8.GetBytes(DefaultConfig)));
        Assert.Throws<InvalidDataException>(() => files.Install(archive, default));
        Assert.Throws<InvalidDataException>(() =>
            files.Install(Path.Combine(AppContext.BaseDirectory, "Fixtures", "preview-solid.7z"), default));
        Assert.Equal("original", File.ReadAllText(previous));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
    }

    [Fact]
    public void WrongArchitectureAndCancellationCannotLeavePartialFiles()
    {
        using var temp = new PackWorkspace();
        var files = new LoaderSetupFiles(Launcher(temp));
        var archive = Archive(temp, ("dinput8.dll", SampleDll("x86")), ("config.toml", Encoding.UTF8.GetBytes(DefaultConfig)));
        Assert.Throws<OperationCanceledException>(() => files.Install(archive, new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => files.Install(archive, default));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
        Assert.False(File.Exists(Path.Combine(temp.Root, "dinput8.dll")));
    }

    [Fact]
    public void StaleLoaderDoesNotOverwriteAnotherInstallOrLeaveNewConfig()
    {
        using var temp = new PackWorkspace();
        var dll = Path.Combine(temp.Root, "dinput8.dll");
        File.WriteAllText(dll, "old");
        var files = new LoaderSetupFiles(Launcher(temp));
        File.WriteAllText(dll, "external");
        var package = Release(temp);
        Assert.Throws<IOException>(() => files.Install(package, default));
        Assert.Equal("external", File.ReadAllText(dll));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
    }

    [Fact]
    public void LockedLibraryRollsBackOnlyTheNewlyCreatedConfiguration()
    {
        using var temp = new PackWorkspace();
        var dll = Path.Combine(temp.Root, "dinput8.dll");
        File.WriteAllText(dll, "original");
        var files = new LoaderSetupFiles(Launcher(temp));
        var package = Release(temp);
        using var held = File.Open(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
        var error = Record.Exception(() => files.Install(package, default));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("original", File.ReadAllText(dll));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp"));
    }

    [Fact]
    public void ExistingDamagedLibraryIsNotMistakenForWorkingSetup()
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        File.WriteAllText(Path.Combine(temp.Root, "config.toml"), DefaultConfig);
        File.WriteAllText(Path.Combine(temp.Root, "dinput8.dll"), "incomplete");
        var files = new LoaderSetupFiles(launcher);
        Assert.True(files.HasLibrary);
        Assert.False(files.HasUsableLibrary);
        Assert.Throws<InvalidDataException>(() => files.UseExisting());
    }

    [Fact]
    public void MovingTheGameDuringDownloadStopsInstallation()
    {
        using var temp = new PackWorkspace();
        var launcher = Launcher(temp);
        var files = new LoaderSetupFiles(launcher);
        File.Move(launcher, launcher + ".old");
        var archive = Release(temp);
        Assert.Throws<IOException>(() => files.Install(archive, default));
        Assert.False(File.Exists(Path.Combine(temp.Root, "config.toml")));
        Assert.False(File.Exists(Path.Combine(temp.Root, "dinput8.dll")));
    }

    [Fact]
    public void AChangedConfigCancelsInstallationBeforeLoaderIsTouched()
    {
        using var temp = new PackWorkspace();
        var config = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(config, DefaultConfig);
        var files = new LoaderSetupFiles(Launcher(temp));
        File.WriteAllText(config, "enabled = false");
        var package = Release(temp);
        Assert.Throws<IOException>(() => files.Install(package, default));
        Assert.Equal("enabled = false", File.ReadAllText(config));
        Assert.False(File.Exists(Path.Combine(temp.Root, "dinput8.dll")));
    }
}
