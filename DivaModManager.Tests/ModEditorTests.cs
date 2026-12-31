using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Text;
using DivaModManager.UI;
using Tomlyn;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModEditorTests
{
    private static GameConfig Settings(PackWorkspace temp) => new()
    {
        ModsFolder = temp.Mods,
        CurrentLoadout = "一",
        Loadouts = new()
        {
            ["一"] = [new Mod { name = "Demo", enabled = true }, new Mod { name = "Demo2" }],
            ["二"] = [new Mod { name = "demo", enabled = false }]
        }
    };

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../Outside")]
    [InlineData(@"D:\test")]
    [InlineData(@"Folder\Child")]
    [InlineData("music.")]
    [InlineData("music ")]
    [InlineData("Aux.mp3")]
    [InlineData("com².txt")]
    [InlineData("Nul .abc")]
    public void InvalidNamesCannotRenameOrCreateOutsideMods(string name)
    {
        using var temp = new PackWorkspace();
        var path = Directory.CreateDirectory(Path.Combine(temp.Mods, "Demo")).FullName;
        var game = Settings(temp);
        Assert.Throws<InvalidDataException>(() => ModEditorFiles.ModFile(temp.Mods, name, "config.toml"));
        Assert.Throws<InvalidDataException>(() => ModEditorFiles.Rename(game, "Demo", name));
        Assert.True(Directory.Exists(path));
        Assert.Equal("Demo", game.Loadouts["一"][0].name);
    }

    [Fact]
    public void LoadoutNamesAreNotFileNamesOrDuplicateKeys()
    {
        using var temp = new PackWorkspace();
        var game = Settings(temp);
        Assert.Throws<InvalidDataException>(() => ModEditorFiles.LoadoutName(game, "一"));
        Assert.Throws<InvalidDataException>(() => ModEditorFiles.LoadoutName(game, "  "));
        Assert.Equal("A/B", ModEditorFiles.LoadoutName(game, "A/B"));
        Assert.Equal(2, game.Loadouts.Count);
    }

    [Fact]
    public void RenameUpdatesAllPresetsAndOnlyTheMatchingPriorityPaths()
    {
        using var temp = new PackWorkspace();
        var game = Settings(temp);
        var old = temp.CreatePack("Mods/Demo", "1.0");
        var loader = Path.Combine(temp.Root, "config.toml");
        var contents = "priority=[\n 'Demo', # 保留\n 'demo/Nested',\n 'Demo2',\n 'Other/Demo'\n]\n";
        File.WriteAllText(loader, contents);
        var config = File.ReadAllBytes(Path.Combine(old, "config.toml"));
        ModEditorFiles.Rename(game, "Demo", "初音");
        Assert.False(Directory.Exists(old));
        Assert.Equal(config, File.ReadAllBytes(Path.Combine(temp.Mods, "初音", "config.toml")));
        Assert.Equal(contents.Replace("'Demo'", "'初音'").Replace("'demo/", "'初音/"), File.ReadAllText(loader));
        Assert.Equal("初音", game.Loadouts["一"][0].name);
        Assert.True(game.Loadouts["一"][0].enabled);
        Assert.Equal("Demo2", game.Loadouts["一"][1].name);
        Assert.Equal("初音", game.Loadouts["二"][0].name);
        Assert.False(game.Loadouts["二"][0].enabled);
    }

    [Fact]
    public void CaseOnlyRenameKeepsTheSameFolderContentsAndUpdatesReferences()
    {
        using var temp = new PackWorkspace();
        var game = Settings(temp);
        temp.CreatePack("Mods/Demo", "1");
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['Demo', 'Demo/Test']");
        ModEditorFiles.Rename(game, "Demo", "DEMO");
        Assert.Equal("DEMO", Path.GetFileName(Assert.Single(Directory.GetDirectories(temp.Mods))));
        Assert.Equal("DEMO", game.Loadouts["一"][0].name);
        Assert.Equal("priority=['DEMO', 'DEMO/Test']", File.ReadAllText(loader));
    }

    [Fact]
    public void RenameRollsBackDirectoryWhenLoaderCannotBeSaved()
    {
        using var temp = new PackWorkspace();
        var game = Settings(temp);
        var source = temp.CreatePack("Mods/Demo", "1.0");
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['Demo']");
        using (File.Open(loader, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(() => ModEditorFiles.Rename(game, "Demo", "修改"));
            Assert.True(failure is IOException or UnauthorizedAccessException);
        }
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(temp.Mods, "修改")));
        Assert.Equal("priority=['Demo']", File.ReadAllText(loader));
        Assert.Equal("Demo", game.Loadouts["一"][0].name);
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp"));
    }

    [Fact]
    public async Task CreationStagesTheValidatedImageAndPreservesInfoAndPriority()
    {
        using var temp = new PackWorkspace();
        var loader = Path.Combine(temp.Root, "config.toml");
        File.WriteAllText(loader, "priority=['Existing']");
        var file = Path.Combine(temp.Root, "cover.png");
        using (var image = new Bitmap(2, 1))
            image.Save(file, ImageFormat.Png);
        var draft = ModEditorFiles.NewConfig("新模组", "作者", "1.2", "", "第一行\n第二行");
        var result = await ModEditorFiles.CreateAsync(temp.Mods, draft, file, default);
        Assert.Empty(result.Note);
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(result.Folder, "Preview.png")));
        var model = Toml.ToModel(File.ReadAllText(Path.Combine(result.Folder, "config.toml")));
        Assert.Equal("作者", model["author"]);
        Assert.Equal("第一行\n第二行", model["description"]);
        Assert.False(model.ContainsKey("date"));
        Assert.Equal(new[] { "Existing", "新模组" }, new ModConfiguration(loader).Priority);
        await Assert.ThrowsAsync<IOException>(() => ModEditorFiles.CreateAsync(temp.Mods, draft, "", default));
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-create-*"));
    }

    [Fact]
    public async Task InvalidPreviewAndCancellationNeverPublishIncompleteMod()
    {
        using var temp = new PackWorkspace();
        var draft = ModEditorFiles.NewConfig("新模组", "", "", "", "");
        var file = Path.Combine(temp.Root, "bad.jpg");
        File.WriteAllText(file, "invalid image");
        await Assert.ThrowsAsync<InvalidDataException>(() => ModEditorFiles.CreateAsync(temp.Mods, draft, file, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModEditorFiles.CreateAsync(temp.Mods, draft, "", new CancellationToken(true)));
        Assert.Empty(Directory.GetDirectories(temp.Root, ".dmm-create-*"));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Mods));
        Assert.Equal("invalid image", File.ReadAllText(file));
    }

    [Fact]
    public void EditorCanFixBrokenTomlWithoutLosingBomOrOriginalLineEndings()
    {
        using var temp = new PackWorkspace();
        var folder = temp.CreatePack("Mods/Demo", "1");
        var path = Path.Combine(folder, "config.toml");
        const string broken = "# 注释\nenabled = [\n";
        File.WriteAllText(path, broken, new UTF8Encoding(true));
        var document = new ModEditorConfiguration(temp.Mods, "Demo");
        Assert.Equal(broken, document.Text);
        Assert.Throws<InvalidDataException>(() => document.Save(broken));
        Assert.NotNull(document.ErrorOffset);
        Assert.Throws<InvalidDataException>(() => document.Save("enabled = 1"));
        Assert.Equal(broken, File.ReadAllText(path));
        document.Save("# 注释\r\nenabled = true\r\n");
        Assert.Equal("# 注释\nenabled = true\n", File.ReadAllText(path));
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
    }

    [Fact]
    public void EditorDoesNotOverwriteChangesOrInvalidUtf8()
    {
        using var temp = new PackWorkspace();
        var folder = temp.CreatePack("Mods/Demo", "1");
        var path = Path.Combine(folder, "config.toml");
        var document = new ModEditorConfiguration(temp.Mods, "Demo");
        File.WriteAllBytes(path, [255, 0, 159]);
        Assert.Throws<IOException>(() => document.Save("enabled = true"));
        Assert.Throws<InvalidDataException>(() => new ModEditorConfiguration(temp.Mods, "Demo"));
        Assert.Equal(new byte[] { 255, 0, 159 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task MetadataRefreshKeepsUserFieldsAndOldUpdateMarkersEvenWithMissingImages()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.CreatePack("Mods/Demo", "1"), "mod.json");
        const string original = """
            {"custom":123,"homepage":"https://www.gamebanana.com/mods/999/",
             "lastupdate":"2020-04-02T00:00:00Z","skippedupdate":"2020-04-03T00:00:00Z"}
            """;
        File.WriteAllText(file, original, new UTF8Encoding(true));
        using var client = new HttpClient(new Response("/apiv6/Mod/999",
            """{"_sProfileUrl":"https://gamebanana.com/mods/999","_tsDateUpdated":1800000000,"_sDescription":"New"}"""));
        var change = await ModEditorMetadata.FetchAsync(temp.Mods, "Demo", "999", client, default);
        Assert.Null(change.PreviousPage);
        Assert.Equal(original, File.ReadAllText(file));
        change.Save(default);
        var bytes = File.ReadAllBytes(file);
        var saved = ModTransferMetadata.Read(bytes);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Contains("\"custom\": 123", File.ReadAllText(file));
        Assert.Equal(2, saved.lastupdate?.Day);
        Assert.Equal(3, saved.skippedupdate?.Day);
        Assert.Equal("New", saved.description);
        Assert.Null(saved.preview);
    }

    [Fact]
    public async Task FirstAssociationDoesNotReportInstallationOfTheRemoteVersion()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.CreatePack("Mods/Demo", "1"), "mod.json");
        using var client = new HttpClient(new Response("/api/v1/posts/134",
            """{"id":134,"time":"2026-12-01T00:00:00Z","text":"New version","post_type":"Song"}"""));
        var change = await ModEditorMetadata.FetchAsync(temp.Mods, "Demo", "DMA:134", client, default);
        Assert.False(File.Exists(file));
        change.Save(default);
        var metadata = ModTransferMetadata.Read(File.ReadAllBytes(file));
        Assert.Equal(134, metadata.id);
        Assert.Equal("Song", metadata.cat);
        Assert.Null(metadata.lastupdate);
        Assert.Null(metadata.skippedupdate);
    }

    [Fact]
    public async Task MetadataCannotBeWrittenIntoAReplacementFolder()
    {
        using var temp = new PackWorkspace();
        var folder = temp.CreatePack("Mods/Demo", "1");
        using var client = new HttpClient(new Response("/apiv6/Mod/99",
            """{"_sProfileUrl":"https://gamebanana.com/mods/99"}"""));
        var change = await ModEditorMetadata.FetchAsync(temp.Mods, "Demo", "99", client, default);
        Directory.Move(folder, Path.Combine(temp.Root, "previous"));
        Directory.CreateDirectory(folder);
        Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddDays(-1));
        Assert.Throws<IOException>(() => change.Save(default));
        Assert.False(File.Exists(Path.Combine(folder, "mod.json")));
    }

    [Fact]
    public async Task DivaMetadataReassociationRequiresExplicitSaveAndCannotOverwriteNewerLocalData()
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.CreatePack("Mods/Demo", "1"), "mod.json");
        File.WriteAllText(file, """{"homepage":"https://gamebanana.com/mods/22"}""");
        using var client = new HttpClient(new Response("/api/v1/posts/134",
            """{"id":134,"authors":[],"images":[],"text":"Description","post_type":"Song"}"""));
        var change = await ModEditorMetadata.FetchAsync(temp.Mods, "Demo", "DMA:134", client, default);
        Assert.Equal("https://gamebanana.com/mods/22", change.PreviousPage.AbsoluteUri);
        Assert.Equal("https://divamodarchive.com/post/134", change.Page.AbsoluteUri);
        Assert.Throws<OperationCanceledException>(() => change.Save(new CancellationToken(true)));
        File.WriteAllText(file, "later edit");
        Assert.Throws<IOException>(() => change.Save(default));
        Assert.Equal("later edit", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("https://divamodarchive.com/post/134", "/api/v1/posts/134", """{"id":135}""")]
    [InlineData("123", "/apiv6/Mod/123", """{"_sProfileUrl":"https://gamebanana.com/mods/124"}""")]
    [InlineData("123", "/apiv6/Mod/123", "<html>error</html>")]
    public async Task UnexpectedResponseDoesNotCreateMetadata(string input, string route, string response)
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.CreatePack("Mods/Demo", "1"), "mod.json");
        using var client = new HttpClient(new Response(route, response));
        await Assert.ThrowsAsync<InvalidDataException>(() => ModEditorMetadata.FetchAsync(temp.Mods, "Demo", input, client, default));
        Assert.False(File.Exists(file));
    }

    private sealed class Response(string path, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(path, request.RequestUri?.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
