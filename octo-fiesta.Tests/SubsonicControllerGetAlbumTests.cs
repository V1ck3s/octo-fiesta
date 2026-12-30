using System.Net;
using System.Text.Json;
using System.Xml.Linq;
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

public class SubsonicControllerGetAlbumTests
{
    private const string NavidromeAlbumJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"album\":{\"id\":\"local-album-1\",\"name\":\"Kammthaar\"," +
        "\"artist\":\"Ultra Vomit\",\"songCount\":1,\"duration\":154,\"song\":[" +
        "{\"id\":\"local-song-1\",\"title\":\"Kammthaar\",\"discNumber\":1,\"track\":1,\"duration\":154,\"playCount\":7}]}}}";

    private const string NavidromeAlbumXml =
        "<subsonic-response status=\"ok\" version=\"1.16.1\" xmlns=\"http://subsonic.org/restapi\">" +
        "<album id=\"local-album-1\" name=\"Kammthaar\" artist=\"Ultra Vomit\" songCount=\"1\" duration=\"154\">" +
        "<song id=\"local-song-1\" title=\"Kammthaar\" discNumber=\"1\" track=\"1\" duration=\"154\" playCount=\"7\" />" +
        "</album></subsonic-response>";

    private static Mock<IMusicMetadataService> CreateMetadataService(string ownedTrackExternalTitle = "Kammthaar", string? releaseType = null)
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Ultra Vomit Kammthaar", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>
            {
                new Album
                {
                    Id = "ext-deezer-album-7",
                    Title = "Kammthaar",
                    Artist = "Ultra Vomit",
                    ReleaseType = releaseType,
                    ExternalProvider = "deezer",
                    ExternalId = "7"
                }
            });
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync("deezer", "7"))
            .ReturnsAsync(new Album
            {
                Id = "ext-deezer-album-7",
                Title = "Kammthaar",
                Artist = "Ultra Vomit",
                Songs = new List<Song>
                {
                    new Song { Title = ownedTrackExternalTitle, Track = 1, DiscNumber = 1, Duration = 154 },
                    new Song
                    {
                        Title = "Kammthaar (Live)",
                        Track = 2,
                        DiscNumber = 1,
                        Duration = 200,
                        ExternalProvider = "deezer",
                        ExternalId = "8"
                    }
                }
            });

        return metadataServiceMock;
    }

    private static SubsonicController CreateController(
        Mock<IMusicMetadataService> metadataServiceMock,
        bool asXml,
        string? navidromeJson = null,
        Mock<ILocalLibraryService>? library = null,
        Func<HttpRequestMessage, HttpResponseMessage>? relay = null)
    {
        var responseBuilder = new SubsonicResponseBuilder();
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });

        var mockHttpHandler = new Mock<HttpMessageHandler>();
        mockHttpHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) => relay?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    asXml ? NavidromeAlbumXml : navidromeJson ?? NavidromeAlbumJson,
                    System.Text.Encoding.UTF8,
                    asXml ? "application/xml" : "application/json")
            });

        var httpClient = new HttpClient(mockHttpHandler.Object);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var proxyService = new SubsonicProxyService(
            mockHttpClientFactory.Object,
            settings,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        var localLibraryServiceMock = new Mock<ILocalLibraryService>();
        localLibraryServiceMock
            .Setup(x => x.ParseExternalId(It.IsAny<string>()))
            .Returns((false, null, null, null));

        var controller = new SubsonicController(
            settings,
            metadataServiceMock.Object,
            (library ?? localLibraryServiceMock).Object,
            new Mock<IDownloadService>().Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            proxyService,
            new Mock<IHostApplicationLifetime>().Object,
            new Mock<ILogger<SubsonicController>>().Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = asXml
            ? new QueryString("?id=local-album-1")
            : new QueryString("?id=local-album-1&f=json");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return controller;
    }

    [Theory]
    [InlineData(false, "complete", 2)]
    [InlineData(true, "complete", 2)]
    [InlineData(false, "unmapped", 0)]
    [InlineData(false, "stale", 2)]
    [InlineData(false, "year", 2)]
    [InlineData(false, "partial", 2)]
    [InlineData(false, "duplicate", 0)]
    [InlineData(false, "edition", 2)]
    [InlineData(true, "edition", 2)]
    [InlineData(false, "hidden", 2)]
    [InlineData(false, "malformed", 2)]
    public async Task GetAlbum_ExternalId_ReturnsOnlyTheExactVisibleLibraryRelease(bool asXml, string scenario, int requests)
    {
        var metadata = CreateMetadataService();
        var album = (await metadata.Object.GetAlbumAsync("deezer", "7"))!;
        album.Year = 2021;
        album.Songs[0].ExternalProvider = "deezer";
        album.Songs[0].ExternalId = "1";
        var library = new Mock<ILocalLibraryService>();
        library.Setup(x => x.ParseExternalId("ext-deezer-album-7")).Returns((true, "deezer", "album", "7"));
        library.Setup(x => x.GetMappingForExternalSongAsync("deezer", "1"))
            .ReturnsAsync(new LocalSongMapping { LocalSubsonicId = "local-song-1" });
        if (scenario != "unmapped")
        {
            var secondId = scenario switch { "stale" => "other", "duplicate" => "local-song-1", _ => "local-song-2" };
            library.Setup(x => x.GetMappingForExternalSongAsync("deezer", "8"))
                .ReturnsAsync(new LocalSongMapping { LocalSubsonicId = secondId });
        }

        var local = asXml
            ? """
              <subsonic-response status="ok" xmlns="http://subsonic.org/restapi">
                <album id="local-album-1" name="Kammthaar" artist="Ultra Vomit" songCount="2">
                  <song id="local-song-1" playCount="7"/><song id="local-song-2"/>
                </album>
              </subsonic-response>
              """
            : """
              {"subsonic-response":{"status":"ok","album":{"id":"local-album-1","name":"Kammthaar",
                "artist":"Ultra Vomit","year":2021,"songCount":2,"song":[{"id":"local-song-1","playCount":7},{"id":"local-song-2"}]}}}
              """;
        if (scenario == "partial") local = NavidromeAlbumJson;
        if (scenario == "year") local = local.Replace("2021", "2024");
        if (scenario == "edition") local = local.Replace("Kammthaar", "Kammthaar (Deluxe)");
        if (scenario == "hidden") local = """{"subsonic-response":{"status":"failed","error":{"code":70}}}""";
        if (scenario == "malformed") local = "not json";
        var calls = new List<Uri>();
        HttpResponseMessage Relay(HttpRequestMessage request)
        {
            calls.Add(request.RequestUri!);
            var song = request.RequestUri!.AbsolutePath.EndsWith("/getSong");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(song
                    ? """{"subsonic-response":{"status":"ok","song":{"albumId":"local-album-1"}}}"""
                    : local, System.Text.Encoding.UTF8, song || !asXml ? "application/json" : "application/xml")
            };
        }

        var controller = CreateController(metadata, asXml, library: library, relay: Relay);
        controller.Request.QueryString = new QueryString("?id=ext-deezer-album-7&u=listener" + (asXml ? "" : "&f=json"));
        var result = await controller.GetAlbum();

        Assert.Equal(requests, calls.Count);
        Assert.All(calls, uri => Assert.Contains("u=listener", uri.Query));
        if (scenario == "complete")
        {
            Assert.Contains("id=local-song-1", calls[0].Query);
            Assert.Contains("id=local-album-1", calls[1].Query);
            Assert.Equal(local, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
        }
        else if (asXml)
        {
            Assert.Contains("ext-deezer-album-7", Assert.IsType<ContentResult>(result).Content);
        }
        else
        {
            var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);
            Assert.Equal(album.Id, json.GetProperty("subsonic-response").GetProperty("album").GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task GetAlbum_WhenClientAsksJson_AppendsMissingExternalSongs()
    {
        var controller = CreateController(CreateMetadataService(), asXml: false);

        var result = await controller.GetAlbum();

        var jsonResult = Assert.IsType<JsonResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(jsonResult.Value));
        var album = doc.RootElement.GetProperty("subsonic-response").GetProperty("album");
        var songs = album.GetProperty("song").EnumerateArray().ToList();

        Assert.Equal(2, album.GetProperty("songCount").GetInt32());
        Assert.Equal(354, album.GetProperty("duration").GetInt32());
        Assert.Equal(
            new[] { "Kammthaar", "Kammthaar (Live)" },
            songs.Select(s => s.GetProperty("title").GetString()));
        Assert.Equal("local-song-1", songs[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task GetAlbum_WhenClientAsksXml_AppendsMissingExternalSongs()
    {
        var controller = CreateController(CreateMetadataService(), asXml: true);

        var result = await controller.GetAlbum();

        var content = Assert.IsType<ContentResult>(result);
        var album = XDocument.Parse(content.Content!).Root!.Elements()
            .Single(e => e.Name.LocalName == "album");
        var songs = album.Elements().Where(e => e.Name.LocalName == "song").ToList();

        Assert.Equal("2", album.Attribute("songCount")?.Value);
        Assert.Equal("354", album.Attribute("duration")?.Value);
        Assert.Equal(
            new[] { "Kammthaar", "Kammthaar (Live)" },
            songs.Select(s => s.Attribute("title")?.Value));
        Assert.Equal("local-song-1", songs[0].Attribute("id")?.Value);

        // Navidrome attributes of the owned track must survive the merge
        Assert.Equal("7", songs[0].Attribute("playCount")?.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAlbum_WhenExternalAlbumHoldsAnotherVersionOfTheTracks_KeepsItSeparate(bool asXml)
    {
        var controller = CreateController(CreateMetadataService("Kammthaar - Remastered 2024"), asXml);

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Kammthaar" }, SongTitles(result));
    }

    [Fact]
    public async Task GetAlbum_WhenTrackNamesOnlyDifferInHowTheyAreWritten_MergesTheMissingTracks()
    {
        var controller = CreateController(CreateMetadataService("Kammthaar (Edit)"), asXml: false,
            navidromeJson: NavidromeAlbumJson.Replace("\"title\":\"Kammthaar\"", "\"title\":\"Kammthaar - Edit\""));

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Kammthaar - Edit", "Kammthaar (Live)" }, SongTitles(result));
    }

    [Theory]
    [InlineData("album", new[] { "Kammthaar", "Kammthaar (Live)" })]
    [InlineData("single", new[] { "Kammthaar" })]
    public async Task GetAlbum_MergesOnlyAnExternalAlbumOfTheSameReleaseType(string localType, string[] expected)
    {
        var metadataServiceMock = CreateMetadataService(releaseType: "album");
        var controller = CreateController(metadataServiceMock, asXml: false,
            navidromeJson: NavidromeAlbumJson.Replace("\"songCount\":1", $"\"releaseTypes\":[\"{localType}\"],\"songCount\":1"));

        var result = await controller.GetAlbum();

        Assert.Equal(expected, SongTitles(result));
    }

    private static List<string?> SongTitles(IActionResult result)
    {
        var xml = result switch
        {
            FileContentResult file when file.ContentType.Contains("xml") => System.Text.Encoding.UTF8.GetString(file.FileContents),
            ContentResult content => content.Content,
            _ => null
        };
        return xml == null
            ? GetMergedSongTitles(result).Cast<string?>().ToList()
            : XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "song").Select(e => e.Attribute("title")?.Value).ToList();
    }

    [Fact]
    public async Task GetAlbum_WhenExternalAlbumAddsNothing_ReturnsNavidromePayloadUntouched()
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Ultra Vomit Kammthaar", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>());

        var controller = CreateController(metadataServiceMock, asXml: true);

        var result = await controller.GetAlbum();

        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal(NavidromeAlbumXml, System.Text.Encoding.UTF8.GetString(fileResult.FileContents));
    }

    private const string NavidromeVisionsJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"album\":{\"id\":\"local-album-2\",\"name\":\"Visions\"," +
        "\"artist\":\"Grimes\",\"songCount\":1,\"duration\":251,\"song\":[" +
        "{\"id\":\"local-song-2\",\"title\":\"Oblivion\",\"discNumber\":1,\"track\":4,\"duration\":251}]}}}";

    private static List<string> GetMergedSongTitles(IActionResult result)
    {
        var jsonResult = Assert.IsType<JsonResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(jsonResult.Value));
        return doc.RootElement
            .GetProperty("subsonic-response")
            .GetProperty("album")
            .GetProperty("song")
            .EnumerateArray()
            .Select(s => s.GetProperty("title").GetString() ?? "")
            .ToList();
    }

    [Fact]
    public async Task GetAlbum_WhenCandidateIsHomonymArtist_KeepsItsSongsOut()
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Grimes Visions", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>
            {
                new Album
                {
                    Id = "ext-deezer-album-149180",
                    Title = "Starhand Visions",
                    Artist = "Gary Grimes",
                    ExternalProvider = "deezer",
                    ExternalId = "149180"
                }
            });

        var controller = CreateController(metadataServiceMock, asXml: false, navidromeJson: NavidromeVisionsJson);

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Oblivion" }, GetMergedSongTitles(result));
        metadataServiceMock.Verify(x => x.GetAlbumAsync("deezer", "149180"), Times.Never);
    }

    [Fact]
    public async Task GetAlbum_WhenCandidateIsAnotherEdition_KeepsItsSongsOut()
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Grimes Visions", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>
            {
                new Album
                {
                    Id = "ext-deezer-album-1545636",
                    Title = "Visions (Deluxe Edition)",
                    Artist = "Grimes",
                    ExternalProvider = "deezer",
                    ExternalId = "1545636"
                }
            });
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync("deezer", "1545636"))
            .ReturnsAsync(new Album
            {
                Id = "ext-deezer-album-1545636",
                Title = "Visions (Deluxe Edition)",
                Artist = "Grimes",
                Songs = new List<Song>
                {
                    new Song { Title = "Oblivion", Track = 4, DiscNumber = 1, Duration = 251 },
                    new Song
                    {
                        Title = "Genesis",
                        Track = 5,
                        DiscNumber = 1,
                        Duration = 255,
                        ExternalProvider = "deezer",
                        ExternalId = "15456361"
                    }
                }
            });

        var controller = CreateController(metadataServiceMock, asXml: false, navidromeJson: NavidromeVisionsJson);

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Oblivion" }, GetMergedSongTitles(result));
        metadataServiceMock.Verify(x => x.GetAlbumAsync("deezer", "1545636"), Times.Never);
    }

    [Fact]
    public async Task GetAlbum_WhenCandidateArtistNamesAFeaturedCollaborator_MergesItsSongs()
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Grimes Visions", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>
            {
                new Album
                {
                    Id = "ext-deezer-album-1545636",
                    Title = "Visions",
                    Artist = "Grimes feat. Doldrums",
                    ExternalProvider = "deezer",
                    ExternalId = "1545636"
                }
            });
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync("deezer", "1545636"))
            .ReturnsAsync(new Album
            {
                Id = "ext-deezer-album-1545636",
                Title = "Visions",
                Artist = "Grimes feat. Doldrums",
                Songs = new List<Song>
                {
                    new Song { Title = "Oblivion", Track = 4, DiscNumber = 1, Duration = 251 },
                    new Song
                    {
                        Title = "Vowels = Space and Time",
                        Track = 6,
                        DiscNumber = 1,
                        Duration = 274,
                        ExternalProvider = "deezer",
                        ExternalId = "15456362"
                    }
                }
            });

        var controller = CreateController(metadataServiceMock, asXml: false, navidromeJson: NavidromeVisionsJson);

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Oblivion", "Vowels = Space and Time" }, GetMergedSongTitles(result));
    }

    [Fact]
    public async Task GetAlbum_WhenCandidateTitleKeepsNamingThings_KeepsItsSongsOut()
    {
        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.SearchAlbumsAsync("Grimes Visions", It.IsAny<int>()))
            .ReturnsAsync(new List<Album>
            {
                new Album
                {
                    Id = "ext-deezer-album-999",
                    Title = "Visions Of The Land",
                    Artist = "Grimes",
                    ExternalProvider = "deezer",
                    ExternalId = "999"
                }
            });

        var controller = CreateController(metadataServiceMock, asXml: false, navidromeJson: NavidromeVisionsJson);

        var result = await controller.GetAlbum();

        Assert.Equal(new[] { "Oblivion" }, GetMergedSongTitles(result));
        metadataServiceMock.Verify(x => x.GetAlbumAsync("deezer", "999"), Times.Never);
    }
}
