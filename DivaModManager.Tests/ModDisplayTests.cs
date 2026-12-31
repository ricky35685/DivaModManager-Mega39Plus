using System.Globalization;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Media;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModDisplayTests
{
    [Fact]
    public void CurrentGameBananaTreeAndPreviouslySavedLabelsHaveChineseNames()
    {
        // Game 16522, ModCategory / WipCategory / SoundCategory, 2026-12-31.
        string[] roots =
        [
            "Restorations & Fixes", "Sound Replacement", "Translation", "Patches", "Custom Songs",
            "Customization", "Covers", "User Interface", "Other/Misc", "Songs", "Modules",
            "Background Music", "SEGA Jingle", "Cover", "Custom Song"
        ];
        (string Root, string Child)[] children =
        [
            ("Custom Songs", "Edit Ports"), ("Custom Songs", "3D Music Videos"),
            ("Custom Songs", "Additional Difficulties"), ("Customization", "Reskins"),
            ("Customization", "Accessories"), ("Customization", "Modules")
        ];

        foreach (var name in roots.Concat(children.Select(pair => pair.Child)))
        {
            var category = new GameBananaCategory { Name = name };
            Assert.Matches("[一-龥]", category.DisplayName);
            Assert.Equal(category.DisplayName, ModDisplay.Category(StringConverters.FormatSingular(null, name)));
            Assert.Equal(category.DisplayName, ModDisplay.Category(StringConverters.FormatSingular(name, name)));
            Assert.Equal(name, category.Name);
        }
        foreach (var (parent, name) in children)
        {
            var record = new GameBananaRecord { RootCategory = new() { Name = parent }, Category = new() { Name = name } };
            Assert.Equal(ModDisplay.Category(parent) + " · " + ModDisplay.Category(name), record.DisplayCategory);
            Assert.Equal(record.DisplayCategory, ModDisplay.Category(record.CategoryName));
        }
        Assert.Equal("全部", new GameBananaCategory { Name = "All" }.DisplayName);
        Assert.Equal("未分类", new GameBananaCategory().DisplayName);
        Assert.Equal("Author's new category", ModDisplay.Category("Author's new category"));
    }

    [Fact]
    public void GameBananaRawMetadataAndSongPackDetectionDoNotDependOnTranslatedText()
    {
        const string json = """
            {"_sName":"An author's title","_sProfileUrl":"https://gamebanana.com/mods/543210",
             "_aRootCategory":{"_idRow":"17345","_sName":"Custom Songs"},
             "_aCategory":{"_idRow":25910,"_idParentCategoryRow":"17345","_sName":"Additional Difficulties"}}
            """;
        var item = JsonSerializer.Deserialize<GameBananaRecord>(json)!;
        Assert.Equal(17345, item.Category.RootID);
        Assert.Equal("Additional Difficulties Custom Song", item.CategoryName);
        Assert.Equal("自定义歌曲 · 追加难度", item.DisplayCategory);
        Assert.True(item.IsSongPack);
        var serialized = JsonSerializer.Serialize(item);
        Assert.DoesNotContain("Display", serialized);
        var restored = JsonSerializer.Deserialize<GameBananaRecord>(serialized)!;
        Assert.Equal("Additional Difficulties", restored.Category.Name);
        Assert.Equal("An author's title", restored.Title);
        Assert.Equal(17345, restored.RootCategory.ID);
    }

    [Theory]
    [InlineData("Song", "歌曲", "曲包动态")]
    [InlineData("Cover", "翻唱", "下载")]
    [InlineData("Module", "服装", "下载")]
    [InlineData("UI", "游戏界面", "下载")]
    [InlineData("Plugin", "插件", "下载")]
    [InlineData("Other", "其他", "下载")]
    public void DmaUsesChineseLabelsAndPreservesPostType(string type, string expected, string action)
    {
        var post = new DivaModArchivePost { ID = 12, PostType = type };
        Assert.Equal(expected, post.DisplayCategory);
        Assert.Equal(action, post.DownloadAction);
        Assert.Equal(type, post.PostType);
        Assert.DoesNotContain("Display", JsonSerializer.Serialize(post));
        Assert.Equal(expected, ModDisplay.Label(Enum.Parse<DMAFeedFilter>(type, true)));
    }

    [Fact]
    public void FiltersHaveLabelsWithoutChangingTheOriginalValues()
    {
        foreach (var type in new[] { typeof(TypeFilter), typeof(FeedFilter), typeof(DMAFeedSort), typeof(DMAFeedFilter) })
            foreach (Enum filter in Enum.GetValues(type))
            {
                var label = ModDisplay.Label(filter);
                Assert.Matches("[一-龥]", label);
                Assert.NotEqual("未知", label);
            }
    }

    [Fact]
    public void ClassificationDisplayKeepsDllNamesAndLocalizesParserWarnings()
    {
        var result = new ModClassification("Custom Song", ["Custom Song", "Plugin", "Module"],
            "Legacy + New Classics (Console, Mixed)", ModClassificationConfidence.High,
            ["configured plugin DLL: Example.dll", "nc_db.toml parse warning: unexpected input",
             "1 New Classics song definition", "chart format: F, F 2nd/X, New Classics"]);
        Assert.Equal("自定义歌曲", result.DisplayPrimaryCategory);
        Assert.Equal(new[] { "自定义歌曲", "插件", "服装" }, result.DisplayCategories);
        Assert.Equal("传统谱面 + 新经典谱面（主机、混合）", result.DisplayVariant);
        Assert.Equal("高", result.DisplayConfidence);
        Assert.Contains("Example.dll", result.DisplayEvidence[0]);
        Assert.DoesNotContain("unexpected input", result.DisplayEvidence[1]);
        Assert.Contains("1 条新经典歌曲定义", result.DisplayEvidence);
        Assert.Contains("谱面格式：F、F 2nd/X、新经典谱面", result.DisplayEvidence);
        Assert.Equal("Custom Song", result.PrimaryCategory);
        Assert.Contains("unexpected input", result.Evidence[1]);
        Assert.DoesNotContain("Display", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void EmptyFieldsAndInvalidDatesHaveSafeFallbacks()
    {
        var record = new GameBananaRecord { DateAddedLong = Int64.MaxValue, DateUpdatedLong = -1 };
        Assert.Equal("发布时间未知", record.DateAddedFormatted);
        Assert.Equal("更新时间未知", record.DateUpdatedAgo);
        Assert.False(record.HasUpdates);
        Assert.False(record.HasDescription);
        Assert.False(record.IsSpoiler);
        Assert.Empty(record.ConvertedText);
        Assert.Empty(record.DisplayImages);
        Assert.Equal("未分类", record.DisplayCategory);
        Assert.Equal("未分类", new GameBananaAPIV4().DisplayCategory);
        Assert.Equal(new GameBananaAPIV4().Image, record.Image);
        Assert.Equal("更新时间未知", new DivaModArchivePost().DateUpdatedAgo);
        Assert.False(new GameBananaCategory().HasIcon);
        Assert.False(new GameBananaMember().HasUpic);
        Assert.Equal("备用下载", new GameBananaAlternateFileSource().DisplayDescription);
        Assert.Equal("Full package", new GameBananaAlternateFileSource { Description = "Full package" }.DisplayDescription);
    }

    [Fact]
    public void AuthorTextPreservesBulletsAndEscapedHtml()
    {
        var record = new GameBananaRecord
        {
            Text = "<ul><li>Author &amp; contributor</li><li>Use &lt;extra&gt;</li></ul>",
            Description = "Fallback"
        };
        Assert.Equal("• Author & contributor\n• Use <extra>", record.ConvertedText);
        record.Text = " ";
        Assert.Equal("Fallback", record.ConvertedText);
    }

    [Fact]
    public void MixedPreviewMediaUseTheFirstUsableImageAndKeepCaptionsInOrder()
    {
        const string json = """
            {"_aPreviewMedia":[null,{"_sType":"audio","_sUrl":"https://example.org/sound"},
             {"_sType":"image","_sFile":"file:///not-an-image.png"},
             {"_sType":"image","_sBaseUrl":"https://example.org/gallery/","_sFile":"front.png","_sCaption":"Front"},
             {"_sType":"image","_sFile":"https://example.org/back.png","_sCaption":"Back"}]}
            """;
        var record = JsonSerializer.Deserialize<GameBananaRecord>(json)!;
        Assert.Equal("https://example.org/gallery/front.png", record.Image.AbsoluteUri);
        Assert.Equal(record.Image, new GameBananaAPIV4 { Media = record.Media }.Image);
        Assert.Equal(new[] { "Front", "Back" }, record.DisplayImages.Select(item => item.Caption));
        Assert.Equal("https://example.org/back.png", record.DisplayImages[1].ImageUri.AbsoluteUri);
        Assert.Equal(5, record.Media.Count);
    }

    [Fact]
    public void RelativeDatesAndTimeUnitsUseChinese()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var item = new GameBananaRecord { DateAddedLong = now - 365 * 86400, DateUpdatedLong = now - 7 * 86400 };
        Assert.Equal("1 年前发布", item.DateAddedFormatted);
        Assert.Equal("1 周前更新", item.DateUpdatedAgo);
        Assert.True(item.HasUpdates);
        Assert.Equal(DateTimeKind.Unspecified, item.DateUpdated.Kind);
        Assert.Equal("2 年", StringConverters.FormatTimeSpan(TimeSpan.FromDays(732)));
        Assert.Equal("1 个月前", StringConverters.FormatTimeAgo(TimeSpan.FromDays(31)));
        Assert.Equal("2 天前", StringConverters.FormatTimeAgo(TimeSpan.FromDays(2)));
        Assert.Equal("2 小时前", StringConverters.FormatTimeAgo(TimeSpan.FromHours(2)));
        Assert.Equal("5 分钟前", StringConverters.FormatTimeAgo(TimeSpan.FromMinutes(5)));
        Assert.Equal("刚刚", StringConverters.FormatTimeAgo(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void CountsAndFileSizesUseChineseUnitsWithoutEarlyRoundingOrOverflow()
    {
        Assert.Equal("9999", StringConverters.FormatNumber(9999));
        Assert.Equal("1万", StringConverters.FormatNumber(10_000));
        Assert.Equal("1.2万", StringConverters.FormatNumber(12_345));
        Assert.Equal("1亿", StringConverters.FormatNumber(100_000_000));
        Assert.Equal("0 字节", StringConverters.FormatSize(0));
        Assert.Equal("999 字节", StringConverters.FormatSize(999));
        Assert.Equal("1.0 KB", StringConverters.FormatSize(1000));
        Assert.Equal("4.1 KB", StringConverters.FormatSize(4096));
        Assert.Equal("1.0 MB", StringConverters.FormatSize(999_999));
        Assert.Equal("9.2 EB", StringConverters.FormatSize(Int64.MaxValue));
        Assert.Equal("大小未知", StringConverters.FormatSize(-1));
    }

    [Fact]
    public void ChangeTypesUseChineseAndFrozenBrushesVisibleOnDarkBackgrounds()
    {
        var change = new GameBananaItemUpdateChange { Category = "BugFix", Text = "Author's comment" };
        Assert.Equal("修复", change.DisplayCategory);
        Assert.Equal("BugFix", change.Category);
        Assert.Equal("Author's comment", change.Text);
        var converter = new CategoryColorConverter();
        var fallback = Assert.IsType<SolidColorBrush>(converter.Convert("new type", typeof(Brush), null, CultureInfo.InvariantCulture));
        Assert.NotEqual(Colors.Black, fallback.Color);
        Assert.True(fallback.IsFrozen);
        Assert.Same(fallback, converter.Convert(null, typeof(Brush), null, CultureInfo.InvariantCulture));
        var file = new FileNameConverter();
        Assert.Equal("", file.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Same(Binding.DoNothing, file.ConvertBack("ignored", typeof(string), null, CultureInfo.InvariantCulture));
    }
}
