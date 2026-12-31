using System.Net;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PackLinkMatcherTests
{
    private static LocalSongPack Local(string name, string author = "Composer", string? folder = null) =>
        new(folder ?? name, name, author, "1.0", 0, 0);

    private static SongPackRelease Release(int id, string title, string? author = "Composer") =>
        new() { Id = id, Title = title, Author = author, Version = "2.0", Updated = 1000 };

    private static PackCatalog Catalog(params SongPackRelease[] releases) =>
        new() { Releases = releases.ToDictionary(r => r.Id) };

    private static string Add(PackWorkspace temp, string name, int pv)
    {
        var root = temp.CreatePack(Path.Combine("Mods", name), "1.0", pv);
        var config = Path.Combine(root, "config.toml");
        File.WriteAllText(config, $"name='{name}'\nauthor='Composer'\nversion='1.0'\ninclude=['.']\n");
        return config;
    }

    [Fact]
    public void UnicodeAndExplicitMirrorsMatchOnceWhileVariantsNeedReview()
    {
        var releases = Catalog(Release(111, "Blue Rain"), Release(-12, "Blue Rain") with { LinkedGameBananaId = 111 },
            Release(122, "島 - Song Pack [v1.1]"), Release(123, "Next Pack 3"), Release(-1, "Next Pack 2"),
            Release(185, "Another name"), Release(158, "Aster", "未知作者"));
        var locals = new[] { Local("Ｂｌｕｅ RAIN", "com_poser"), Local("島 Song Pack"),
            Local("Next Pack 2", "Someone"), Local("Config", folder: "Another name"), Local("Aster", "未知作者") };
        var found = PackLinkMatcher.Find(SongPackLibrary.Build(releases, new(), locals));
        Assert.Equal(5, found.Count);
        var recommended = Assert.Single(found.Where(m => m.Recommended));
        Assert.Equal(111, recommended.Release.Id);
        Assert.Equal(-12, recommended.Release.MirrorId);
        Assert.True(found.Single(m => m.Release.Id == 122).SimilarName);
        Assert.Contains(found, m => m.Release.Id == -1);
        Assert.DoesNotContain(found, m => m.Release.Id == 123);
    }

    [Fact]
    public void PrivateDecisionsAndAlreadyLinkedFoldersStayOutOfThePicker()
    {
        var releases = Catalog(Release(1, "Test"), Release(-1, "Test"), Release(2, "Test"),
            Release(3, "Test"), Release(4, "Test")) with { Unavailable = new[] { 2 } };
        var prefs = new PackPreferences().Change(new[] { 1 }, p => p with { Ignored = true })
            .Change(new[] { -1 }, p => p with { LinkedFolder = "Deleted" });
        var rows = SongPackLibrary.Build(releases, prefs,
            new[] { Local("Test"), Local("Test", folder: "Already") with { PageId = 3 } });
        Assert.Equal(4, Assert.Single(PackLinkMatcher.Find(rows)).Release.Id);
    }

    [Fact]
    public void AmbiguousMatchesInEitherDirectionAreNeverRecommended()
    {
        var locals = new[] { Local("First"), Local("First", folder: "copy"), Local("Second") };
        var rows = SongPackLibrary.Build(Catalog(Release(11, "First"), Release(-42, "Second"), Release(43, "Second")), new(), locals);
        var found = PackLinkMatcher.Find(rows);
        Assert.Equal(4, found.Count);
        Assert.All(found, item => Assert.False(item.Unique || item.Recommended));
    }

    private const string Html = "<table><tbody><tr><td>009201<td>One<td>Test<td><a href=/post/11>Song</a>" +
        "<tr><td>9202<td>Two<td>Test<td><a href='https://divamodarchive.com/post/11'>More</a>" +
        "<tr><td>9202<td>Two<td>Test<td><a href='/post/11'>Duplicate</a>" +
        "<tr><td>9203<td><a href=/post/13>Reserved by</a><td>Example<td>2000-01-01" +
        "<tr><td>9204<td>Other<td>Test<td><a href=https://example.com/post/32>Other</a>" +
        "<tr><td>9205<td>Stock<td>Test<td>MM+</tbody></table>";

    [Fact]
    public void RegistryOnlyCountsExplicitPostLinksFromTheSourceColumn()
    {
        var index = PackPvIndex.Parse(Html, default);
        Assert.Equal(new[] { 9201, 9202 }, Assert.Single(index.ByPost).Value);
        Assert.Throws<InvalidDataException>(() => PackPvIndex.Parse("<html>login</html>", default));
        Assert.Throws<OperationCanceledException>(() => PackPvIndex.Parse(Html, new CancellationToken(true)));
    }

    [Fact]
    public void RegistrationsAreEvidenceButNeverAutoAssociateDifferentNamesOrDisjointSongs()
    {
        var rows = SongPackLibrary.Build(Catalog(Release(-11, "Renamed"), Release(-12, "Other")), new(),
            new[] { Local("Previous"), Local("Other") });
        var index = PackPvIndex.Parse(Html, default);
        index.ByPost[-12] = new[] { 9250, 9251, 9252 };
        var ids = new Dictionary<string, int[]> { ["Previous"] = new[] { 9201, 9202, 9250 }, ["Other"] = new[] { 9299 } };
        var found = PackLinkMatcher.Find(rows, index, ids);
        Assert.Equal(2, found.Count);
        var renamed = found.Single(x => x.Release.Id == -11);
        Assert.True(renamed.ByPvOnly);
        Assert.Equal("PV 重合 2 / 3", renamed.Evidence);
        var disjoint = found.Single(x => x.Release.Id == -12);
        Assert.True(disjoint.Disjoint);
        Assert.Equal("PV 未重合", disjoint.Reason);
        Assert.All(found, s => Assert.False(s.Recommended));
    }

    [Fact]
    public async Task ConfirmedBatchSurvivesRestartWithoutChangingConfigOrInventingAnInstall()
    {
        using var temp = new PackWorkspace();
        var path = Add(temp, "First", 9201);
        Add(temp, "Second", 9203);
        var original = File.ReadAllBytes(path);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Catalog(Release(-11, "First"), Release(22, "Second")));
        var requests = new List<string>();
        using var http = new HttpClient(new MetadataHandler(requests));
        var session = new SongPackSession(temp.Mods, store, diva: new DivaPackClient(http));
        await session.ScanAsync(default);
        var selected = await session.SuggestLinksAsync(default);
        Assert.Equal(2, selected.Count);
        Assert.Equal(PackPvIndex.Address, Assert.Single(requests));
        Assert.Empty(store.ReadPreferences().Items);
        Assert.Equal("PV 重合 1 / 1", selected.Single(s => s.Release.Id == -11).Evidence);
        await session.SuggestLinksAsync(default);
        Assert.Single(requests);
        await session.LinkManyAsync(selected, default);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(temp.Mods, "First", "mod.json")));
        var next = new SongPackSession(temp.Mods, store);
        await next.ScanAsync(default);
        Assert.Equal(2, next.Rows.Count);
        Assert.All(next.Rows, row =>
        {
            Assert.True(row.UpdateAvailable && row.Installed && row.Preference.Seen);
            Assert.Null(row.Receipt);
            Assert.Empty(row.Preference.History);
            Assert.Equal(row.Release.Stamp, row.Preference.ObservedAt.Stamp);
            Assert.Equal("1.0", row.VersionText);
            Assert.Equal("2.0", row.RemoteText);
        });
        next.Link(-11, null);
        Assert.Equal("First", next.Rows.Single(r => r.Id == 0).Local.Folder);
    }

    [Fact]
    public async Task StaleDuplicateOrCancelledBatchesLeaveEveryDecisionUntouched()
    {
        using var temp = new PackWorkspace();
        Add(temp, "One", 9201);
        var file = Add(temp, "Two", 9202);
        var store = new SongPackStore(temp.Mods, temp.Root);
        store.Save(Catalog(Release(11, "One"), Release(22, "Two")));
        var session = new SongPackSession(temp.Mods, store);
        await session.ScanAsync(default);
        var selected = await session.SuggestLinksAsync(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync(new[] { selected[0], selected[0] }, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.LinkManyAsync(selected, new CancellationToken(true)));
        File.WriteAllText(file, File.ReadAllText(file).Replace("1.0", "3.0"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.LinkManyAsync(selected, default));
        Assert.Empty(store.ReadPreferences().Items);
        Assert.Empty(session.Preferences.Items);
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        private readonly List<string> urls;
        internal MetadataHandler(List<string> urls) => this.urls = urls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Html) });
        }
    }
}
