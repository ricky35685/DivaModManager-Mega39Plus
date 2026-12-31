using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongPackUiTests
{
    [Theory]
    [InlineData(" 香蕉网：123 ", 123)]
    [InlineData("GameBanana #123", 123)]
    [InlineData("gb 123", 123)]
    [InlineData("Diva 云盘＃123", -123)]
    [InlineData("diva云盘 123", -123)]
    [InlineData("DMA：123", -123)]
    public void ChineseInputResolvesSitesWithoutChangingMetadataRules(string value, int expected)
    {
        Assert.True(PackPage.TryParseInput(value, out var key));
        Assert.Equal(expected, key);
        Assert.Equal(expected, new PackQuery(value).PageId);
        Assert.False(PackPage.TryParse(value, out _));
    }

    [Theory]
    [InlineData("香蕉网 0")]
    [InlineData("Diva 云盘 -1")]
    [InlineData("Diva 云盘 2147483648")]
    [InlineData("香蕉网 123 补丁")]
    [InlineData("https://example.org/GameBanana#123")]
    public void AmbiguousInputDoesNotBecomeAPageLookup(string value)
    {
        Assert.False(PackPage.TryParseInput(value, out _));
        Assert.Equal(0, new PackQuery(value).PageId);
    }

    [Fact]
    public void FilterUsesMirrorIdentityAndKeepsLocalSearchAndViewOrder()
    {
        var release = new SongPackRelease
        {
            Id = 7, MirrorId = -21, Author = "制作者", Title = "第一辑", Updated = 20, Published = 10
        };
        var linked = new LocalSongPack("星空", "本地名称", "制作者", "1.0", 7, 0);
        var a = new SongPackRow(7, release, new PackPreference(), new[] { linked }, 1, false);
        var b = new SongPackRow(21, release with { Id = 21, MirrorId = 0, Published = 15 },
            new PackPreference(), Array.Empty<LocalSongPack>(), 1, false);
        var rows = new[] { a, b };

        Assert.Same(a, Assert.Single(SongPackLibrary.Filter(rows, PackView.All, "Diva 云盘：21")));
        Assert.Same(b, Assert.Single(SongPackLibrary.Filter(rows, PackView.All, "香蕉网：21")));
        Assert.Same(a, Assert.Single(SongPackLibrary.Filter(rows, PackView.Installed, " 星空 ")));
        Assert.Equal(new[] { b, a }, SongPackLibrary.Filter(rows, PackView.All, "制作者"));
        Assert.Empty(SongPackLibrary.Filter(rows, PackView.New, "Diva 云盘 21"));
    }

    [Theory]
    [InlineData("214.0 Bytes", "214.0 字节")]
    [InlineData("214 字节", "214 字节")]
    [InlineData("4.1 KB", "4.1 KB")]
    public void LocalizesOnlyLegacySizeAndStillBlocksSmallPlaceholder(string size, string displayed)
    {
        var source = new PackSource($"Blue Bytes.zip  ·  {size}  ·  Demo 33 Bytes", "https://gamebanana.com/dl/7", true);
        Assert.Equal($"Blue Bytes.zip  ·  {displayed}  ·  Demo 33 Bytes", source.DisplayLabel);
        Assert.True(source.IsSmallFile);
        Assert.Null(PackDownloadLink.From(source, new SongPackRelease { Id = 7 }));
        Assert.Equal(source.Label, (source with { OnSite = false }).DisplayLabel);
    }

    [Theory]
    [InlineData("Oct 2", "10月2日")]
    [InlineData("Feb 29", "2月29日")]
    [InlineData("Nov 19, 2025", "2025年11月19日")]
    [InlineData("2026-12-31", "2026-12-31")]
    public void DriveDatesPreserveProvidedPrecision(string text, string displayed)
    {
        var entry = new DriveEntry(new DriveLink("item", "", false), "original.zip", text);
        Assert.Equal(displayed, entry.ModifiedLabel);
        Assert.Equal(text, entry.Modified);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0L, null)]
    [InlineData(2000L, 50.0)]
    [InlineData(900L, 100.0)]
    public void TransferReportsPercentageOnlyWithKnownFileSize(long? length, double? expected)
    {
        var progress = new PackTransferProgress("Demo.zip", 1000, length, 1234);
        Assert.Equal(expected, progress.Percent);
        Assert.Contains("/秒", progress.Summary);
        Assert.Equal(expected.HasValue, progress.Summary.Contains('%'));
    }
}
