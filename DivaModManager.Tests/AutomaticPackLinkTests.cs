using System.Net;
using System.Text;
using System.Text.Json;
using DivaModManager.Batch;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class AutomaticPackLinkTests
{
    private static SongPackRelease Page(int id, string title = "夜行列车", string author = "Studio A") =>
        new() { Id = id, Title = title, Author = author, Version = "3.0", Updated = 1000 };

    private static LocalSongPack Local(string folder = "旧目录", string title = "夜行列车", string? author = "Studio A") =>
        new(folder, title, author, "1.0", 0, 0);

    private static PackCatalog Complete(params SongPackRelease[] pages)
    {
        var entries = pages.Append(Page(-900, "云盘参照")).Append(Page(900, "香蕉网参照")).ToDictionary(p => p.Id);
        return new PackCatalog { Releases = entries, CompleteLinks = new LinkCatalogSnapshot(DateTimeOffset.UtcNow, entries.Keys.ToArray()) };
    }

    private static PackPvIndex Registration(int post, params int[] pvs)
    {
        var dma = new Dictionary<int, int[]> { [-900] = [120001] };
        var gb = new Dictionary<int, int[]>();
        (post > 0 ? gb : dma)[post] = pvs;
        return new PackPvIndex(DateTimeOffset.UtcNow, dma)
        {
            BananaHints = gb, Titles = new() { [post] = pvs.ToDictionary(pv => pv, pv => new[] { $"Track {pv}" }) }
        };
    }

    private static IReadOnlyList<PackLinkSuggestion> Find(PackCatalog catalog, LocalSongPack[] locals, int[] numbers,
        PackPvIndex? index = null, PackPreferences? preferences = null, string trackName = "Track")
    {
        preferences ??= new();
        index ??= Registration(-900, 120001);
        var rows = SongPackLibrary.Build(catalog, preferences, locals);
        var info = new PackLinkMatcher.LinkData(catalog, index, rows, true, preferences);
        foreach (var local in locals)
            info.Add(local.Folder, numbers.ToDictionary(pv => pv, pv => new[] { $"{trackName} {pv}" }));
        return info.Match(rows, default);
    }

    [Fact]
    public void RegistrationSeparatesActualPostsFromCanonicalReferencesInReservationNotes()
    {
        const string html = """
            <table><tbody>
            <tr><td>9210<td>Sea &amp; Sky<td>海と空<td><a href=/post/19>One</a>
            <tr><td>9211<td class=red-background>Author<td class=red-background>Title &amp; stars - Pack <a href=https://gamebanana.com/mods/20>page</a><td>1970-01-01
            <tr><td>9212<td class=red-background>Author<td class=red-background>Title <a href=https://gamebanana.com.example/mods/21>other</a><td>1970-01-01
            <tr><td>9213<td class=red-background>Author<td class=red-background>Title <a href=https://gamebanana.com/mods/22>one</a> <a href=https://gamebanana.com/mods/23>two</a><td>1970-01-01
            <tr><td>9214<td><a href=https://gamebanana.com/mods/24>Author</a><td>Unverified<td>1970-01-01
            <tr><td>9215<td>Game<td><a href=https://gamebanana.com/mods/25>link</a><td>MM+
            </tbody></table>
            """;
        var index = PackPvIndex.Parse(html, default);
        Assert.True(index.IsUsable && index.HasTitles);
        Assert.Equal([9210], Assert.Single(index.ByPost).Value);
        Assert.Equal([9211], Assert.Single(index.BananaHints).Value);
        Assert.Equal("Title & stars", Assert.Single(index.Titles[20][9211]));
        Assert.Equal(["Sea & Sky", "海と空"], index.Titles[-19][9210]);
    }

    [Fact]
    public void ReadsBothNamesOnlyForNonStockSongsWithAnAudioReference()
    {
        using var temp = new PackWorkspace();
        var pack = temp.CreatePack("Folder", "1", 1, 9523);
        File.AppendAllText(Path.Combine(pack, "rom", "mod_pv_db.txt"),
            "pv_9523.song_name_en=sea / 海\npv_9524.song_name=fragment\npv_9525.song_file_name=a.ogg\n");
        var songs = SongCatalogService.ReadPackTrackNames(pack, default);
        Assert.Equal(9523, Assert.Single(songs).Key);
        Assert.Equal(["Test 9523", "sea / 海"], songs[9523]);
        Assert.ThrowsAny<OperationCanceledException>(() => SongCatalogService.ReadPackTrackNames(pack, new(true)));
    }

    [Theory]
    [InlineData(27)]
    [InlineData(-27)]
    public void AUniqueNameAuthorOrSeveralVerifiedSongsCanIdentifyAPage(int id)
    {
        var release = Page(id, "夜行列车", "STUDIO_A");
        var same = Assert.Single(Find(Complete(release), [Local()], [9101]));
        Assert.True(same.CanAutoLink);
        var pvs = new[] { 9101, 9102, 9103, 9104 };
        var tracks = Assert.Single(Find(Complete(release), [Local(author: null)], pvs, Registration(id, pvs)));
        Assert.True(tracks.CanAutoLink);
        Assert.Equal(4, tracks.Proof.SameSongs);
        var edit = Assert.Single(Find(Complete(release), [Local(author: "编谱小组")], pvs, Registration(id, pvs)));
        Assert.False(edit.CanAutoLink);
        Assert.Contains("作者", edit.Reason);
        var team = Assert.Single(Find(Complete(release with { Studio = "编谱小组" }),
            [Local(author: "编谱小组 Team")], pvs, Registration(id, pvs)));
        Assert.True(team.CanAutoLink);
        var wrong = Assert.Single(Find(Complete(release), [Local()], pvs, Registration(id, pvs), trackName: "Another"));
        Assert.False(wrong.CanAutoLink);
        Assert.Contains("曲名", wrong.Reason);
        Assert.Contains("Another 9101", wrong.Proof.Detail);
        Assert.Contains("Track 9101", wrong.Proof.Detail);
        Assert.Contains("Track 9101", tracks.Proof.Detail);
        Assert.DoesNotContain("Track 9104", tracks.Proof.Detail);
    }

    [Theory]
    [InlineData("未知作者")]
    [InlineData("UNKNOWN")]
    [InlineData("anonymous")]
    [InlineData("Various Artists")]
    [InlineData("N/A")]
    public void PlaceholderAuthorsAreNotIndependentEvidence(string author)
    {
        var found = Find(Complete(Page(14, author: author)), [Local(author: author)], [9100]);
        Assert.False(Assert.Single(found).CanAutoLink);
    }

    [Fact]
    public void NoSongsAndEditionLabelsAndWithheldAliasesCannotPromoteAnUnverifiedMatch()
    {
        var empty = Assert.Single(Find(Complete(Page(14)), [Local()], []));
        Assert.False(empty.CanAutoLink);
        Assert.Equal("本地信息不足", empty.Reason);
        var edition = Page(14, "Moonlight | Hard");
        var local = Local(title: "Moonlight");
        Assert.False(Assert.Single(Find(Complete(edition), [local], [9101])).CanAutoLink);
        var ignored = new PackPreferences().Change([13], p => p with { Ignored = true });
        var result = Assert.Single(Find(Complete(edition, Page(13, "Moonlight")), [local], [9101], preferences: ignored));
        Assert.Equal("同名发布页", result.Reason);
        Assert.False(result.CanAutoLink || result.Recommended);
    }

    [Fact]
    public void CreatorAndStudioFieldsAreIndependentOfWebMetadataAndAcknowledgements()
    {
        using var json = JsonDocument.Parse("""
            {"_idRow":12,"_sName":"夜行列车","_tsDateAdded":10,"_aGame":{"_idRow":16522},
             "_aRootCategory":{"_idRow":17345},"_aSubmitter":{"_sName":"Uploader"},
             "_aStudio":{"_sName":"Star Studio"},
             "_aCredits":{"Key Authors":[["Lily","Editor",123,"https://example.org/"],null,[]],
                          "Special Thanks":[["Jade","Tester",45,""]],"Creators":[["Alice"]]}}
            """);
        var page = SongPackClient.Parse(json.RootElement);
        Assert.Equal(["Lily", "Alice"], page.Credits);
        Assert.Equal("Star Studio", page.Studio);
        var pvs = new[] { 9101, 9102, 9103 };
        bool Accept(string author) => Assert.Single(Find(Complete(page), [Local(author: author)], pvs, Registration(12, pvs))).CanAutoLink;
        Assert.True(Accept("Star Studio Team"));
        Assert.True(Accept("Made by Lily and Alice"));
        Assert.False(Accept("Jade"));
        Assert.False(Accept("Editor"));
    }

    [Fact]
    public void CrossReferenceToAnotherAuthorAndCommonPatchesRemainSeparate()
    {
        var gb = Page(22);
        var dm = Page(-12, author: "Other Author") with { LinkedGameBananaId = 22 };
        var mentioned = gb with { Sources = [new PackSource("正文", dm.Page) { InDescription = true }] };
        foreach (var catalog in new[]
        {
            Complete(gb, dm), Complete(mentioned, dm),
            Complete(Upload(22, "patch.zip"), Upload(-12, "patch.zip")),
            Complete(Upload(22, "Night Rain.zip") with
                { Sources = [.. Upload(22, "Night Rain.zip").Sources, new PackSource("其他文件", "https://drive.google.com/open?id=123")] },
                Upload(-12, "Night Rain.zip"))
        })
        {
            var result = Find(catalog, [Local()], [9201], Registration(-12, 9201));
            Assert.Equal(2, result.Count);
            Assert.All(result, m => Assert.False(m.CanAutoLink));
        }
    }

    [Fact]
    public void AnotherVolumeMentionedInTheDescriptionDoesNotHideTheActualDownloadMirror()
    {
        var second = Page(-22, "夜行列车 2");
        var third = Page(-23, "夜行列车 3");
        var gb = Page(20, "夜行列车 3") with
        {
            Sources = [new PackSource("下载", third.Page), new PackSource("其他作品", second.Page) { InDescription = true }]
        };
        var result = Assert.Single(Find(Complete(gb, second, third), [Local(title: third.Title)], [9101], Registration(-23, 9101)));
        Assert.True(result.CanAutoLink);
        Assert.Equal(20, result.Release.Id);
        Assert.Equal(-23, result.Release.MirrorId);
    }

    [Fact]
    public void AnUpdatedVersionLabelDoesNotInvalidateAnOtherwiseUnchangedIdentity()
    {
        var before = PackLinkMatcher.Identity(Local(), Page(17, "夜行列车 [v1.0]"), "tracks");
        var after = PackLinkMatcher.Identity(Local(), Page(17, "夜行列车 [v3.2]"), "tracks");
        Assert.Equal(before, after);
        Assert.NotEqual(before, PackLinkMatcher.Identity(Local(), Page(17, "夜行列车 2"), "tracks"));
    }

    [Fact]
    public void HiddenDuplicatesDifferentEditionsAndPreviouslyUnlinkedFoldersStayManual()
    {
        var a = Page(12, "Set Pack 2");
        var b = Local("Set Pack 3", "Set Pack 2");
        Assert.False(Assert.Single(Find(Complete(a), [b], [9501])).CanAutoLink);
        var releases = Complete(Page(10), Page(-11));
        Assert.All(Find(releases, [Local()], [9501]), m => Assert.False(m.CanAutoLink));
        Assert.All(Find(Complete(Page(10)), [Local(), Local("外部副本")], [9501]), m => Assert.False(m.CanAutoLink));
        var prefs = new PackPreferences().Change([10], p => p with { UnlinkedFolder = Local().Folder });
        Assert.False(Assert.Single(Find(Complete(Page(10)), [Local()], [9501], preferences: prefs)).CanAutoLink);
    }

    [Fact]
    public void OneSharedChartCannotBindAnotherPackOrACollection()
    {
        var catalog = Complete(Page(-19));
        var index = Registration(-19, 9201, 9202, 9203, 9204);
        Assert.False(Assert.Single(Find(catalog, [Local()], [9201], index)).CanAutoLink);
        Assert.Empty(Find(catalog, [Local(title: "本机单曲")], [9201], index));
        Assert.False(Assert.Single(Find(catalog, [Local()], [9999], index)).CanAutoLink);
        var collision = Find(catalog, [Local()], [9201], Registration(-900, 9201));
        Assert.Equal(2, collision.Count);
        Assert.All(collision, m => Assert.False(m.CanAutoLink));
        Assert.Equal("其他来源重合", collision.Single(m => m.Release.Id == -19).Reason);
    }

    [Fact]
    public void FilteredIgnoredOccupiedOrStaleCompetitorsMustNotIncreaseConfidence()
    {
        var prefs = new PackPreferences().Change([12], p => p with { Ignored = true })
            .Change([13], p => p with { LinkedFolder = "旧位置" });
        var full = Complete(Page(12), Page(13), Page(14));
        var candidate = Assert.Single(Find(full, [Local()], [9101], preferences: prefs));
        Assert.Equal(14, candidate.Release.Id);
        Assert.False(candidate.CanAutoLink);
        var stale = Complete(Page(19)) with { CompleteLinks = new LinkCatalogSnapshot(DateTimeOffset.UtcNow, [900, -900]) };
        Assert.False(Assert.Single(Find(stale, [Local()], [9101])).CanAutoLink);
    }

    private static SongPackRelease Upload(int id, string archive, long bytes = 12345678)
    {
        var source = id < 0 ? $"https://divamodarchive.com/api/v1/posts/{-id}/download/0" : $"https://gamebanana.com/dl/{id}";
        return Page(id) with { Sources = [new PackSource("Full", source, true, archive, bytes)] };
    }

    [Theory]
    [InlineData("nightrain_8456a.zip", 12345678, "Studio A", true)]
    [InlineData("nightrain_8456a.zip", 12345679, "Studio A", false)]
    [InlineData("nightrain_8456a.zip", 12345678, "Different", false)]
    [InlineData("nightrain_8456a.rar", 12345678, "Studio A", false)]
    [InlineData("nightrain_part2.zip", 12345678, "Studio A", false)]
    public void InferredTwinNeedsMatchingPublisherArchiveAndIndependentTrackEvidence(
        string file, int bytes, string author, bool pair)
    {
        var gb = Upload(22, file, bytes) with { Author = author };
        var catalog = Complete(gb, Upload(-12, "Night Rain.zip"));
        var result = Find(catalog, [Local()], [9201], Registration(-12, 9201));
        Assert.Equal(pair ? 1 : 2, result.Count);
        if (pair)
        {
            var match = Assert.Single(result);
            Assert.True(match.CanAutoLink);
            Assert.Equal(22, match.Release.Id);
            Assert.Equal(-12, match.Release.MirrorId);
            Assert.Equal(-12, match.Proof.MatchedDivaId);
        }
        else
            Assert.All(result, m => Assert.False(m.CanAutoLink));
        var noPv = Find(catalog, [Local()], [9201]);
        Assert.All(noPv, m => Assert.False(m.CanAutoLink));
        var independent = new PackPreferences().Change([-12], p => p.Follow(Page(-12)));
        var saved = Find(catalog, [Local()], [9201], Registration(-12, 9201), independent);
        Assert.All(saved, m => Assert.False(m.CanAutoLink));
    }

    private static string Create(PackWorkspace temp, string folder, string title = "夜行列车", int pv = 9201)
    {
        var root = temp.CreatePack(Path.Combine("Mods", folder), "1.2", pv);
        File.WriteAllText(Path.Combine(root, "config.toml"), $"name='{title}'\nauthor='Studio A'\nversion='1.2'\ninclude=['.']\n");
        File.AppendAllText(Path.Combine(root, "rom", "mod_pv_db.txt"), $"pv_{pv}.song_name_en=Track {pv} / 译名\n");
        return root;
    }

    private static SongPackSession Open(PackWorkspace temp, HttpClient http) =>
        new(temp.Mods, new SongPackStore(temp.Mods, temp.Root), new SongPackClient(http), new DivaPackClient(http));

    [Fact]
    public async Task RegistryOnlyReferencesAreSearchableHintsAndNeverBecomeTargets()
    {
        using var temp = new PackWorkspace();
        Create(temp, "One");
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(23, "Other")));
        store.Save(Registration(-26, 9201));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var plan = await Open(temp, http).MatchAndLinkAsync(null, null, default);
        Assert.Single(plan.Missing);
        var gap = Assert.Single(plan.Gaps).Value;
        Assert.Equal(-26, gap.Reference);
        Assert.Contains("同曲 1", gap.Summary);
        Assert.Empty(plan.Automatic);
        Assert.Empty(plan.Candidates);
        Assert.False(store.IsEnabled);
    }

    [Fact]
    public async Task UnlinkWorksWithoutTheCatalogAndStaysUnlinkedAfterRename()
    {
        using var temp = new PackWorkspace();
        var folder = Create(temp, "One");
        var store = new SongPackStore(temp.Mods, temp.Root);
        var old = Complete(Page(37));
        store.Save(old);
        store.Save(Registration(-900, 9209));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        Assert.Single((await Open(temp, http).MatchAndLinkAsync(null, null, default)).Automatic);
        store.Save(new PackCatalog());
        var next = Open(temp, http);
        await next.ScanAsync(default, false);
        next.Link(37, null!);
        Assert.Null(store.ReadPreferences().Get(37).AutoLinkIdentity);
        Directory.Move(folder, Path.Combine(temp.Mods, "Two"));
        next.RenameFolder("One", "Two");
        Assert.Equal("Two", store.ReadPreferences().Get(37).UnlinkedFolder);
        Assert.Null(store.ReadPreferences().Get(37).LinkedFolder);
        store.Save(old);
        var report = await Open(temp, http).MatchAndLinkAsync(null, null, default);
        Assert.Empty(report.Automatic);
        Assert.Equal("已手动解除", Assert.Single(report.Candidates).Reason);
    }

    [Fact]
    public async Task PastedPageIdCannotReplaceAnIgnoredOrTemporarilyAbsentAssociation()
    {
        using var temp = new PackWorkspace();
        Create(temp, "One");
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(37), Page(38)));
        var prefs = new PackPreferences().Change([37], p => p with { Ignored = true })
            .Change([38], p => p with { LinkedFolder = "Outside" });
        store.Save(prefs);
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var session = Open(temp, http);
        await session.ScanAsync(default, false);
        var local = Assert.Single(session.Rows, row => row.Id == 0).Local;
        Assert.Throws<InvalidOperationException>(() => session.Link(37, local));
        Assert.Throws<InvalidOperationException>(() => session.Link(38, local));
        Assert.Null(store.ReadPreferences().Get(37).LinkedFolder);
        Assert.Equal("Outside", store.ReadPreferences().Get(38).LinkedFolder);
    }

    [Theory]
    [InlineData("author")]
    [InlineData("songs")]
    [InlineData("publisher")]
    public async Task ReplacingAnAutomaticallyAssociatedPackBlocksUnattendedUpdatesBeforeNetwork(string change)
    {
        using var temp = new PackWorkspace();
        var path = Create(temp, "One");
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(37)));
        store.Save(Registration(-900, 9209));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var first = Open(temp, http);
        Assert.Single((await first.MatchAndLinkAsync(null, null, default)).Automatic);
        Assert.Null(PackLinkMatcher.VerifyIdentity(first.Rows.Single(r => r.Id == 37), path, default));
        if (change == "publisher")
            store.Save(Complete(Page(37, author: "New author")));
        else
        {
            var file = change == "author" ? Path.Combine(path, "config.toml") : Path.Combine(path, "rom", "mod_pv_db.txt");
            File.WriteAllText(file, File.ReadAllText(file).Replace("Studio A", "Different").Replace("Track 9201", "Different"));
        }
        var session = Open(temp, http);
        await session.ScanAsync(default, false);
        var result = await BatchPackUpdates.RunAsync(session, session.Rows.Single(r => r.Id == 37),
            () => throw new InvalidOperationException("Unexpected download"), null, default);
        Assert.Equal(BatchState.NeedsReview, result.State);
        Assert.Contains("自动关联", result.Message);
        Assert.False(result.Changed);
    }

    [Fact]
    public async Task RealCommandRefreshesOnlyPublicMetadataAndPreservesTrackingAndDiscovery()
    {
        using var temp = new PackWorkspace();
        var first = Create(temp, "private-folder-1");
        Create(temp, "private-folder-2", "另一个包", 9202);
        Create(temp, "private-folder-3", "没有候选", 9357);
        var before = File.ReadAllBytes(Path.Combine(first, "config.toml"));
        var store = new SongPackStore(temp.Mods, temp.Root);
        var older = DateTimeOffset.UtcNow.AddDays(-4);
        store.Save(new PackCatalog { LastRefresh = older, LastDivaRefresh = older, LastDivaId = 11 });
        var prefs = new PackPreferences().Change([37], p => p with { Seen = true, Skipped = "old", FollowedAt = PackRevision.From(Page(37)) })
            .Change([82], p => p with { Ignored = true });
        store.Save(prefs);
        using var handler = new CatalogServer();
        using var client = new HttpClient(handler);
        var session = Open(temp, client);
        var review = await session.MatchAndLinkAsync(null, null, default);
        Assert.Equal(3, review.Total);
        Assert.Equal(37, Assert.Single(review.Automatic).Release.Id);
        Assert.Equal(1, review.ToReview);
        Assert.Equal(2, review.Candidates.Length);
        Assert.Equal("private-folder-3", Assert.Single(review.Missing).Folder);
        Assert.Equal(4, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, address => address.Contains("private-folder", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(first, "config.toml")));
        Assert.False(File.Exists(Path.Combine(first, "mod.json")));
        Assert.Equal(older, session.Catalog.LastRefresh);
        Assert.Equal(older, session.Catalog.LastDivaRefresh);
        Assert.Equal(11, session.Catalog.LastDivaId);
        var next = Open(temp, client);
        var again = await next.MatchAndLinkAsync(null, null, default);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Empty(again.Automatic);
        var row = Assert.Single(next.Rows, r => r.Id == 37);
        Assert.Equal("1.2", row.VersionText);
        Assert.Equal("3.0", row.RemoteText);
        Assert.True(row.UpdateAvailable && row.Following);
        Assert.Equal("old", row.Preference.Skipped);
        Assert.NotNull(row.Preference.AutoLinkReason);
        Assert.Null(row.Receipt);
        Assert.Empty(row.Preference.History);
        Assert.True(next.Preferences.Get(82).Ignored);
        Assert.False(next.Rows.Single(r => r.Id == 38).Installed);
        await next.LinkManyAsync([again.Candidates.Single(c => c.Release.Id == 38)], default);
        Assert.Equal("private-folder-2", store.ReadPreferences().Get(38).LinkedFolder);
        Assert.Null(store.ReadPreferences().Get(38).AutoLinkReason);
        Assert.Null(store.ReadPreferences().Get(-12).LinkedFolder);
        next.Link(37, null!);
        var third = Open(temp, client);
        var manual = await third.MatchAndLinkAsync(null, null, default);
        Assert.Empty(manual.Automatic);
        Assert.Equal("已手动解除", Assert.Single(manual.Candidates).Reason);
        Assert.Null(store.ReadPreferences().Get(37).LinkedFolder);
    }

    [Fact]
    public async Task CrossPostSurvivesRestartAndACancelledReviewDoesNotChangeEitherSource()
    {
        using var temp = new PackWorkspace();
        Create(temp, "One");
        Create(temp, "Two", "未匹配", 9202);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Upload(37, "night_rain_f2a2b.zip"), Upload(-12, "Night Rain.zip")));
        store.Save(Registration(-12, 9201));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var session = Open(temp, http);
        var report = await session.MatchAndLinkAsync(new HashSet<string> { "one" }, null, default);
        Assert.Equal(1, report.Total);
        Assert.Equal(-12, Assert.Single(report.Automatic).Proof.MatchedDivaId);
        var next = Open(temp, http);
        await next.ScanAsync(default, false);
        var row = Assert.Single(next.Rows, r => r.MatchesPage(-12));
        Assert.Equal(37, row.Id);
        Assert.True(row.Installed);
        Assert.Equal("One", row.Local.Folder);
        var old = File.ReadAllBytes(store.PreferencesPath);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.MatchAndLinkAsync(null, null, new(true)));
        Assert.Equal(old, File.ReadAllBytes(store.PreferencesPath));
        next.Link(37, null!);
        var again = await Open(temp, http).MatchAndLinkAsync(null, null, default);
        Assert.Empty(again.Automatic);
        Assert.Equal(2, again.Candidates.Length);
    }

    [Theory]
    [InlineData("/apiv6/Mod/ByCategory")]
    [InlineData("/apiv11/Mod/Multi")]
    [InlineData("/api/v1/posts")]
    [InlineData("/pv_spreadsheet")]
    [InlineData("short-list")]
    [InlineData("short-details")]
    [InlineData("duplicate")]
    [InlineData("diva-duplicate")]
    [InlineData("diva-partial")]
    [InlineData("empty-titles")]
    public async Task FailedOrIncompleteMetadataDoesNotPromoteStaleCachedMatches(string unavailable)
    {
        using var temp = new PackWorkspace();
        Create(temp, "One");
        var store = new SongPackStore(temp.Mods, temp.Root);
        var cached = Complete(Page(37));
        store.Save(cached with { CompleteLinks = cached.CompleteLinks with { Fetched = DateTimeOffset.UtcNow.AddDays(-5) } });
        store.Save(Registration(-900, 9209) with { Fetched = DateTimeOffset.UtcNow.AddDays(-5) });
        using var client = new HttpClient(new CatalogServer { Fail = unavailable });
        var report = await Open(temp, client).MatchAndLinkAsync(null, null, default);
        Assert.Empty(report.Automatic);
        Assert.Single(report.Candidates);
        Assert.Contains("未自动关联", report.Notice);
        Assert.False(store.IsEnabled);
    }

    [Fact]
    public async Task LaterLocalOrPreferenceEditsInvalidateAnOpenReviewAtomically()
    {
        using var temp = new PackWorkspace();
        var local = Create(temp, "First");
        Create(temp, "Second", "另一个包", 9202);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(37, author: "Other"), Page(38, "另一个包", "Other")));
        store.Save(Registration(-900, 9209));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var session = Open(temp, http);
        var review = await session.MatchAndLinkAsync(null, null, default);
        Assert.Equal(2, review.Candidates.Length);
        File.AppendAllText(Path.Combine(local, "rom", "mod_pv_db.txt"), "pv_9201.song_name_en=Renamed\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync(review.Candidates, default));
        Assert.False(store.IsEnabled);
        var fresh = await session.MatchAndLinkAsync(null, null, default);
        store.Save(new PackPreferences().Change([38], p => p with { Ignored = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync(fresh.Candidates, default));
        Assert.True(store.ReadPreferences().Get(38).Ignored);
        Assert.Null(store.ReadPreferences().Get(37).LinkedFolder);
        Assert.Empty(session.Preferences.Items);
    }

    [Fact]
    public async Task ScopeIsFixedAndHiddenDuplicatesAreIncludedInTheUniquenessCheck()
    {
        using var temp = new PackWorkspace();
        Create(temp, "Unselected", "第二曲包", 9210);
        Create(temp, "Hidden");
        Create(temp, "Selected");
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(37), Page(38, "第二曲包")));
        store.Save(Registration(-900, 9209));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var session = Open(temp, http);
        var scope = new HashSet<string> { "Selected" };
        var matching = session.MatchAndLinkAsync(scope, null, default);
        scope.Add("Unselected");
        var review = await matching;
        var candidate = Assert.Single(review.Candidates);
        Assert.Equal("Selected", candidate.Local.Folder);
        Assert.False(candidate.Unique);
        Assert.Empty(review.Automatic);
        Assert.False(store.IsEnabled);
        await session.LinkManyAsync([candidate], default);
        Assert.Equal("Selected", store.ReadPreferences().Get(37).LinkedFolder);
        var remaining = await session.MatchAndLinkAsync(null, null, default);
        Assert.Equal("Unselected", Assert.Single(remaining.Automatic).Local.Folder);
        Assert.Equal("Hidden", Assert.Single(remaining.Missing).Folder);
    }

    [Fact]
    public async Task AHandPickedPostMustStillBeAvailableAndCannotOverrideAnotherFolder()
    {
        using var temp = new PackWorkspace();
        Create(temp, "One");
        Create(temp, "Two", "Second", 9220);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Complete(Page(37, "No similarity")));
        store.Save(Registration(-900, 9230));
        using var http = new HttpClient(new CatalogServer { FailOnRequest = true });
        var session = Open(temp, http);
        var review = await session.MatchAndLinkAsync(null, null, default);
        Assert.Equal(2, review.Missing.Length);
        var a = PackLinkSuggestion.Manual(review.Missing[0], session.Catalog.Releases[37]);
        var b = PackLinkSuggestion.Manual(review.Missing[1], session.Catalog.Releases[37]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync([a, b], default));
        await session.LinkManyAsync([a], default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync([b], default));
        Assert.Equal(a.Local.Folder, store.ReadPreferences().Get(37).LinkedFolder);
        Assert.Null(store.ReadPreferences().Get(37).AutoLinkReason);
    }

    private sealed class CatalogServer : HttpMessageHandler
    {
        internal string? Fail { get; init; }
        internal bool FailOnRequest { get; init; }
        internal List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (FailOnRequest) throw new InvalidOperationException("Unexpected network request");
            lock (Requests) Requests.Add(uri.AbsoluteUri);
            if (uri.AbsolutePath == Fail)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var payload = uri.AbsolutePath switch
            {
                "/apiv6/Mod/ByCategory" when Fail == "duplicate" =>
                    """[{"_idRow":37,"_tsDateAdded":10},{"_idRow":37,"_tsDateAdded":10}]""",
                "/apiv6/Mod/ByCategory" => """[{"_idRow":37,"_tsDateAdded":10},{"_idRow":38,"_tsDateAdded":10}]""",
                "/apiv11/Mod/Multi" => JsonSerializer.Serialize(new[] { 37, 38 }.Take(Fail == "short-details" ? 1 : 2).Select(id => new
                {
                    _idRow = id, _tsDateAdded = 10, _tsDateUpdated = 1000, _sVersion = "3.0",
                    _aSubmitter = new { _sName = "Studio A" }, _sName = id == 37 ? "夜行列车" : "另一个包",
                    _aGame = new { _idRow = SongPackRelease.GameId }, _aCategory = new { _idRow = SongPackRelease.CategoryId },
                    _aFiles = new[] { new { _idRow = 199, _sFile = "pack.zip", _nFilesize = 2000000 } }
                })),
                "/api/v1/posts" when Fail == "diva-duplicate" =>
                    """[{"id":12,"name":"另一个包","post_type":"Song","time":"2026-01-02T00:00:00Z"},{"id":12,"private":true}]""",
                "/api/v1/posts" when Fail == "diva-partial" =>
                    """[{"id":12,"name":"另一个包","post_type":"Song","time":"2026-01-02T00:00:00Z"},{"id":13,"post_type":"Song","name":"夜行列车"}]""",
                "/api/v1/posts" => """[{"id":12,"name":"另一个包","post_type":"Song","time":"2026-01-02T00:00:00Z"}]""",
                "/pv_spreadsheet" when Fail == "empty-titles" => "<table><tr><td>9202<td><td><td><a href=/post/12>Pack</a></table>",
                "/pv_spreadsheet" => "<table><tr><td>9202<td>Track 9202<td>Name<td><a href=/post/12>Pack</a></table>",
                _ => throw new InvalidOperationException("Unexpected file download or metadata endpoint")
            };
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8) };
            if (uri.AbsolutePath == "/apiv6/Mod/ByCategory" && Fail == "short-list")
                result.Headers.TryAddWithoutValidation("X-GbApi-Metadata_nRecordCount", "75");
            return Task.FromResult(result);
        }
    }
}
