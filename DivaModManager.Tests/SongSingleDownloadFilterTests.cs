using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongSingleDownloadFilterTests
{
    [Fact]
    public void KeepsSelectedSongResourcesAndPrunesDatabaseAndOtherSongFiles()
    {
        using var temp = new PackWorkspace();
        var root = temp.CreatePack("incoming", "1", 9901, 9902);
        File.WriteAllText(Path.Combine(root, "rom", "readme.txt"), "unrelated");

        var result = SongSingleDownloadFilter.Apply(root, 9901);

        Assert.Equal(9901, result.PvId);
        Assert.True(result.RemovedFiles >= 3);
        Assert.True(result.RemovedDatabaseRecords >= 1);
        Assert.True(File.Exists(Path.Combine(root, "rom", "sound", "song", "pv_9901.ogg")));
        Assert.True(File.Exists(Path.Combine(root, "rom", "script", "pv_9901_hard.dsc")));
        Assert.False(File.Exists(Path.Combine(root, "rom", "sound", "song", "pv_9902.ogg")));
        Assert.False(File.Exists(Path.Combine(root, "rom", "script", "pv_9902_hard.dsc")));
        Assert.False(File.Exists(Path.Combine(root, "rom", "readme.txt")));
        var scan = SongCatalogService.ScanPackForPreview(root, default, directOnly: true);
        Assert.Equal(9901, Assert.Single(scan.Entries, entry => !entry.IsMetadataFragment).PvId);
    }
}
