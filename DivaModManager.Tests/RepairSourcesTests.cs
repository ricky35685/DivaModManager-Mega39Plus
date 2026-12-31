using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class RepairSourcesTests
{
    private const string Drive = "https://drive.google.com/file/d/abc321/view";
    private const string Folder = "https://drive.google.com/drive/folders/my_folder";
    private static LocalSongPack Local(int id = 0, string folder = "My folder") =>
        new(folder, "Northern Sky", "Tester", "1.0", id, 0);

    private static SongPackRelease Release(int id, params PackSource[] files) => new()
    {
        Id = id, Title = "Northern Sky", Author = "Tester", Version = "2.0", Updated = 1000, Sources = files
    };

    private static PackSource OnSite(int page, string file = "Full.7z", long size = 1500000) =>
        new(file, page < 0 ? $"https://divamodarchive.com/api/v1/posts/{-page}/download/0" :
            $"https://gamebanana.com/dl/{page}", true, file, size);

    private static LibraryPack Target(params int[] ids)
    {
        var pack = new LibraryPack(Path.Combine("Mods", "My folder"), "Northern Sky", "1.0", "Tester", true, 1);
        foreach (var pv in ids)
            pack.Songs.Add(new LibrarySong(new SongEntry
            {
                PvId = pv, SongName = "Song", AudioReference = $"rom/sound/song/pv_{pv}.ogg",
                IsMega39PlusOfficialPvId = pv == 42
            }, pack));
        return pack;
    }

    private static IReadOnlyList<SongPackRow> Rows(IEnumerable<SongPackRelease> releases,
        PackPreferences? prefs = null, LocalSongPack[]? locals = null, params int[] unavailable) =>
        SongPackLibrary.Build(new PackCatalog
        {
            Releases = releases.ToDictionary(r => r.Id), Unavailable = unavailable
        }, prefs ?? new(), locals ?? new[] { Local() });

    private static PackPvIndex Registration(params int[] ids) => new(DateTimeOffset.UtcNow,
        new Dictionary<int, int[]> { [-24] = ids });

    [Theory]
    [InlineData(135)]
    [InlineData(-22)]
    public void SpecifiedPageAllowsUnlinkedPackToReviewUnmatchedTitleWithoutClaimingIt(int page)
    {
        var remote = Release(page, OnSite(page)) with { Title = "A new title for this pack" };
        var rows = Rows(new[] { remote });
        Assert.Empty(RepairSources.Find(Target(9201), rows, null, default));
        var source = Assert.Single(RepairSources.Find(Target(9201), rows, null, default, page));
        Assert.Equal(page, source.Release.Id);
        Assert.False(source.Linked);
        Assert.False(rows.Single(r => r.Id == page).Installed);
    }

    [Fact]
    public void ExplicitPageCannotStealAnotherLinkOrOverrideIgnored()
    {
        var releases = new[] { Release(21, OnSite(21)), Release(-22, OnSite(-22)) };
        var linked = Rows(releases, locals: new[] { Local(21) });
        var occupied = Rows(releases, locals: new[] { Local(), Local(-22, "Other") });
        var ignored = Rows(releases, new PackPreferences().Change(new[] { -22 }, p => p with { Ignored = true }));
        foreach (var rows in new[] { linked, occupied, ignored })
            Assert.Throws<InvalidDataException>(() => RepairSources.Find(Target(9210), rows, null, default, -22));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-24)]
    [InlineData(0)]
    public void CombinedPageKeepsDivaFullDownloadButDropsTinyBananaInstructions(int page)
    {
        var banana = Release(10, new PackSource("manual_download_links.zip  ·  0.5 KB",
            "https://gamebanana.com/dl/10", true));
        var diva = Release(-24, OnSite(-24, "North v2.0.7z", 2390000000)) with { LinkedGameBananaId = 10 };
        var local = Local(page) with { Author = "Tester and collaborators" };
        var rows = Rows(new[] { banana, diva }, locals: new[] { local });
        var pack = Target(9201, 9202, 9202, 42);
        var choices = RepairSources.Find(pack, rows, Registration(9201, 9202), default);
        var item = Assert.Single(choices);
        Assert.Equal(page != 0, item.Linked);
        Assert.True(item.Release.MatchesId(10) && item.Release.MatchesId(-24));
        Assert.Contains("Diva 云盘", item.Title);
        Assert.Contains("North v2.0.7z", item.Title);
        Assert.Contains("GB", item.Title);
        Assert.Contains("DMA #24", item.Detail);
        Assert.Contains("PV 重合 2 / 2", item.Evidence);
        Assert.NotNull(PackDownloadLink.From(item.Source, item.Release));
        Assert.All(rows, row => Assert.Empty(row.Preference.History));
    }

    [Fact]
    public void LinkedPackWinsEvenWhenOnlyAReceiptRemainsAndTitlesDiffer()
    {
        var page = Release(-24, OnSite(-24)) with { Title = "New name" };
        var other = Release(30, OnSite(30));
        var rows = Rows(new[] { other, page }, locals: new[] { Local(-24) with { ManifestOnly = true } });
        var item = Assert.Single(RepairSources.Find(Target(), rows, null, default));
        Assert.True(item.Linked);
        Assert.Equal(-24, item.Release.Id);
        Assert.Contains("已关联", item.Detail);
    }

    [Fact]
    public void IgnoredUnavailableOrAmbiguousDirectoryNeverFallsBackToTitle()
    {
        var pages = new[] { Release(-24, OnSite(-24)), Release(15, OnSite(15)) };
        var ignored = new PackPreferences().Change(new[] { -24 }, p => p with { Ignored = true });
        var elsewhere = new PackPreferences().Change(new[] { -24 }, p => p with { LinkedFolder = "Other" });
        var linked = new[] { Local(-24) };
        var multiple = new[] { Local(-24), Local(-24, "Other") };
        foreach (var rows in new[]
        {
            Rows(pages, ignored, linked), Rows(pages, null, linked, -24), Rows(pages, null, multiple),
            Rows(pages, elsewhere, linked), Rows(pages), Rows(pages, locals: Array.Empty<LocalSongPack>()),
            Rows(new[] { pages[0] }, locals: new[] { Local(), Local(-24, "Other") }),
            Rows(new[] { pages[0] }, locals: new[] { Local(), Local(0, "Other") }),
            Rows(new[] { pages[0] }, ignored), Rows(new[] { pages[0] }, null, null, -24)
        })
            Assert.Empty(RepairSources.Find(Target(9201), rows, Registration(9201), default));
    }

    [Fact]
    public void ManualLinkPreservesFolderAndRejectsUntrustedCustomUrls()
    {
        var page = Release(-24, OnSite(-24));
        var prefs = new PackPreferences().Change(new[] { -24 }, p =>
            p with { LinkedFolder = "MY FOLDER", CustomUrl = Folder });
        var found = RepairSources.Find(Target(9123), Rows(new[] { page }, prefs), null, default);
        Assert.Equal(2, found.Count);
        Assert.Equal(Folder, found[0].Source.Url);
        Assert.Contains("文件夹", found[0].Title);
        Assert.True(found[0].Linked);
        var changed = prefs.Change(new[] { -24 }, p => p with { CustomUrl = "https://drive.google.com.example/files/abc" });
        var item = Assert.Single(RepairSources.Find(Target(), Rows(new[] { page }, changed), null, default));
        Assert.True(item.Source.IsDiva);
    }

    [Fact]
    public void DriveAliasesDoNotDuplicateOrBypassPatchMetadata()
    {
        var prefs = new PackPreferences().Change(new[] { 12 }, p => p with
        {
            LinkedFolder = "My folder", CustomUrl = "https://drive.google.com/open?id=abc321&resourcekey=custom_key"
        });
        var release = Release(12, new PackSource("Full download", Drive));
        var item = Assert.Single(RepairSources.Find(Target(), Rows(new[] { release }, prefs), null, default));
        Assert.Equal("Full download", item.Source.Label);
        Assert.Equal("custom_key", DriveLink.Parse(item.Source.Url).ResourceKey);
        Assert.DoesNotContain("custom_key", item.Title + item.Detail);
        var partial = Release(12, new PackSource("Patch v1.0 to v2.0", Drive), new PackSource("Alternative", Drive + "?usp=sharing"));
        Assert.Empty(RepairSources.Find(Target(), Rows(new[] { partial }, prefs), null, default));
    }

    [Fact]
    public void GenuineDriveCaptionsAndFoldersRemainEligibleWhileMultiPartAndInstructionsAreHidden()
    {
        var release = Release(12, new PackSource("Google Drive download link", Drive),
            new PackSource("Drive", Folder, FileName: "Bundle"));
        var choices = RepairSources.Find(Target(), Rows(new[] { release }), null, default);
        Assert.Equal(2, choices.Count);
        Assert.True(RepairSources.IsRepairArchive("Bundle 2.1.RAR"));
        Assert.False(RepairSources.IsRepairArchive("download_link_v2.zip"));
        Assert.False(RepairSources.IsRepairArchive("part1.part002.rar"));
        Assert.False(RepairSources.IsRepairArchive("update v1.1 to 2.0.7z"));
        var ambiguous = Release(12, new PackSource("Pack", Drive),
            new PackSource("Alias", "https://drive.google.com/drive/folders/abc321"));
        Assert.Empty(RepairSources.Find(Target(), Rows(new[] { ambiguous }), null, default));
    }

    [Fact]
    public void PatchInstructionsBadUrlsAndSplitArchivesDoNotEnterRepairList()
    {
        foreach (var source in new[]
        {
            OnSite(-24, "Readme.zip"), OnSite(-24, "pack.7z", 101), OnSite(-24, "pack.part01.rar"),
            OnSite(-24, "pack.7z", PackArchive.MaximumBytes + 1), new PackSource("manual.7z.001", Drive),
            OnSite(-24, "Hot Fix.zip"), OnSite(-23), OnSite(-24, "update_only.rar"), OnSite(-24, "note.txt"),
            new PackSource("更新包", Drive), new PackSource("alt", Drive, FileName: "patch.zip"),
            new PackSource("manual_download_links_v3.zip", Drive), new PackSource("f", "https://invalid.localhost/p.7z")
        })
            Assert.Empty(RepairSources.Find(Target(), Rows(new[] { Release(-24, source) }), null, default));
    }

    [Fact]
    public void OnlyStrongUnambiguousTitleOrPvSuggestionsAreListedAndNeverSaved()
    {
        var basePage = Release(-24, OnSite(-24));
        var target = Target(9201, 9202, 9203);
        var rows = Rows(new[] { basePage });
        Assert.Empty(RepairSources.Find(target, rows, Registration(9120), default));
        Assert.Empty(RepairSources.Find(target, rows, Registration(9201, 9300), default));
        Assert.False(Assert.Single(RepairSources.Find(target, rows, null, default)).Linked);
        var renamed = Rows(new[] { basePage with { Title = "Renamed" } });
        var match = Assert.Single(RepairSources.Find(target, renamed, Registration(9202, 9203), default));
        Assert.False(match.Linked);
        Assert.Contains("PV 重合 2 / 3", match.Evidence);
        Assert.Empty(RepairSources.Find(target, renamed, null, default));
        Assert.False(renamed.Single(r => r.Id == -24).Installed);
        Assert.Equal(0, renamed.Single(r => r.Local != null).Id);
        Assert.Throws<OperationCanceledException>(() => RepairSources.Find(target, rows, null, new CancellationToken(true)));
    }
}
