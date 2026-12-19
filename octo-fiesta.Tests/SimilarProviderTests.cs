using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Deezer;
using octo_fiesta.Services.Qobuz;
using octo_fiesta.Services.Tidal;
using octo_fiesta.Services.Yandex;

namespace octo_fiesta.Tests;

/// <summary>
/// Similar artists and radios read from each provider.
/// </summary>
public class SimilarProviderTests
{
    private const string TidalTrack = """
        {"id":2,"title":"Aerodynamic","duration":212,"trackNumber":3,"isrc":"GBDUW0000054",
         "artist":{"id":27,"name":"Daft Punk"},"artists":[{"id":27,"name":"Daft Punk","type":"MAIN"}],
         "album":{"id":10,"title":"Discovery","cover":"aa-bb"}}
        """;

    [Fact]
    public async Task Deezer_SongRadio_ReadsTheTrackMixOfAVisitorSession()
    {
        var handler = new TidalStubHandler()
            .Respond("method=deezer.getUserData", _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":{"checkForm":"visitor-token"}}""")
                };
                response.Headers.Add("Set-Cookie", "sid=fr123; path=/; domain=.deezer.com");
                return response;
            })
            .Respond("method=song.getSearchTrackMix", """
                {"results":{"data":[
                  {"SNG_ID":"3135553","SNG_TITLE":"One More Time","VERSION":"(Radio Edit)","ART_ID":"27","ART_NAME":"Daft Punk",
                   "ARTISTS":[{"ART_ID":"27","ART_NAME":"Daft Punk"}],"ALB_ID":"302127","ALB_TITLE":"Discovery",
                   "ALB_PICTURE":"5718f7c8","DURATION":"320","ISRC":"GBDUW0000053","TRACK_NUMBER":"1","DISK_NUMBER":"1",
                   "EXPLICIT_TRACK_CONTENT":{"EXPLICIT_LYRICS_STATUS":0}},
                  {"SNG_ID":"1","SNG_TITLE":"Explicit","ART_ID":"2","ART_NAME":"Other","ALB_ID":"3","ALB_TITLE":"A",
                   "DURATION":"100","EXPLICIT_TRACK_CONTENT":{"EXPLICIT_LYRICS_STATUS":1}}
                ]}}
                """);
        var service = new DeezerMetadataService(TidalTestFactory.HttpClientFactory(handler),
            Options.Create(new SubsonicSettings { ExplicitFilter = ExplicitFilter.CleanOnly }));

        var radio = await service.GetSongRadioAsync("deezer", "3135556", 50);

        var song = Assert.Single(radio);
        Assert.Equal("One More Time (Radio Edit)", song.Title);
        Assert.Equal("3135553", song.ExternalId);
        Assert.Equal("GBDUW0000053", song.Isrc);
        Assert.Equal("ext-deezer-album-302127", song.AlbumId);
        Assert.Equal("ext-deezer-artist-27", song.ArtistId);
        Assert.Equal(320, song.Duration);
        Assert.Equal("https://cdn-images.dzcdn.net/images/cover/5718f7c8/500x500-000000-80-0-0.jpg", song.CoverArtUrl);

        var mixRequest = handler.Requests.Last();
        Assert.Contains("api_token=visitor-token", mixRequest.RequestUri!.Query);
        Assert.Equal("sid=fr123", Assert.Single(mixRequest.Headers.GetValues("Cookie")));
        Assert.Contains("\"sng_id\":\"3135556\"", handler.Bodies.Last());
    }

    [Fact]
    public async Task Deezer_SimilarArtists_ReadsTheRelatedArtists()
    {
        var handler = new TidalStubHandler()
            .Respond("/artist/27/related", """{"data":[{"id":6404,"name":"Justice","picture_big":"https://img/justice"}]}""");
        var service = new DeezerMetadataService(TidalTestFactory.HttpClientFactory(handler), Options.Create(new SubsonicSettings()));

        var artist = Assert.Single(await service.GetSimilarArtistsAsync("deezer", "27", 20));

        Assert.Equal("ext-deezer-artist-6404", artist.Id);
        Assert.Equal("Justice", artist.Name);
    }

    [Fact]
    public async Task Qobuz_SongRadio_ReadsTracksThatListTheirArtists()
    {
        var handler = new TidalStubHandler()
            .Respond("radio/track?track_id=59954869", """
                {"algorithm":"x","tracks":{"items":[
                  {"id":59954870,"title":"Aerodynamic","version":null,"isrc":"GBDUW0000054","duration":212,
                   "parental_warning":false,"artists":[{"id":36819,"name":"Daft Punk","roles":["main-artist"]}],
                   "physical_support":{"media_number":1,"track_number":3},
                   "album":{"id":"0724384960650","title":"Discovery","image":{"small":"s.jpg","large":"l.jpg"}}}
                ]}}
                """);
        var service = QobuzService(handler);

        var song = Assert.Single(await service.GetSongRadioAsync("qobuz", "59954869", 50));

        Assert.Equal("Aerodynamic", song.Title);
        Assert.Equal("Daft Punk", song.Artist);
        Assert.Equal("ext-qobuz-artist-36819", song.ArtistId);
        Assert.Equal("ext-qobuz-album-0724384960650", song.AlbumId);
        Assert.Equal(3, song.Track);
        Assert.Equal(1, song.DiscNumber);
        Assert.Equal("GBDUW0000054", song.Isrc);
        Assert.Equal("l.jpg", song.CoverArtUrl);
    }

    [Fact]
    public async Task Qobuz_SimilarArtists_ReadsTheSimilarArtists()
    {
        var handler = new TidalStubHandler()
            .Respond("artist/getSimilarArtists?artist_id=36819", """{"artists":{"items":[{"id":1,"name":"Justice","albums_count":12}]}}""");

        var artist = Assert.Single(await QobuzService(handler).GetSimilarArtistsAsync("qobuz", "36819", 20));

        Assert.Equal("ext-qobuz-artist-1", artist.Id);
        Assert.Equal(12, artist.AlbumCount);
    }

    [Fact]
    public async Task Tidal_SongRadio_ReadsTheTrackMix()
    {
        var handler = new TidalStubHandler()
            .Respond("/info/?id=1", Envelope("""{"id":1,"title":"One More Time","mixes":{"TRACK_MIX":"001abc"}}"""))
            .Respond("/mix/?id=001abc", $$"""{"version":"2.4","mix":{"id":"001abc"},"items":[{{TidalTrack}}]}""");

        var song = Assert.Single(await TidalService(handler).GetSongRadioAsync("tidal", "1", 50));

        Assert.Equal("Aerodynamic", song.Title);
        Assert.Equal("2", song.ExternalId);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath.Contains("recommendations"));
    }

    [Fact]
    public async Task Tidal_SongRadio_FallsBackToRecommendationsWithoutAMix()
    {
        var handler = new TidalStubHandler()
            .Respond("/info/?id=1", Envelope("""{"id":1,"title":"One More Time"}"""))
            .Respond("/recommendations/?id=1", Envelope($$"""{"items":[{"track":{{TidalTrack}},"sources":["SUGGESTED_TRACKS"]}]}"""));

        var song = Assert.Single(await TidalService(handler).GetSongRadioAsync("tidal", "1", 50));

        Assert.Equal("Aerodynamic", song.Title);
    }

    [Fact]
    public async Task Tidal_ArtistRadio_ReadsTheArtistMix()
    {
        var handler = new TidalStubHandler()
            .Respond("/artist/?id=27", """{"artist":{"id":27,"name":"Daft Punk","mixes":{"ARTIST_MIX":"002def"}}}""")
            .Respond("/mix/?id=002def", $$"""{"items":[{{TidalTrack}}]}""");

        var song = Assert.Single(await TidalService(handler).GetArtistRadioAsync("tidal", "27", 50));

        Assert.Equal("Aerodynamic", song.Title);
    }

    [Fact]
    public async Task Tidal_SimilarArtists_ReadsTheSimilarArtists()
    {
        var handler = new TidalStubHandler()
            .Respond("/artist/similar/?id=27", """{"version":"2.4","artists":[{"id":6404,"name":"Justice","picture":"aa-bb"}]}""");

        var artist = Assert.Single(await TidalService(handler).GetSimilarArtistsAsync("tidal", "27", 20));

        Assert.Equal("Justice", artist.Name);
        Assert.Equal("6404", artist.ExternalId);
    }

    [Fact]
    public async Task Yandex_ReadsSimilarTracksAndArtists()
    {
        var handler = new TidalStubHandler()
            .Respond("/tracks/1/similar", """
                {"result":{"track":{"id":"1","title":"Seed"},"similarTracks":[
                  {"id":"2","title":"Next","durationMs":200000,"artists":[{"id":3,"name":"Artist"}],
                   "albums":[{"id":4,"title":"Album","trackPosition":{"volume":1,"index":2}}]}]}}
                """)
            .Respond("/artists/3/similar", """{"result":{"artist":{"id":3,"name":"Artist"},"similarArtists":[{"id":5,"name":"Other"}]}}""");
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.org") };
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        var service = new YandexMetadataService(factory.Object,
            Options.Create(new YandexSettings { OAuthToken = "t", Quality = "AAC_256", Language = "ru" }),
            Mock.Of<ILogger<YandexMetadataService>>());

        var song = Assert.Single(await service.GetSongRadioAsync("yandex", "1", 50));
        var artist = Assert.Single(await service.GetSimilarArtistsAsync("yandex", "3", 20));

        Assert.Equal("Next", song.Title);
        Assert.Equal("Other", artist.Name);
    }

    [Fact]
    public async Task Cache_ForwardsRadiosAndSimilarArtistsToTheProvider()
    {
        var inner = new Mock<IMusicMetadataService>();
        inner.Setup(m => m.GetSongRadioAsync("deezer", "1", 10)).ReturnsAsync(new List<Song> { new() { Title = "Next" } });
        inner.Setup(m => m.GetArtistRadioAsync("deezer", "2", 10)).ReturnsAsync(new List<Song> { new() { Title = "Hit" } });
        inner.Setup(m => m.GetSimilarArtistsAsync("deezer", "2", 10)).ReturnsAsync(new List<Artist> { new() { Name = "Other" } });
        var cache = new CachedMetadataService(inner.Object, TimeSpan.FromMinutes(1));

        Assert.Equal("Next", Assert.Single(await cache.GetSongRadioAsync("deezer", "1", 10)).Title);
        Assert.Equal("Hit", Assert.Single(await cache.GetArtistRadioAsync("deezer", "2", 10)).Title);
        Assert.Equal("Other", Assert.Single(await cache.GetSimilarArtistsAsync("deezer", "2", 10)).Name);
    }

    private static string Envelope(string data) => $$"""{"version":"2.4","data":{{data}}}""";

    private static TidalMetadataService TidalService(TidalStubHandler handler)
        => new(new TidalHifiApi(TidalTestFactory.HttpClientFactory(handler),
                Options.Create(new TidalSettings { HifiApiUrl = "http://hifi.local:8000" }),
                Mock.Of<ILogger<TidalHifiApi>>()),
            Options.Create(new SubsonicSettings()), Mock.Of<ILogger<TidalMetadataService>>());

    private static QobuzMetadataService QobuzService(TidalStubHandler handler)
    {
        var factory = TidalTestFactory.HttpClientFactory(handler);
        var bundle = new Mock<QobuzBundleService>(factory, Mock.Of<ILogger<QobuzBundleService>>(),
            Options.Create(new QobuzSettings())) { CallBase = false };
        bundle.Setup(b => b.GetAppIdAsync()).ReturnsAsync("app");
        return new QobuzMetadataService(factory, Options.Create(new SubsonicSettings()),
            Options.Create(new QobuzSettings { UserAuthToken = "token", UserId = "1" }),
            bundle.Object, Mock.Of<ILogger<QobuzMetadataService>>());
    }
}
