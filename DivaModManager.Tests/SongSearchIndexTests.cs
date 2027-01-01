using System;
using System.Linq;
using DivaModManager;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class SongSearchIndexTests
{
    [Fact]
    public void BuildsLocalSongWithPackIdentityAndAliases()
    {
        var pack = new LibraryPack("C:\\mods\\night", "Night Pack", "2.0", "Studio", true, 1);
        var entry = new SongEntry
        {
            SongName = "夜行列车",
            SongNameEnglish = "Night Train",
            SongNameReading = "やこうれっしゃ",
            AuthorSummary = "Composer",
            PvId = 401,
            RawPvId = "401"
        };
        pack.Songs.Add(new LibrarySong(entry, pack));

        var result = Assert.Single(SongSearchIndex.FromLocal(new[] { pack.Songs[0] }));
        Assert.Equal("夜行列车", result.Title);
        Assert.Equal("Night Train", result.Aliases[0]);
        Assert.Equal("Night Pack", result.PackTitle);
        Assert.Equal(SongSearchSource.Local, result.Source);
        Assert.True(result.Matches("やこう"));
        Assert.True(result.Matches("studio"));
    }

    [Fact]
    public void BuildsRemoteSongAndKeepsDivaSource()
    {
        var release = new SongPackRelease
        {
            Id = -77,
            Title = "Diva Song",
            Author = "Cloud Author",
            Description = "PV 77 - Cloud Song"
        };
        var row = new SongPackRow(-77, release, new PackPreference(), Array.Empty<LocalSongPack>(), 0, false);

        var result = Assert.Single(SongSearchIndex.FromRemote(new[] { row }));
        Assert.Equal("Cloud Song", result.Title);
        Assert.Equal(77, result.Pv);
        Assert.Equal(SongSearchSource.DivaCloud, result.Source);
        Assert.Equal("Diva Song", result.PackTitle);
        Assert.Equal("Diva 云盘", result.SourceLabel);
    }

    [Fact]
    public void FilterSearchesSongAndPackFieldsAndPrefersLocal()
    {
        var local = new SongSearchResult("Signal", ["シグナル"], "Artist", 12,
            "Local Pack", "Author", "local", 0, SongSearchSource.Local);
        var remote = new SongSearchResult("Signal", [], "Artist", 12,
            "Remote Pack", "Author", "", 44, SongSearchSource.GameBanana);

        var result = SongSearchIndex.Filter(new[] { remote, local }, "remote pack");
        Assert.Equal(remote, Assert.Single(result));
        Assert.Equal(local, Assert.Single(SongSearchIndex.Filter(new[] { remote, local }, "シグナル")));
    }
}
