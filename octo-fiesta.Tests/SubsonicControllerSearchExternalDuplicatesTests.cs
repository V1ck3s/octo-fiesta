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

public class SubsonicControllerSearchExternalDuplicatesTests
{
    private const string EmptyLibrary =
        "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult3\":{}}}";

    private static Album Hit(string id, string title, string releaseType, string artist = "Michael Jackson", bool? isExplicit = null) => new()
    {
        Id = $"ext-deezer-album-{id}",
        Title = title,
        Artist = artist,
        ReleaseType = releaseType,
        IsExplicit = isExplicit,
        ExternalProvider = "deezer",
        ExternalId = id
    };

    private static Mock<IMusicMetadataService> Metadata(List<Album> hits, Dictionary<string, string[]> tracklists)
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(() => new SearchResult { Albums = hits.ToList() });
        metadata.Setup(x => x.SearchPlaylistsAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<octo_fiesta.Models.Subsonic.ExternalPlaylist>());
        metadata.Setup(x => x.GetAlbumAsync("deezer", It.IsAny<string>()))
            .ReturnsAsync((string _, string id) => tracklists.TryGetValue(id, out var titles)
                ? new Album { Songs = titles.Select(t => new Song { Title = t }).ToList() }
                : null);
        return metadata;
    }

    private static SubsonicController CreateController(Mock<IMusicMetadataService> metadata)
    {
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    EmptyLibrary,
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
        httpContext.Request.QueryString = new QueryString("?query=thriller&f=json&u=alice&p=secret");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static List<string?> AlbumIds(IActionResult result)
    {
        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        return json.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
    }

    private static async Task<List<string?>> SearchAlbumIds(Mock<IMusicMetadataService> metadata)
        => AlbumIds(await CreateController(metadata).Search3());

    [Fact]
    public async Task Search3_WhenProviderListsTheSameReleaseTwice_ListsItOnce()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "album"), Hit("2", "Thriller", "album") },
            new() { ["1"] = new[] { "Thriller", "Beat It" }, ["2"] = new[] { "Thriller", "Beat It" } });

        Assert.Equal(new[] { "ext-deezer-album-1" }, await SearchAlbumIds(metadata));
    }

    [Fact]
    public async Task Search3_WhenALaterCopyHoldsMoreTracks_ItTakesTheFirstPlace()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "album"), Hit("3", "Bad", "album"), Hit("2", "Thriller", "album") },
            new() { ["1"] = new[] { "Thriller" }, ["2"] = new[] { "Thriller", "Beat It" } });

        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-3" }, await SearchAlbumIds(metadata));
    }

    [Fact]
    public async Task Search3_WhenSingleAndAlbumShareAName_ListsBothWithoutFetching()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "single"), Hit("2", "Thriller", "album") },
            new());

        Assert.Equal(new[] { "ext-deezer-album-1", "ext-deezer-album-2" }, await SearchAlbumIds(metadata));
        metadata.Verify(x => x.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Search3_WhenARemasterKeepsTheTitle_ListsBoth()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "album"), Hit("2", "Thriller", "album") },
            new() { ["1"] = new[] { "Thriller", "Beat It" }, ["2"] = new[] { "Thriller - 2008 Remaster", "Beat It - 2008 Remaster" } });

        Assert.Equal(new[] { "ext-deezer-album-1", "ext-deezer-album-2" }, await SearchAlbumIds(metadata));
    }

    [Fact]
    public async Task Search3_WhenTracklistCannotBeFetched_ListsBoth()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "album"), Hit("2", "Thriller", "album") },
            new() { ["1"] = new[] { "Thriller", "Beat It" } });

        Assert.Equal(new[] { "ext-deezer-album-1", "ext-deezer-album-2" }, await SearchAlbumIds(metadata));
    }

    [Fact]
    public async Task Search3_WhenSameTitleByAnotherArtist_ListsBothWithoutFetching()
    {
        var metadata = Metadata(
            new List<Album> { Hit("1", "Thriller", "album"), Hit("2", "Thriller", "album", "Someone Else") },
            new());

        Assert.Equal(new[] { "ext-deezer-album-1", "ext-deezer-album-2" }, await SearchAlbumIds(metadata));
        metadata.Verify(x => x.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Search3_WhenExplicitEditionHoldsTheCleanOne_ListsBothWithoutFetching()
    {
        // The Eminem Show: the explicit edition (20 tracks) holds all 19 tracks of the clean one
        var metadata = Metadata(
            new List<Album>
            {
                Hit("1", "The Eminem Show", "album", "Eminem", isExplicit: true),
                Hit("2", "The Eminem Show", "album", "Eminem", isExplicit: false)
            },
            new() { ["1"] = new[] { "White America", "Business", "My Dad's Gone Crazy" }, ["2"] = new[] { "White America", "Business" } });

        Assert.Equal(new[] { "ext-deezer-album-1", "ext-deezer-album-2" }, await SearchAlbumIds(metadata));
        metadata.Verify(x => x.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Search3_WhenBothCopiesAreExplicit_ListsItOnce()
    {
        var metadata = Metadata(
            new List<Album>
            {
                Hit("1", "The Eminem Show", "album", "Eminem", isExplicit: true),
                Hit("2", "The Eminem Show", "album", "Eminem", isExplicit: true)
            },
            new() { ["1"] = new[] { "White America", "Business" }, ["2"] = new[] { "White America", "Business" } });

        Assert.Equal(new[] { "ext-deezer-album-1" }, await SearchAlbumIds(metadata));
    }
}
