using System.IO.Compression;
using System.Security.Cryptography;
using Xunit;

namespace DivaModManager.Tests;

public sealed class LoaderSetupUpdateTests
{
    [Theory]
    [InlineData("v0.0.16", "0.0.15", true)]
    [InlineData("V1.11", "1.10.9", true)]
    [InlineData("2.1.0", "2.1", false)]
    [InlineData("1.6.0", "1.6.0.0", false)]
    [InlineData("1.3.12.4", "1.3.12.5", false)]
    public void NumericVersionsAreComparedWithoutDiscardingTrailingDigits(string online, string local, bool newer)
    {
        var remote = LoaderSetupRelease.ParseVersion(online);
        var current = LoaderSetupRelease.ParseVersion(local);
        Assert.Equal(newer, LoaderSetupRelease.IsNewer(remote, current));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v1")]
    [InlineData("v1.0-preview.2")]
    [InlineData("2.1/later")]
    [InlineData("2.0.0.0.1")]
    public void AmbiguousTagsAreNotTreatedAsStableUpdates(string? tag)
    {
        Assert.Throws<InvalidDataException>(() => LoaderSetupRelease.ParseVersion(tag));
    }

    [Fact]
    public void StableReleaseSupersedesAPreviewButDoesNotDowngradeANewerPreview()
    {
        var stable = new Version(1, 6, 0);
        Assert.True(LoaderSetupRelease.IsNewer(stable, new Version(1, 6, 0, 0), installedPreview: true));
        Assert.False(LoaderSetupRelease.IsNewer(stable, new Version(1, 7, 0, 0), installedPreview: true));
    }

    [Fact]
    public void ManagerWillNotInstallIntoTheDotnetHostOrAnotherCopy()
    {
        const string location = @"C:\管理器";
        Assert.True(AutoUpdater.IsManagerExecutable(location, @"C:\管理器\DivaModManager.exe"));
        Assert.False(AutoUpdater.IsManagerExecutable(location, @"C:\Program Files\dotnet\dotnet.exe"));
        Assert.False(AutoUpdater.IsManagerExecutable(location, @"C:\other\DivaModManager.exe"));
        Assert.False(AutoUpdater.IsManagerExecutable(location, null!));
    }

    [Fact]
    public void OnlyExpectedPackagesAndTheConfiguredRepositoryAreAccepted()
    {
        Assert.True(LoaderSetupRelease.IsLoaderArchive("DivaModLoader.7z"));
        Assert.False(LoaderSetupRelease.IsLoaderArchive("DivaModLoader-symbols.zip"));
        Assert.True(LoaderSetupRelease.IsManagerArchive("DivaModManager-v1.6.0-win-x64.zip"));
        Assert.False(LoaderSetupRelease.IsManagerArchive("DivaModManager-v1.6.0-symbols.zip"));
        Assert.False(LoaderSetupRelease.IsManagerArchive("other.zip"));
        LoaderSetupRelease.CheckSource("https://github.com/Owner/Project/releases/download/v1.6.0/app.zip", "owner", "project");
        foreach (var url in new[]
                 {
                    "http://github.com/owner/project/releases/download/v1.6.0/app.zip",
                    "https://github.com/owner/project-test/releases/download/v1.6.0/app.zip",
                    "https://example.test/owner/project/releases/download/v1.6.0/app.zip"
                 })
            Assert.Throws<InvalidDataException>(() => LoaderSetupRelease.CheckSource(url, "owner", "project"));
    }

    [Fact]
    public async Task ChecksTheNamedRuntimeAndRefusesMissingDuplicateOrCorruptChecksums()
    {
        byte[] payload = [1, 2, 3];
        var hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var symbols = $"{hash}  build-symbols.zip\r\n";
        const string file = "build-win-x64.zip";
        var expected = $"{hash}  {file}\r\n";
        await LoaderSetupRelease.VerifyChecksumAsync(new MemoryStream(payload), file, symbols + expected, default);
        foreach (var invalid in new[] { symbols, expected + expected, new string('0', 64) + " *" + file })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                LoaderSetupRelease.VerifyChecksumAsync(new MemoryStream(payload), file, invalid, default));
    }

    [Fact]
    public async Task ManagerRefusesLinkedEntries()
    {
        using var temp = new PackWorkspace();
        var zip = CreatePackage(temp, "link.txt");
        using (var package = ZipFile.Open(zip, ZipArchiveMode.Update))
            package.GetEntry("link.txt")!.ExternalAttributes = (int)FileAttributes.ReparsePoint;
        var output = Path.Combine(temp.Root, "staging");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ZipExtractor().ExtractPackageAsync(zip, output));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task ManagerCanPrepareAnOnovaPackageWithoutDeletingItsInput()
    {
        using var temp = new PackWorkspace();
        var zip = CreatePackage(temp, "docs/曲包说明.md");
        var output = Path.Combine(temp.Root, "staging");
        await new ZipExtractor().ExtractPackageAsync(zip, output);
        Assert.True(File.Exists(zip));
        Assert.True(File.Exists(Path.Combine(output, "docs", "曲包说明.md")));
        Assert.True(File.Exists(Path.Combine(output, "x64", "7z.dll")));
    }

    [Theory]
    [InlineData("../other.txt")]
    [InlineData(@"..\outside.dll")]
    [InlineData("docs/../unexpected.txt")]
    [InlineData("cOnFiG.json")]
    [InlineData("Downloads/file.zip")]
    [InlineData("mods/song/config.toml")]
    [InlineData("config.toml")]
    [InlineData("DivaMegaMix.exe")]
    [InlineData("x64/7Z.dll")]
    [InlineData("docs/item:stream")]
    public async Task ManagerRejectsUnexpectedPathsAndDuplicatesBeforeWritingAnyFile(string name)
    {
        using var temp = new PackWorkspace();
        var zip = CreatePackage(temp, name);
        var output = Path.Combine(temp.Root, "staging");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ZipExtractor().ExtractPackageAsync(zip, output));
        Assert.False(Directory.Exists(output));
        Assert.True(File.Exists(zip));
    }

    private static string CreatePackage(PackWorkspace temp, string extra)
    {
        var file = Path.Combine(temp.Root, "1.6.0.onv");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var name in new[] { "DivaModManager.exe", "x64/7z.dll", "x86/7z.dll", extra })
        {
            using var output = zip.CreateEntry(name).Open();
            output.WriteByte(10);
        }
        return file;
    }

    [Theory]
    [InlineData("第2包", "第10包")]
    [InlineData("PV2", "PV02")]
    [InlineData("PV999999999999999999999", "PV1000000000000000000000")]
    [InlineData("Pack 2.9", "Pack 2.10")]
    [InlineData("pack2", "Pack10")]
    [InlineData(null, "")]
    public void NaturalOrderingHandlesChineseLabelsAndNumbersBeyondInt64(string? earlier, string later)
    {
        var sort = new NaturalSort();
        Assert.True(sort.Compare(earlier, later) < 0);
        Assert.True(sort.Compare(later, earlier) > 0);
        Assert.Equal(0, sort.Compare(earlier, earlier));
    }
}
