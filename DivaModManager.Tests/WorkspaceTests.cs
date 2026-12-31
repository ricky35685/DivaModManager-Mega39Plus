using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using DivaModManager.SongPacks;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class WorkspaceTests
{
    private static Mod Row(string name, int index) =>
        new() { name = name, LoadIndex = index, ValidConfig = true, enabled = index % 2 == 1 };

    [Fact]
    public void InitializingAnEmptyWorkspaceKeepsTheOldDefaultKey()
    {
        var config = new Config();
        var game = MainWindow.PrepareLoadouts(config);
        Assert.Same(game, config.Configs[MainWindow.GameKey]);
        Assert.Equal("Default", game.CurrentLoadout);
        Assert.Empty(game.Loadouts["Default"]);
        Assert.Equal("默认方案", MainWindow.LoadoutTitle(game.CurrentLoadout));
        Assert.Equal("Default Mix", MainWindow.LoadoutTitle("Default Mix"));
    }

    [Fact]
    public void RecoveringAnUnselectedLoadoutPreservesOtherGamesAndUserNames()
    {
        var other = new GameConfig();
        var rows = new ObservableCollection<Mod> { Row("甲", 1) };
        var config = new Config
        {
            CurrentGame = "other",
            Configs = new()
            {
                ["other"] = other,
                [MainWindow.GameKey] = new() { Loadouts = new() { ["我的收藏"] = rows } }
            }
        };
        var game = MainWindow.PrepareLoadouts(config);
        Assert.Same(other, config.Configs["other"]);
        Assert.Equal("我的收藏", MainWindow.LoadoutTitle(game.CurrentLoadout));
        Assert.Same(rows, game.Loadouts[game.CurrentLoadout]);
        game.CurrentLoadout = "不存在";
        Assert.Empty(MainWindow.PrepareLoadouts(config).Loadouts["不存在"]);
        Assert.Same(rows, game.Loadouts["我的收藏"]);
    }

    [Fact]
    public void CopiedLoadoutHasIndependentSwitchesAndRetainsUnknownUserSettings()
    {
        var first = Row("风向", 9);
        first.AdditionalData = new() { ["custom"] = JsonSerializer.SerializeToElement("kept") };
        first.Author = "作者";
        first.Version = "2.00";
        var copied = MainWindow.CloneRow(first);
        copied.enabled = false;
        copied.AdditionalData.Clear();
        Assert.True(first.enabled);
        Assert.True(copied.ConfigReady);
        Assert.Equal(first.LoadIndex, copied.LoadIndex);
        Assert.Equal(first.Author, copied.Author);
        Assert.Equal(first.Version, copied.Version);
        var json = JsonSerializer.Serialize(first);
        Assert.Contains("\"custom\":\"kept\"", json);
        Assert.DoesNotContain("Author", json);
        Assert.DoesNotContain("LoadIndex", json);
        Assert.DoesNotContain("ConfigReady", json);
        Assert.DoesNotContain("Version", json);
    }

    [Fact]
    public void DataGridReceivesAnUpdateOnlyForChangedValues()
    {
        var events = new List<string?>();
        var row = new Mod();
        row.PropertyChanged += (_, e) => events.Add(e.PropertyName);
        for (int i = 0; i < 2; i++)
        {
            row.enabled = true;
            row.ValidConfig = true;
            row.LoadIndex = 3;
        }
        Assert.Equal(new[] { "enabled", "ConfigReady", "LoadIndex" }, events);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void WordsCanMatchAcrossNameAuthorAndVersion(int state, bool match)
    {
        var row = Row("夜行 Sun", 1);
        row.Author = "北风";
        row.Version = "v1.02";
        Assert.Equal(match, MainWindow.MatchesFilter(row, state, ["夜", "sun", "风", "V1.0"]));
        Assert.False(MainWindow.MatchesFilter(row, state, ["夜", "other"]));
        Assert.True(MainWindow.MatchesFilter(new Mod { name = "无配置" }, 3, []));
    }

    [Fact]
    public void AllSelectionsPreserveTheirRelativeOrderAndOnlyMoveOneSlot()
    {
        var all = Enumerable.Range(1, 8).Select(i => Row($"M{i}", i)).ToArray();
        foreach (var down in new[] { true, false })
        for (int bits = 0; bits < 1 << all.Length; bits++)
        {
            var selected = all.Where((_, i) => (bits & (1 << i)) != 0).ToHashSet();
            var rows = all.ToList();
            bool changed = MainWindow.MoveRows(rows, selected, down);
            Assert.Equal(!all.SequenceEqual(rows), changed);
            Assert.Equal(all.Where(selected.Contains), rows.Where(selected.Contains));
            Assert.Equal(all.Where(m => !selected.Contains(m)), rows.Where(m => !selected.Contains(m)));
            foreach (var row in selected)
            {
                var index = Array.IndexOf(all, row);
                bool movable = (down ? all.Skip(index + 1) : all.Take(index)).Any(m => !selected.Contains(m));
                Assert.Equal(index + (movable ? (down ? 1 : -1) : 0), rows.IndexOf(row));
            }
        }
    }

    [Fact]
    public void UndoInsertsRowsAtTheirOldPositionsAndLeavesOtherEditsAlone()
    {
        var original = Enumerable.Range(1, 5).Select(i => Row($"M{i}", i)).ToArray();
        var removed = new[] { original[3], original[1] };
        var current = new[] { original[0], original[2], original[4] };
        Assert.Equal(original, MainWindow.RestorePositions(current, removed));
        var edited = MainWindow.RestorePositions(current.Reverse().Append(Row("M6", 4)), removed);
        Assert.Equal(new[] { "M5", "M2", "M3", "M4", "M1", "M6" }, edited.Select(m => m.name));
        Assert.Equal(edited, MainWindow.RestorePositions(edited, removed));
    }

    [Fact]
    public void RemovalRestoresTheWholeBatchAndDoesNotCopyOrRewriteData()
    {
        using var temp = new PackWorkspace();
        var folders = new[] { "曲包", "Another" };
        foreach (var name in folders)
        {
            var dir = Directory.CreateDirectory(Path.Combine(temp.Mods, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "note.txt"), name);
        }
        var batch = ModRemoval.MoveToBackup(temp.Mods, [.. folders, "another"]);
        Assert.Empty(Directory.GetDirectories(temp.Mods));
        Assert.Equal(2, Directory.GetDirectories(batch.Backup).Length);
        var other = Directory.CreateDirectory(Path.Combine(temp.Root, "other")).FullName;
        Assert.Throws<InvalidOperationException>(() => batch.Restore(other));
        var conflict = Directory.CreateDirectory(Path.Combine(temp.Mods, "Another")).FullName;
        Assert.Throws<IOException>(() => batch.Restore(temp.Mods));
        Assert.Equal(2, Directory.GetDirectories(batch.Backup).Length);
        Directory.Delete(conflict);
        batch.Restore(temp.Mods);
        Assert.Empty(Directory.GetDirectories(batch.Backup));
        foreach (var name in folders)
            Assert.Equal(name, File.ReadAllText(Path.Combine(temp.Mods, name, "note.txt")));
    }

    [Theory]
    [InlineData("bad/folder")]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("missing")]
    public void InvalidRemovalNeverMovesValidSiblings(string invalid)
    {
        using var temp = new PackWorkspace();
        var original = Directory.CreateDirectory(Path.Combine(temp.Mods, "Existing"));
        var outside = Directory.CreateDirectory(Path.Combine(temp.Root, "outside"));
        var error = Record.Exception(() => ModRemoval.MoveToBackup(temp.Mods, ["Existing", invalid]));
        Assert.True(error is InvalidDataException or DirectoryNotFoundException);
        Assert.True(Directory.Exists(original.FullName));
        Assert.True(Directory.Exists(outside.FullName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("divamodmanager:dma/999")]
    [InlineData("divamodmanager:https://gamebanana.com/dl/512,Mod,63")]
    public void ExistingManagerAcceptsOnlyRecognizedSourcesOrFocus(string value) =>
        Assert.True(ManagerActivation.Accepts(value));

    [Theory]
    [InlineData(null)]
    [InlineData("divamodmanager:")]
    [InlineData("divamodmanager:dma/0")]
    [InlineData("divamodmanager:dma/1\r\nmalformed")]
    [InlineData("divamodmanager:https://example.org/dl/1,Mod,23")]
    [InlineData("https://gamebanana.com/mods/1")]
    public void ManagerRejectsUnusableProtocolRequests(string? value)
    {
        Assert.False(ManagerActivation.Accepts(value));
        Assert.False(ManagerActivation.Accepts("divamodmanager:dma/" + new string('0', 20000) + "1"));
    }

    [Fact]
    public async Task MultipleLaunchesAreAcknowledgedByTheSameInstance()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "Manager.exe");
        var received = new ConcurrentQueue<string>();
        var primary = new ManagerActivation(path);
        var listening = primary.ListenAsync(received.Enqueue);
        try
        {
            using var secondary = new ManagerActivation(path.ToLowerInvariant());
            using var other = new ManagerActivation(path + ".copy");
            Assert.True(primary.IsPrimary);
            Assert.False(secondary.IsPrimary);
            Assert.True(other.IsPrimary);
            await secondary.ForwardAsync("");
            await secondary.ForwardAsync("divamodmanager:dma/13");
            await Assert.ThrowsAsync<InvalidDataException>(() => secondary.ForwardAsync("divamodmanager:bad"));
            Assert.Equal(new[] { "", "divamodmanager:dma/13" }, received.ToArray());
        }
        finally
        {
            primary.Dispose();
            await listening.WaitAsync(TimeSpan.FromSeconds(6));
        }
        using var reopened = new ManagerActivation(path);
        Assert.True(reopened.IsPrimary);
    }

    [Fact]
    public void CatalogCardsKeepOriginalTitlesAndSendBothSitesToTheSameSongManager()
    {
        var banana = new ModListing(new GameBananaRecord
        {
            Title = "Test 曲包",
            RootCategory = new() { ID = SongPackRelease.CategoryId, Name = "Custom Songs" },
            Link = new("https://gamebanana.com/mods/42"),
            Text = "<p>作者原文 &amp; notes</p>"
        });
        var archive = new ModListing(new DivaModArchivePost
        {
            ID = 42, PostType = "Song", Name = "原题",
            Authors = [new() { Name = "A" }, new() { Name = "B" }]
        });
        Assert.Equal("Test 曲包", banana.Name);
        Assert.Contains("作者原文 & notes", banana.Description);
        Assert.Equal("自定义歌曲", banana.Category);
        Assert.Equal("A、B", archive.Author);
        Assert.Equal(42, banana.PackId);
        Assert.Equal(-42, archive.PackId);
        Assert.Equal("曲包动态", banana.ActionText);
        Assert.Equal(banana.ActionText, archive.ActionText);
    }

    [Fact]
    public void CardsFilterInvalidPicturesAndHideSpoilersButKeepCaptionsAttached()
    {
        var pic = new Uri("https://example.org/image.png");
        var item = new ModListing(new GameBananaRecord
        {
            Title = "(SPOILER) Demo",
            Media = [new() { Type = "audio", Audio = pic }, new() { Type = "image", File = pic, Caption = "图注" }]
        });
        Assert.Null(item.Thumbnail);
        Assert.Equal("含剧透", item.Placeholder);
        Assert.Equal(new ModPicture(pic, "图注"), Assert.Single(item.Images));
        var archive = new ModListing(new DivaModArchivePost
        {
            Images = [new("file:///C:/not-a-cover.png"), pic],
            Files = [new("file:///C:/not-a-download")]
        });
        Assert.Equal(pic, archive.Thumbnail);
        Assert.False(archive.HasDownload);
    }

    [Fact]
    public void IncompleteCardsDoNotOfferBogusDatesOrActions()
    {
        var item = new ModListing(new GameBananaRecord());
        Assert.Equal("未命名模组", item.Name);
        Assert.Equal("作者未注明", item.Author);
        Assert.Equal("暂无预览图", item.Placeholder);
        Assert.False(item.CanAct);
        Assert.DoesNotContain("0001-", item.DateDetail);
        Assert.Contains("未知", item.DateDetail);
        var archive = new ModListing(new DivaModArchivePost());
        Assert.False(archive.CanAct);
        Assert.Null(archive.Page);
    }

    [Theory]
    [InlineData(401, "权限")]
    [InlineData(403, "权限")]
    [InlineData(410, "已移除")]
    [InlineData(429, "下载限额")]
    [InlineData(503, "服务器")]
    [InlineData(504, "超时")]
    public void NetworkErrorsExplainNextStepsAndHideRawResponses(int status, string detail)
    {
        var error = new HttpRequestException("raw response", null, (HttpStatusCode)status);
        var result = UserErrorMessage.From(new AggregateException(error));
        Assert.Contains(detail, result);
        Assert.DoesNotContain("raw response", result);
    }
}
