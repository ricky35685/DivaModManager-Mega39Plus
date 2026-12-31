using Xunit;

namespace DivaModManager.Tests;

public sealed class AtomicRetryTests
{
    private const int CannotRemove = unchecked((int)0x80070497);
    private const int SharingViolation = unchecked((int)0x80070020);
    private static readonly byte[] Before = "old"u8.ToArray();
    private static readonly byte[] After = "new"u8.ToArray();

    private static string Original(PackWorkspace workspace)
    {
        var target = Path.Combine(workspace.Mods, "mod.json");
        File.WriteAllBytes(target, Before);
        return target;
    }

    [Fact]
    public void TransientRemoveFailureRetriesTheSameVerifiedFiles()
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        string? staged = null;

        ModConfiguration.WriteAtomic(path, After, null, false, temp.Mods, (source, target, backup) =>
        {
            Assert.Null(backup);
            Assert.Equal(path, target);
            Assert.Equal(Before, File.ReadAllBytes(target));
            Assert.Equal(After, File.ReadAllBytes(source));
            if (++attempts == 1)
            {
                staged = source;
                throw new IOException("1175", CannotRemove);
            }
            Assert.Equal(staged, source);
            File.Replace(source, target, backup);
        });

        Assert.InRange(attempts, 2, 5);
        Assert.Equal(After, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(temp.Mods, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveFailureCannotOverwriteAnotherWritersSameLengthUpdate(bool explicitSnapshot)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, explicitSnapshot ? Before : null, false, temp.Mods, (_, target, _) =>
            {
                attempts++;
                File.Move(target, target + ".previous");
                File.WriteAllBytes(target, "alt"u8.ToArray());
                throw new IOException("1175", CannotRemove);
            }));

        Assert.Equal(1, attempts);
        Assert.Contains("修改", error.Message);
        Assert.Equal("alt", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(temp.Mods, "*.tmp"));
    }

    [Theory]
    [InlineData(CannotRemove)]
    [InlineData(SharingViolation)]
    public void ModifiedTemporaryFileIsNeitherInstalledNorDeleted(int hresult)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var payload = new byte[8193];
        var changed = payload.ToArray();
        changed[^1] = 1;
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, payload, Before, false, temp.Mods, (source, _, _) =>
            {
                attempts++;
                File.WriteAllBytes(source, changed);
                throw new IOException("interrupted", hresult);
            }));

        Assert.Equal(1, attempts);
        Assert.Contains("临时配置文件已被其他程序修改", error.Message);
        Assert.Equal(Before, File.ReadAllBytes(path));
        Assert.Equal(changed, File.ReadAllBytes(Assert.Single(Directory.GetFiles(temp.Mods, "*.tmp"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisappearingFileAbortsInsteadOfCreatingANewOne(bool sourceMissing)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, Before, false, temp.Mods, (source, target, _) =>
            {
                attempts++;
                File.Move(sourceMissing ? source : target, target + ".moved");
                throw new IOException("1175", CannotRemove);
            }));

        Assert.Equal(1, attempts);
        Assert.Contains("移动", error.Message);
        Assert.Equal(sourceMissing, File.Exists(path));
        Assert.Equal(sourceMissing ? After : Before, File.ReadAllBytes(path + ".moved"));
        Assert.Empty(Directory.GetFiles(temp.Mods, "*.tmp"));
    }

    [Fact]
    public void MixedFailuresShareASingleRetryLimitAndPreserveTheCause()
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, Before, false, temp.Mods, (_, _, _) =>
            {
                throw new IOException("busy", ++attempts % 2 == 0 ? SharingViolation : CannotRemove);
            }));

        Assert.Equal(5, attempts);
        Assert.Equal(CannotRemove, Assert.IsType<IOException>(error.InnerException).HResult);
        Assert.Equal(Before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(temp.Mods, "*.tmp"));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070498))]
    [InlineData(unchecked((int)0x80070499))]
    public void InterruptedMoveLeavesRecoverableBytesWhenOriginalPathIsGone(int hresult)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var failure = new IOException("interrupted move", hresult);
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, Before, false, temp.Mods, (_, target, _) =>
            {
                File.Move(target, target + ".previous");
                throw failure;
            }));

        Assert.Same(failure, error.InnerException);
        Assert.False(File.Exists(path));
        Assert.Equal(Before, File.ReadAllBytes(path + ".previous"));
        var staged = Assert.Single(Directory.GetFiles(temp.Mods, "*.tmp"));
        Assert.Contains(staged, error.Message);
        Assert.Equal(After, File.ReadAllBytes(staged));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetryRejectsDirectorySubstitutionAtEitherPath(bool swapSource)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, Before, false, temp.Mods, (source, target, _) =>
            {
                attempts++;
                var changed = swapSource ? source : target;
                File.Move(changed, target + ".previous");
                Directory.CreateDirectory(changed);
                throw new IOException("1175", CannotRemove);
            }));

        Assert.Equal(1, attempts);
        Assert.Contains("目录", error.Message);
        Assert.Single(Directory.GetDirectories(temp.Mods));
        Assert.Equal(swapSource ? After : Before, File.ReadAllBytes(path + ".previous"));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005))] // Access denied.
    [InlineData(unchecked((int)0x80070070))] // Disk full.
    [InlineData(unchecked((int)0x80070498))] // Cannot move replacement (1176).
    [InlineData(unchecked((int)0x80070499))] // Original renamed to backup (1177).
    public void OtherFailuresAreNeverRetried(int hresult)
    {
        using var temp = new PackWorkspace();
        var path = Original(temp);
        var attempts = 0;
        var failure = new IOException("terminal", hresult);
        var error = Assert.Throws<IOException>(() => ModConfiguration.WriteAtomic(
            path, After, Before, false, temp.Mods, (_, _, _) =>
            {
                attempts++;
                throw failure;
            }));

        Assert.Same(failure, error);
        Assert.Equal(1, attempts);
        Assert.Equal(Before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(temp.Mods, "*.tmp"));
    }
}
