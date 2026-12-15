using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// Similar artists and similar songs, where Navidrome only finds what the library holds and
/// the provider's own suggestions are added.
/// </summary>
public class SubsonicControllerSimilarTests
{
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly Mock<ILocalLibraryService> _library = new();
    private readonly TidalStubHandler _navidrome = new();

    public SubsonicControllerSimilarTests()
    {
        _library.Setup(l => l.ParseExternalId(It.IsAny<string>()))
            .Returns<string>(id => id.StartsWith("ext-deezer-")
                ? (true, "deezer", id.Split('-')[2], id.Split('-')[3])
                : (false, null, null, null));
        _metadata.Setup(m => m.SearchArtistsAsync("Daft Punk", 20))
            .ReturnsAsync(new List<Artist> { Artist("27", "Daft Punk") });
    }

    [Fact]
    public async Task ArtistInfo_AddsProviderArtistsAfterTheLibraryOnes()
    {
        _navidrome
            .Respond("rest/getArtistInfo2?", Ok("""
                "artistInfo2":{"biography":"bio","similarArtist":[
                  {"id":"lib-justice","name":"Justice","albumCount":2},
                  {"id":"-1","name":"Air"},
                  {"id":"-1","name":"Cassius"}]}
                """))
            .Respond("rest/getArtist?", Ok("""
                "artist":{"id":"lib-daft","name":"Daft Punk"}
                """));
        _metadata.Setup(m => m.GetSimilarArtistsAsync("deezer", "27", 20)).ReturnsAsync(new List<Artist>
        {
            Artist("6404", "Justice"), Artist("1", "Air"), Artist("27", "Daft Punk"), Artist("2", "Kavinsky")
        });

        var result = await Controller("?id=lib-daft&f=json").GetArtistInfo2();

        var info = Json(result).GetProperty("artistInfo2");
        Assert.Equal("bio", info.GetProperty("biography").GetString());
        Assert.Equal(new[] { "lib-justice", "ext-deezer-artist-1", "ext-deezer-artist-2", "-1" },
            info.GetProperty("similarArtist").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Equal("Cassius", info.GetProperty("similarArtist")[3].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ArtistInfo_Xml_AddsProviderArtistsAfterTheImages()
    {
        _navidrome
            .Respond("rest/getArtistInfo?", _ => Xml("""
                <artistInfo><biography>bio</biography><largeImageUrl>img</largeImageUrl>
                <similarArtist id="lib-justice" name="Justice"/></artistInfo>
                """))
            .Respond("rest/getArtist?", Ok("""
                "artist":{"id":"lib-daft","name":"Daft Punk"}
                """));
        _metadata.Setup(m => m.GetSimilarArtistsAsync("deezer", "27", 20))
            .ReturnsAsync(new List<Artist> { Artist("2", "Kavinsky") });

        var result = await Controller("?id=lib-daft").GetArtistInfo();

        var info = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!).Root!.Elements().Single();
        Assert.Equal(new[] { "biography", "largeImageUrl", "similarArtist", "similarArtist" },
            info.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("ext-deezer-artist-2", info.Elements().Last().Attribute("id")!.Value);
    }

    [Fact]
    public async Task ArtistInfo_ExternalArtist_ListsTheProviderArtists()
    {
        _metadata.Setup(m => m.GetSimilarArtistsAsync("deezer", "27", 5))
            .ReturnsAsync(new List<Artist> { Artist("2", "Kavinsky") });

        var result = await Controller("?id=ext-deezer-artist-27&count=5&f=json").GetArtistInfo2();

        var similar = Json(result).GetProperty("artistInfo2").GetProperty("similarArtist");
        Assert.Equal("ext-deezer-artist-2", Assert.Single(similar.EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task ArtistInfo_Disabled_RelaysTheLibraryAnswer()
    {
        _navidrome.Respond("rest/getArtistInfo2?", Ok("""
            "artistInfo2":{"similarArtist":[{"id":"lib-justice","name":"Justice"}]}
            """));

        var result = await Controller("?id=lib-daft&f=json", new SubsonicSettings { ExternalSimilarArtists = false }).GetArtistInfo2();

        Assert.IsType<FileContentResult>(result);
        _metadata.Verify(m => m.GetSimilarArtistsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SimilarSongs_LibrarySong_InterleavesTheProviderRadioWithoutTheSeed()
    {
        _navidrome
            .Respond("rest/getSimilarSongs2?", Ok("""
                "similarSongs2":{"song":[
                  {"id":"lib-1","title":"Digital Love","artist":"Daft Punk"},
                  {"id":"lib-2","title":"Da Funk","artist":"Daft Punk"}]}
                """))
            .Respond("rest/getSong?", Ok("""
                "song":{"id":"lib-seed","title":"One More Time","artist":"Daft Punk","isrc":["GBDUW0000053"]}
                """));
        var seed = Song("100", "One More Time (Radio Edit)", "GBDUW0000053");
        _metadata.Setup(m => m.SearchSongsAsync("Daft Punk One More Time", 10)).ReturnsAsync(new List<Song> { seed });
        _metadata.Setup(m => m.GetSongRadioAsync("deezer", "100", 4)).ReturnsAsync(new List<Song>
        {
            Song("100", "One More Time (Radio Edit)", "GBDUW0000053"),
            Song("101", "Aerodynamic"),
            Song("102", "Digital Love"),
            Song("103", "Around the World"),
            Song("104", "Aerodynamic")
        });

        var result = await Controller("?id=lib-seed&count=3&f=json").GetSimilarSongs2();

        Assert.Equal(new[] { "lib-1", "ext-deezer-song-101", "lib-2" },
            Json(result).GetProperty("similarSongs2").GetProperty("song").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task SimilarSongs_DownloadedSong_StartsTheRadioFromItsProviderTrack()
    {
        _navidrome.Respond("rest/getSimilarSongs?", _ => Xml("""<similarSongs><song id="lib-1" title="Digital Love" artist="Daft Punk"/></similarSongs>"""));
        _library.Setup(l => l.GetMappingForLocalIdAsync("lib-seed")).ReturnsAsync(new LocalSongMapping
        {
            ExternalProvider = "deezer", ExternalId = "100", Title = "One More Time", Artist = "Daft Punk"
        });
        _metadata.Setup(m => m.GetSongRadioAsync("deezer", "100", 51))
            .ReturnsAsync(new List<Song> { Song("100", "One More Time"), Song("101", "Aerodynamic") });

        var result = await Controller("?id=lib-seed").GetSimilarSongs();

        var songs = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!).Descendants()
            .Where(e => e.Name.LocalName == "song").Select(e => e.Attribute("id")!.Value);
        Assert.Equal(new[] { "lib-1", "ext-deezer-song-101" }, songs);
        Assert.DoesNotContain(_navidrome.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("getSong"));
    }

    [Fact]
    public async Task SimilarSongs_LibraryArtist_MixesTheProviderArtistRadio()
    {
        _navidrome
            .Respond("rest/getSimilarSongs2?", Ok("""
                "similarSongs2":{}
                """))
            .Respond("rest/getArtist?", Ok("""
                "artist":{"id":"lib-daft","name":"Daft Punk"}
                """));
        _metadata.Setup(m => m.GetArtistRadioAsync("deezer", "27", 50))
            .ReturnsAsync(new List<Song> { Song("101", "Aerodynamic") });

        var result = await Controller("?id=lib-daft&f=json").GetSimilarSongs2();

        var song = Assert.Single(Json(result).GetProperty("similarSongs2").GetProperty("song").EnumerateArray());
        Assert.Equal("ext-deezer-song-101", song.GetProperty("id").GetString());
    }

    [Fact]
    public async Task SimilarSongs_ExternalSong_ReturnsTheProviderRadioWithoutTheSeed()
    {
        _metadata.Setup(m => m.GetSongAsync("deezer", "100")).ReturnsAsync(Song("100", "One More Time"));
        _metadata.Setup(m => m.GetSongRadioAsync("deezer", "100", 51))
            .ReturnsAsync(new List<Song> { Song("100", "One More Time"), Song("101", "Aerodynamic") });

        var result = await Controller("?id=ext-deezer-song-100&f=json").GetSimilarSongs();

        var song = Assert.Single(Json(result).GetProperty("similarSongs").GetProperty("song").EnumerateArray());
        Assert.Equal("ext-deezer-song-101", song.GetProperty("id").GetString());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task SimilarSongs_ProviderMode_KeepsTheProviderOrderWithoutTheLibrarySongs()
    {
        _library.Setup(l => l.GetMappingForLocalIdAsync("lib-seed")).ReturnsAsync(new LocalSongMapping
        {
            ExternalProvider = "deezer", ExternalId = "100", Title = "One More Time", Artist = "Daft Punk"
        });
        _metadata.Setup(m => m.GetSongRadioAsync("deezer", "100", 51)).ReturnsAsync(new List<Song>
        {
            Song("100", "One More Time"), Song("102", "Digital Love"), Song("101", "Aerodynamic")
        });

        var result = await Controller("?id=lib-seed&f=json", new SubsonicSettings { SimilarSongsMode = SimilarSongsMode.Provider }).GetSimilarSongs2();

        Assert.Equal(new[] { "ext-deezer-song-102", "ext-deezer-song-101" },
            Json(result).GetProperty("similarSongs2").GetProperty("song").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.DoesNotContain(_navidrome.Requests, r => r.RequestUri!.AbsolutePath.Contains("getSimilarSongs"));
    }

    [Fact]
    public async Task SimilarSongs_ProviderModeWithoutARadio_RelaysTheLibraryAnswer()
    {
        _library.Setup(l => l.GetMappingForLocalIdAsync("lib-seed")).ReturnsAsync(new LocalSongMapping
        {
            ExternalProvider = "deezer", ExternalId = "100", Title = "One More Time", Artist = "Daft Punk"
        });
        _metadata.Setup(m => m.GetSongRadioAsync("deezer", "100", 51)).ReturnsAsync(new List<Song>());
        _metadata.Setup(m => m.SearchSongsAsync("Daft Punk One More Time", 10)).ReturnsAsync(new List<Song>());
        _navidrome
            .Respond("rest/getSong?", Ok("""
                "song":{"id":"lib-seed","title":"One More Time","artist":"Daft Punk"}
                """))
            .Respond("rest/getSimilarSongs?", Ok("""
                "similarSongs":{"song":[{"id":"lib-1","title":"Digital Love","artist":"Daft Punk"}]}
                """));

        var result = await Controller("?id=lib-seed&f=json", new SubsonicSettings { SimilarSongsMode = SimilarSongsMode.Provider }).GetSimilarSongs();

        Assert.Contains("lib-1", System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task SimilarSongs_LibraryMode_RelaysTheLibraryAnswer()
    {
        _navidrome.Respond("rest/getSimilarSongs?", Ok("""
            "similarSongs":{"song":[{"id":"lib-1","title":"Digital Love","artist":"Daft Punk"}]}
            """));

        var result = await Controller("?id=lib-seed&f=json", new SubsonicSettings { SimilarSongsMode = SimilarSongsMode.Library }).GetSimilarSongs();

        Assert.IsType<FileContentResult>(result);
        _metadata.Verify(m => m.GetSongRadioAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    private static Artist Artist(string id, string name) => new()
    {
        Id = $"ext-deezer-artist-{id}", Name = name, ExternalProvider = "deezer", ExternalId = id
    };

    private static Song Song(string id, string title, string? isrc = null) => new()
    {
        Title = title, Artist = "Daft Punk", Album = "Discovery", Isrc = isrc,
        ExternalProvider = "deezer", ExternalId = id
    };

    private static string Ok(string content) =>
        "{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\"," + content + "}}";

    private static HttpResponseMessage Xml(string content) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(
            $"""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1">{content}</subsonic-response>""",
            System.Text.Encoding.UTF8, "application/xml")
    };

    private static JsonElement Json(IActionResult result)
    {
        var body = result switch
        {
            ContentResult content => content.Content!,
            JsonResult json => JsonSerializer.Serialize(json.Value),
            _ => throw new InvalidOperationException($"Unexpected {result.GetType().Name}")
        };
        return JsonDocument.Parse(body).RootElement.GetProperty("subsonic-response");
    }

    private SubsonicController Controller(string query, SubsonicSettings? settings = null)
    {
        settings ??= new SubsonicSettings();
        settings.Url = "http://localhost:4533";
        var options = Options.Create(settings);
        var responseBuilder = new SubsonicResponseBuilder();
        var proxy = new SubsonicProxyService(TidalTestFactory.HttpClientFactory(_navidrome), options,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        var controller = new SubsonicController(
            options,
            _metadata.Object,
            _library.Object,
            Mock.Of<IDownloadService>(),
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, Mock.Of<ILogger<SubsonicModelMapper>>()),
            proxy,
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<ILogger<SubsonicController>>());

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(query);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }
}
