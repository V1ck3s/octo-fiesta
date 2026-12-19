using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;
using octo_fiesta.Services.Tidal;

namespace octo_fiesta.Tests;

/// <summary>
/// The Tidal provider reading from a self-hosted hifi-api instance instead of Tidal's own API.
/// </summary>
public class TidalHifiApiTests : IDisposable
{
    private const string Instance = "http://hifi.local:8000";

    private const string Track = """
        {"id":1,"title":"One More Time","duration":320,"trackNumber":1,"isrc":"GBDUW0000053",
         "artist":{"id":27,"name":"Daft Punk"},"artists":[{"id":27,"name":"Daft Punk","type":"MAIN"}],
         "album":{"id":10,"title":"Discovery","cover":"aa-bb"}}
        """;

    private const string Album = """
        {"id":10,"title":"Discovery","numberOfTracks":1,"releaseDate":"2001-03-12","cover":"aa-bb",
         "artist":{"id":27,"name":"Daft Punk"},"artists":[{"id":27,"name":"Daft Punk","type":"MAIN"}]}
        """;

    private readonly string _testDirectory = Path.Combine(Path.GetTempPath(), "octo-fiesta-hifi-" + Guid.NewGuid());

    public TidalHifiApiTests() => Directory.CreateDirectory(_testDirectory);

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, true);
        }
    }

    [Fact]
    public async Task SearchAll_PutsTheSearchOfEachTypeBackTogether()
    {
        var handler = new TidalStubHandler()
            .Respond("/search/?s=", Envelope($$"""{"limit":20,"offset":0,"totalNumberOfItems":1,"items":[{{Track}}]}"""))
            .Respond("/search/?al=", Envelope($$$"""{"albums":{"items":[{{{Album}}}]}}"""))
            .Respond("/search/?a=", Envelope("""{"artists":{"items":[{"id":27,"name":"Daft Punk"}]},"tracks":{"items":[]}}"""));

        var result = await Metadata(handler).SearchAllAsync("one more time");

        Assert.Equal("GBDUW0000053", Assert.Single(result.Songs).Isrc);
        Assert.Equal("Discovery", Assert.Single(result.Albums).Title);
        Assert.Equal("Daft Punk", Assert.Single(result.Artists).Name);
        Assert.All(handler.Requests, r => Assert.Equal("hifi.local", r.RequestUri!.Host));
    }

    [Fact]
    public async Task GetSong_ReadsTheTrackOutOfItsEnvelope()
    {
        var handler = new TidalStubHandler().Respond("/info/?id=1", Envelope(Track));

        var song = await Metadata(handler).GetSongAsync("tidal", "1");

        Assert.Equal("One More Time", song?.Title);
        Assert.Equal("Discovery", song?.Album);
    }

    [Fact]
    public async Task GetAlbum_ReadsTheAlbumAndItsTracks()
    {
        var handler = new TidalStubHandler()
            .Respond("/album/?id=10", Envelope(Album.TrimEnd()[..^1] + $$""","items":[{"item":{{Track}},"type":"track"}]}"""));

        var album = await Metadata(handler).GetAlbumAsync("tidal", "10");

        Assert.Equal("Discovery", album?.Title);
        Assert.Equal("One More Time", Assert.Single(album!.Songs).Title);
    }

    [Fact]
    public async Task GetArtistAlbums_TakesAlbumsAndSinglesFromOneCall()
    {
        var handler = new TidalStubHandler()
            .Respond("/artist/?f=27", $$"""{"version":"2.4","albums":{"items":[{{Album}},{"id":11,"title":"One More Time","numberOfTracks":1}]},"tracks":[]}""");

        var albums = await Metadata(handler).GetArtistAlbumsAsync("tidal", "27");

        Assert.Equal(new[] { "Discovery", "One More Time" }, albums.Select(a => a.Title));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetPlaylistTracks_ReadsThePlaylistItems()
    {
        var handler = new TidalStubHandler()
            .Respond("/playlist/?id=abc-123", $$"""{"version":"2.4","playlist":{"uuid":"abc-123","title":"Mix","numberOfTracks":1},"items":[{"item":{{Track}},"type":"track"}]}""");

        var songs = await Metadata(handler).GetPlaylistTracksAsync("tidal", "abc-123");

        Assert.Equal("One More Time", Assert.Single(songs).Title);
    }

    [Fact]
    public async Task GetManifest_AsksTheInstanceForThePlaybackInfo()
    {
        var handler = new TidalStubHandler()
            .Respond("/track/?id=1&quality=LOSSLESS", Envelope(PlaybackInfo("LOSSLESS")));

        var (manifest, quality) = await Download(handler).GetManifestAsync("1", "LOSSLESS", 320, CancellationToken.None);

        Assert.Equal("LOSSLESS", quality);
        Assert.Equal("https://cdn.example/track.flac", Assert.Single(manifest!.Urls!));
    }

    [Fact]
    public async Task QueuedByTheInstance_WaitsForTheTrack()
    {
        var polls = 0;
        var handler = new TidalStubHandler()
            .Respond("/track/", req => Queued(req))
            .Respond("/playback/requests/r1", req => ++polls < 3 ? Queued(req) : Json(Envelope(PlaybackInfo("LOSSLESS"))));
        var api = Api(handler);
        api.PlaybackQueuePollDelay = TimeSpan.FromMilliseconds(10);

        var info = await api.GetPlaybackInfoAsync("1", "LOSSLESS", CancellationToken.None);

        Assert.Contains("\"audioQuality\":\"LOSSLESS\"", info);
        Assert.Equal(3, polls);
        Assert.All(handler.Requests.Skip(1), r => Assert.Equal("GET /playback/requests/r1", $"{r.Method} {r.RequestUri!.PathAndQuery}"));
    }

    [Fact]
    public async Task QueuedForTooLong_CancelsTheRequest()
    {
        var handler = new TidalStubHandler()
            .Respond("/track/", req => Queued(req))
            .Respond("/playback/requests/r1", req => req.Method == HttpMethod.Delete ? Json("{}") : Queued(req));
        var api = Api(handler);
        api.PlaybackQueuePollDelay = TimeSpan.FromMilliseconds(10);
        api.PlaybackQueueTimeout = TimeSpan.FromMilliseconds(200);

        await Assert.ThrowsAsync<TimeoutException>(() => api.GetPlaybackInfoAsync("1", "LOSSLESS", CancellationToken.None));

        var last = handler.Requests[^1];
        Assert.Equal("DELETE /playback/requests/r1", $"{last.Method} {last.RequestUri!.PathAndQuery}");
    }

    [Fact]
    public async Task QueueStatusOnAnotherHost_IsNotFollowed()
    {
        var handler = new TidalStubHandler()
            .Respond("/track/", req => Queued(req, "https://elsewhere.example/playback/requests/r1"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Api(handler).GetPlaybackInfoAsync("1", "LOSSLESS", CancellationToken.None));

        Assert.Equal(new[] { "hifi.local" }, handler.Requests.Select(r => r.RequestUri!.Host));
    }

    private static string Envelope(string data) => $$"""{"version":"2.4","data":{{data}}}""";

    private static string PlaybackInfo(string quality)
    {
        var manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"mimeType":"audio/flac","codecs":"flac","urls":["https://cdn.example/track.flac"]}"""));
        return $$"""{"trackId":1,"audioQuality":"{{quality}}","assetPresentation":"FULL","manifestMimeType":"application/vnd.tidal.bts","manifest":"{{manifest}}"}""";
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Queued(HttpRequestMessage request, string statusUrl = "/playback/requests/r1")
        => new(HttpStatusCode.Accepted)
        {
            RequestMessage = request,
            Content = new StringContent(
                $$"""{"status":"pending","requestId":"r1","queuePosition":1,"statusUrl":"{{statusUrl}}","cancelUrl":"/playback/requests/r1"}""",
                Encoding.UTF8, "application/json")
        };

    private static TidalHifiApi Api(TidalStubHandler handler)
        => new(TidalTestFactory.HttpClientFactory(handler),
            Options.Create(new TidalSettings { HifiApiUrl = Instance + "/" }),
            Mock.Of<ILogger<TidalHifiApi>>());

    private static TidalMetadataService Metadata(TidalStubHandler handler)
        => new(Api(handler), Options.Create(new SubsonicSettings()), Mock.Of<ILogger<TidalMetadataService>>());

    private TidalDownloadService Download(TidalStubHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Library:DownloadPath"] = _testDirectory })
            .Build();
        var serviceProvider = new Mock<IServiceProvider>();
        serviceProvider.Setup(sp => sp.GetService(typeof(PlaylistSyncService))).Returns(null!);
        var settings = new TidalSettings { HifiApiUrl = Instance };

        return new TidalDownloadService(
            TidalTestFactory.HttpClientFactory(handler),
            configuration,
            Mock.Of<ILocalLibraryService>(),
            Mock.Of<IMusicMetadataService>(),
            Options.Create(new SubsonicSettings()),
            Options.Create(settings),
            Api(handler),
            serviceProvider.Object,
            Mock.Of<ILogger<TidalDownloadService>>());
    }
}
