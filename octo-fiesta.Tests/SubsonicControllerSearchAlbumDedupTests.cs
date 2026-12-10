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
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class SubsonicControllerSearchAlbumDedupTests
{
    private static string LibrarySearch(string releaseType) =>
        "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult3\":{\"album\":[" +
        "{\"id\":\"local-album\",\"name\":\"Il suicidio dei samurai\",\"artist\":\"Verdena\",\"releaseTypes\":[\"" + releaseType + "\"]}]}}}";

    private const string LibraryAlbum =
        "{\"subsonic-response\":{\"status\":\"ok\",\"album\":{\"id\":\"local-album\",\"name\":\"Il suicidio dei samurai\"," +
        "\"artist\":\"Verdena\",\"song\":[{\"id\":\"s1\",\"title\":\"Luna\"},{\"id\":\"s2\",\"title\":\"Mina - Edit\"}]}}}";

    private static Album ExternalAlbum(string title = "Il suicidio dei samurai", string releaseType = "album") => new()
    {
        Id = "ext-deezer-album-6899610",
        Title = title,
        Artist = "Verdena",
        ReleaseType = releaseType,
        ExternalProvider = "deezer",
        ExternalId = "6899610",
        SongCount = 3
    };

    private static Mock<IMusicMetadataService> Metadata(Album searchHit, params string[] externalTracks)
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(() => new SearchResult { Albums = new List<Album> { searchHit } });
        metadata.Setup(x => x.SearchPlaylistsAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<octo_fiesta.Models.Subsonic.ExternalPlaylist>());
        metadata.Setup(x => x.GetAlbumAsync("deezer", "6899610"))
            .ReturnsAsync(new Album
            {
                Title = searchHit.Title,
                Artist = "Verdena",
                Songs = externalTracks.Select(t => new Song { Title = t }).ToList()
            });
        return metadata;
    }

    private static SubsonicController CreateController(Mock<IMusicMetadataService> metadata, string librarySearch)
    {
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    req.RequestUri!.AbsolutePath.EndsWith("getAlbum") ? LibraryAlbum : librarySearch,
                    System.Text.Encoding.UTF8, "application/json")
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        var responseBuilder = new SubsonicResponseBuilder();
        var controller = new SubsonicController(
            settings,
            metadata.Object,
            new Mock<ILocalLibraryService>().Object,
            new Mock<IDownloadService>().Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            new SubsonicProxyService(factory.Object, settings, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }),
            new Mock<IHostApplicationLifetime>().Object,
            new Mock<ILogger<SubsonicController>>().Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?query=verdena&f=json&u=alice&p=secret");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static List<string?> AlbumIds(IActionResult result)
    {
        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        return json.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
    }

    [Fact]
    public async Task Search3_WhenExternalAlbumIsTheLibraryRelease_ListsTheAlbumOnce()
    {
        var controller = CreateController(Metadata(ExternalAlbum(), "Luna", "Mina (Edit)", "Logorrea"), LibrarySearch("album"));

        var result = await controller.Search3();

        Assert.Equal(new[] { "local-album" }, AlbumIds(result));
    }

    [Fact]
    public async Task Search3_WhenExternalAlbumHoldsAnotherVersionOfTheTracks_ListsBoth()
    {
        var controller = CreateController(
            Metadata(ExternalAlbum(), "Luna (Remastered 2024)", "Mina (Remastered 2024)", "Logorrea (Remastered 2024)"),
            LibrarySearch("album"));

        var result = await controller.Search3();

        Assert.Equal(new[] { "local-album", "ext-deezer-album-6899610" }, AlbumIds(result));
    }

    [Theory]
    [InlineData("Il suicidio dei samurai", "single")]
    [InlineData("Il suicidio dei samurai (Deluxe Edition)", "album")]
    public async Task Search3_WhenExternalAlbumIsAnotherRelease_ListsBothWithoutFetchingIt(string title, string localType)
    {
        var metadata = Metadata(ExternalAlbum(title), "Luna", "Mina (Edit)");
        var controller = CreateController(metadata, LibrarySearch(localType));

        var result = await controller.Search3();

        Assert.Equal(new[] { "local-album", "ext-deezer-album-6899610" }, AlbumIds(result));
        metadata.Verify(x => x.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
