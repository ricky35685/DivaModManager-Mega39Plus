using System;
using System.Linq;
using Xunit;

namespace DivaModManager.Tests;

public sealed class GameQuickSongJumpTests
{
    [Fact]
    public async Task RejectsAnInvalidPvIdBeforeLookingForTheGame()
    {
        var result = await new GameQuickSongJumpService().JumpAsync(0);

        Assert.Equal(QuickSongJumpStatus.InvalidSongId, result.Status);
        Assert.False(result.Success);
    }

    [Fact]
    public void CurrentBuildUsesTheExpectedDirectMemoryLayout()
    {
        var layout = new QuickSongJumpLayout(new IntPtr(0x140000000), edenLayout: false);

        Assert.Equal(new IntPtr(0x1412B6350), layout.LastSelectedPvId);
        Assert.Equal(new IntPtr(0x1412B6354), layout.LastSelectedSort);
        Assert.Equal(new IntPtr(0x1412B635C), layout.LastSelectedDifficulty);
        Assert.Equal(new IntPtr(0x14CC61098), layout.ChangeSongSelect);
        Assert.Equal(new IntPtr(0x14CC610A0), layout.StartChange);
    }

    [Fact]
    public void EdenLayoutAddsThePointerOffsetOnlyToSelectionAddresses()
    {
        var layout = new QuickSongJumpLayout(new IntPtr(0x140000000), edenLayout: true);

        Assert.Equal(new IntPtr(0x1423157B0), layout.LastSelectedPvId);
        Assert.Equal(new IntPtr(0x1423157B4), layout.LastSelectedSort);
        Assert.Equal(new IntPtr(0x1423157BC), layout.LastSelectedDifficulty);
        Assert.Equal(new IntPtr(0x14CC61098), layout.ChangeSongSelect);
        Assert.Equal(new IntPtr(0x14CC610A0), layout.StartChange);
    }

    [Fact]
    public void BuildWritesMatchesTheSuppliedToySequence()
    {
        var layout = new QuickSongJumpLayout(new IntPtr(0x140000000), edenLayout: false);
        var writes = layout.BuildWrites(9523).ToArray();

        Assert.Equal(new[] { 6, 2, 9523, 1, 19, 5, 2 }, writes.Select(write => write.Value));
        Assert.Equal(new[] { "选歌准备", "开始切歌", "PV 编号", "排序", "难度", "提交选歌", "刷新歌曲" },
            writes.Select(write => write.Label));
        Assert.Equal(layout.ChangeSongSelect, writes[0].Address);
        Assert.Equal(layout.LastSelectedPvId, writes[2].Address);
        Assert.Equal(layout.StartChange, writes[^1].Address);
    }
}
