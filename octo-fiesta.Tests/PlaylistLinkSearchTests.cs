using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Deezer;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

public class PlaylistLinkSearchTests
{
    private const string PlaylistJson = """{"id":908622995,"title":"En mode 60","nb_tracks":50,"user":{"name":"Alexandre"}}""";

    [Theory]
    [InlineData("https://www.deezer.com/fr/playlist/908622995")]
    [InlineData("https://www.deezer.com/playlist/908622995?utm_source=share")]
    [InlineData("https://deezer.com/en-gb/playlist/908622995/")]
    public async Task Deezer_ReadsThePlaylistOfAPlaylistLink(string link)
    {
        var requested = new List<string>();
        var service = DeezerWith(requested, request => Json(PlaylistJson));

        var playlist = await service.GetPlaylistByUrlAsync(new Uri(link));

        Assert.Equal("En mode 60", playlist?.Name);
        Assert.Equal(new[] { "https://api.deezer.com/playlist/908622995" }, requested);
    }

    [Theory]
    [InlineData("https://www.deezer.com/fr/album/6575789")]
    [InlineData("https://www.deezer.com.evil.example/playlist/908622995")]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    public async Task Deezer_IgnoresAnyOtherLink(string link)
    {
        var requested = new List<string>();
        var service = DeezerWith(requested, request => Json(PlaylistJson));

        Assert.Null(await service.GetPlaylistByUrlAsync(new Uri(link)));
        Assert.Empty(requested);
    }

    [Fact]
    public async Task Deezer_FollowsAShareLinkToItsPlaylist()
    {
        var requested = new List<string>();
        var service = DeezerWith(requested, request => request.RequestUri!.Host == "link.deezer.com"
            // HttpClient follows the redirect; the response then belongs to the final address
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://www.deezer.com/fr/playlist/908622995?host=1&utm_campaign=share")
            }
            : Json(PlaylistJson));

        var playlist = await service.GetPlaylistByUrlAsync(new Uri("https://link.deezer.com/s/31abcdefghij"));

        Assert.Equal("En mode 60", playlist?.Name);
        Assert.Equal("https://api.deezer.com/playlist/908622995", requested.Last());
    }

    [Fact]
    public async Task Deezer_ShareLinkToSomethingElse_IsIgnored()
    {
        var service = DeezerWith(new List<string>(), request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://www.deezer.com/deezer-links-404")
        });

        Assert.Null(await service.GetPlaylistByUrlAsync(new Uri("https://link.deezer.com/s/31abcdefghij")));
    }

    [Fact]
    public async Task Search3_PlaylistLink_ReturnsOnlyThatPlaylist()
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.GetPlaylistByUrlAsync(It.IsAny<Uri>())).ReturnsAsync(new ExternalPlaylist
        {
            Id = "ext-deezer-playlist-908622995", Name = "En mode 60", Provider = "deezer", ExternalId = "908622995"
        });
        var controller = SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(), metadata,
            "?query=https%3A%2F%2Fwww.deezer.com%2Ffr%2Fplaylist%2F908622995&f=json", out var subsonicCalls);

        var result = await controller.Search3();

        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        var searchResult = json.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
        Assert.Equal("ext-deezer-playlist-908622995", searchResult.GetProperty("album")[0].GetProperty("id").GetString());
        Assert.Equal(1, searchResult.GetProperty("album").GetArrayLength());
        Assert.Empty(subsonicCalls);
        metadata.Verify(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData("https%3A%2F%2Fexample.com%2Fsong")]
    [InlineData("ftp%3A%2F%2Fwww.deezer.com%2Fplaylist%2F1")]
    public async Task Search3_LinkNoProviderRecognizes_IsSearchedAsText(string query)
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new SearchResult());
        var controller = SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(), metadata,
            $"?query={query}&f=json", out _);

        await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync(Uri.UnescapeDataString(query), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Once);
    }

    private static DeezerMetadataService DeezerWith(List<string> requested, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                requested.Add(request.RequestUri!.ToString());
                return respond(request);
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler.Object));
        return new DeezerMetadataService(factory.Object, Options.Create(new SubsonicSettings()));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
}
