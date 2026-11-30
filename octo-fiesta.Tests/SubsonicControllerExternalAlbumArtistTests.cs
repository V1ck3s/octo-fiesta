using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// getAlbum of an external album whose artist the library already has: the album points at
/// the local artist, so "go to artist" in a client opens the page that listed the album.
/// </summary>
public class SubsonicControllerExternalAlbumArtistTests
{
    private const string NavidromeSearchArtistJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult3\":{\"artist\":[" +
        "{\"id\":\"local-artist-id\",\"name\":\"Genesis\",\"albumCount\":1}]}}}";

    private const string EmptyNavidromeSearchJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult3\":{}}}";

    private static SubsonicController CreateController(string navidromeSearchJson)
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync("deezer", "21"))
            .ReturnsAsync(() => new Album
            {
                Id = "ext-deezer-album-21",
                Title = "Invisible Touch",
                Artist = "Genesis",
                ArtistId = "ext-deezer-artist-42",
                ExternalProvider = "deezer",
                ExternalId = "21",
                Songs = new List<Song>
                {
                    new Song
                    {
                        Title = "Invisible Touch", Artist = "Genesis",
                        ArtistId = "ext-deezer-artist-42", Track = 1, ExternalProvider = "deezer", ExternalId = "1"
                    }
                }
            });

        var responseBuilder = new SubsonicResponseBuilder();
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });

        var httpHandlerMock = new Mock<HttpMessageHandler>();
        httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(navidromeSearchJson, System.Text.Encoding.UTF8, "application/json")
            });
        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(httpHandlerMock.Object));

        var localLibraryServiceMock = new Mock<ILocalLibraryService>();
        localLibraryServiceMock
            .Setup(x => x.ParseExternalId("ext-deezer-album-21"))
            .Returns((true, "deezer", "album", "21"));

        var controller = new SubsonicController(
            settings,
            metadataServiceMock.Object,
            localLibraryServiceMock.Object,
            new Mock<IDownloadService>().Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            new SubsonicProxyService(httpClientFactoryMock.Object, settings,
                new HttpContextAccessor { HttpContext = new DefaultHttpContext() }),
            new Mock<IHostApplicationLifetime>().Object,
            new Mock<ILogger<SubsonicController>>().Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?id=ext-deezer-album-21&f=json");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static (string? AlbumArtistId, string? SongArtistId) ArtistIds(IActionResult result)
    {
        var json = JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value);
        using var doc = JsonDocument.Parse(json);
        var album = doc.RootElement.GetProperty("subsonic-response").GetProperty("album");
        var song = album.GetProperty("song")[0];
        return (album.GetProperty("artistId").GetString(), song.GetProperty("artistId").GetString());
    }

    [Fact]
    public async Task GetAlbum_ExternalAlbumOfLocalArtist_PointsAtLocalArtist()
    {
        var result = await CreateController(NavidromeSearchArtistJson).GetAlbum();

        Assert.Equal(("local-artist-id", "local-artist-id"), ArtistIds(result));
    }

    [Fact]
    public async Task GetAlbum_ExternalAlbumOfUnknownArtist_KeepsProviderArtist()
    {
        var result = await CreateController(EmptyNavidromeSearchJson).GetAlbum();

        Assert.Equal(("ext-deezer-artist-42", "ext-deezer-artist-42"), ArtistIds(result));
    }
}
