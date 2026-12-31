using System.Buffers.Binary;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class MikuArtworkTests
{
    [Fact]
    public void LoadsAndFreezesALocalPngWithoutKeepingTheFileLocked()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.Root, "本地横幅.png");
        var pixels = new byte[] { 32, 192, 96, 255, 40, 10, 20, 0 };
        var image = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var output = File.Create(file))
            encoder.Save(output);

        var loaded = MikuArtwork.Load(file);
        Assert.NotNull(loaded);
        Assert.True(loaded.IsFrozen);
        File.Delete(file);
        Assert.Equal(2, loaded.PixelWidth);
        Assert.Equal(1, loaded.PixelHeight);
        var copy = new byte[8];
        loaded.CopyPixels(copy, 8, 0);
        Assert.Equal(pixels[..4], copy[..4]);
        Assert.Equal(0, copy[7]);
    }

    [Fact]
    public void MissingCorruptOrOversizedArtworkIsOptional()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.Root, "Banner.png");
        Assert.Null(MikuArtwork.Load(file));
        File.WriteAllText(file, "Not an illustration. The manager must still open.");
        Assert.Null(MikuArtwork.Load(file));

        var header = new byte[24];
        BinaryPrimitives.WriteUInt64BigEndian(header, 0x89504E470D0A1A0A);
        "\0\0\0\rIHDR"u8.CopyTo(header.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(20), 20);
        foreach (var width in new uint[] { 0, 4097, uint.MaxValue, 300 })
        {
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), width);
            File.WriteAllBytes(file, header);
            Assert.Null(MikuArtwork.Load(file));
        }
    }
}
