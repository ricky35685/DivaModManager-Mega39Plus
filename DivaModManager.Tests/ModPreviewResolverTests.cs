using System.Net;
using System.Net.Http;
using System.Text;
using DivaModManager.SongPacks;
using Xunit;

namespace DivaModManager.Tests;

public sealed class ModPreviewResolverTests
{
    private sealed class Server(Func<Uri, HttpResponseMessage> response) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(response(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task UsesTheLinkedGameBananaMainImageWhenLocalMetadataHasNoPreview()
    {
        using var server = new Server(uri => uri.AbsolutePath switch
        {
            "/apiv6/Mod/Multi" => Json("""
                [{"_idRow":7,"_sName":"Example","_sProfileUrl":"https://gamebanana.com/mods/7",
                  "_aGame":{"_idRow":16522},
                  "_aPreviewMedia":[{"_sType":"image","_sBaseUrl":"https://images.gamebanana.com/img/ss/mods",
                    "_sFile":"main.jpg","_sFile530":"530-90_main.jpg"}]}]
                """),
            _ => new(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(server);
        var resolver = new ModPreviewResolver(client);

        var image = await resolver.ResolveAsync("Example", new Metadata
        {
            homepage = new Uri("https://gamebanana.com/mods/7")
        }, default);

        Assert.Equal("https://images.gamebanana.com/img/ss/mods/main.jpg", image.AbsoluteUri);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task FindsAUniqueDivaPreviewWhenTheFolderHasNoModJson()
    {
        using var server = new Server(uri => uri.AbsolutePath switch
        {
            "/apiv6/Mod/ByName" => Json("[]"),
            "/api/v1/posts/count" => Json("1"),
            "/api/v1/posts" => Json("""
                [{"id":378,"name":"Cascadia - Bad Boy (★8)",
                  "text":"This mod adds Bad Boy (Nightcore Ver.) by Cascadia.",
                  "images":["https://divamodarchive.com/covers/378.webp"],
                  "post_type":"Song","authors":[]}]
                """),
            _ => new(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(server);
        var resolver = new ModPreviewResolver(client);

        var image = await resolver.ResolveAsync("Bad Boy (Nightcore Ver.)", null, default);

        Assert.Equal("https://divamodarchive.com/covers/378.webp", image.AbsoluteUri);
        Assert.Contains(server.Requests, uri => uri.AbsolutePath == "/api/v1/posts");
    }
}
