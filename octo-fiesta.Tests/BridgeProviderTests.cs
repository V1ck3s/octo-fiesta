using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Services.Common;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Bridge;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

/// <summary>
/// The Bridge provider, which reads any catalog serving the Bridge API (docs/bridge-provider.md).
/// </summary>
public class BridgeProviderTests : IDisposable
{
    private const string Instance = "http://bridge.local:8090";
    private const string Token = "bridge-token";

    private const string About = """{"name":"test-bridge","version":"1","audio":{"contentType":"audio/mp4","bitRate":128}}""";

    private const string Song = """
        {"id":"s1","title":"One More Time","artists":[{"id":"a1","name":"Daft Punk"},{"id":"a2","name":"Romanthony"}],
         "album":{"id":"al1","title":"Discovery"},"track":1,"disc":1,"duration":320,"year":2001,
         "cover":"https://covers.example/al1.jpg","isrc":"GBDUW0000053","explicit":false}
        """;

    private const string Album = """
        "id":"al1","title":"Discovery","artists":[{"id":"a1","name":"Daft Punk"}],"year":2001,
        "cover":"https://covers.example/al1.jpg","songCount":14,"type":"Album"
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "octo-fiesta-bridge-" + Guid.NewGuid());

    public BridgeProviderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData("https://example.test/api", "https://example.test/api/")]
    [InlineData("http://example.test/", "http://example.test/")]
    [InlineData("not a URL", null)]
    [InlineData("file:///example", null)]
    [InlineData("https://example.test/api?token=hidden", null)]
    public void Settings_RequireAnHttpBaseAddress(string url, string? expected)
        => Assert.Equal(expected, new BridgeSettings { Url = url }.BaseAddress?.AbsoluteUri);

    [Theory]
    [InlineData(HttpStatusCode.OK, About, "VALID")]
    [InlineData(HttpStatusCode.OK, "{}", "INVALID RESPONSE")]
    [InlineData(HttpStatusCode.Unauthorized, "", "REFUSED")]
    public async Task Startup_ValidatesTheBridge(HttpStatusCode status, string body, string expected)
    {
        var handler = new TidalStubHandler().Respond(Instance + "/", body, status);
        using var http = new HttpClient(handler);
        var validator = new BridgeStartupValidator(Options.Create(new BridgeSettings { Url = Instance }), Client(handler), http);

        var result = await validator.ValidateAsync(CancellationToken.None);

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public async Task SearchAll_SendsLimitsAndMapsTheResults()
    {
        var handler = new TidalStubHandler()
            .Respond("/search?", $$"""
                {"songs":[{{Song}}],"albums":[{{{Album}}}],
                 "artists":[{"id":"a1","name":"Daft Punk","picture":"https://covers.example/a1.jpg"}],"playlists":[]}
                """)
            .Respond(Instance + "/", About);

        var result = await Metadata(handler).SearchAllAsync("one more time", 20, 10, 5);

        var song = Assert.Single(result.Songs);
        Assert.Equal("bridge", song.ExternalProvider);
        Assert.Equal("s1", song.ExternalId);
        Assert.Equal("Daft Punk", song.Artist);
        Assert.Equal(new[] { "ext-bridge-artist-a1", "ext-bridge-artist-a2" }, song.Artists.Select(a => a.Id));
        Assert.Equal("ext-bridge-artist-a1", song.ArtistId);
        Assert.Equal("Discovery", song.Album);
        Assert.Equal("ext-bridge-album-al1", song.AlbumId);
        Assert.Equal((320, 1, 1, 2001), (song.Duration, song.Track, song.DiscNumber, song.Year));
        Assert.Equal("GBDUW0000053", song.Isrc);
        Assert.Equal((false, 0), (song.IsExplicit, song.ExplicitContentLyrics));
        Assert.Equal("https://covers.example/al1.jpg", song.CoverArtUrl);
        Assert.Equal(AudioFormat.Aac(128), song.ExpectedFormat);

        var album = Assert.Single(result.Albums);
        Assert.Equal(("ext-bridge-album-al1", "Daft Punk", "ext-bridge-artist-a1", 14, "album"),
            (album.Id, album.Artist, album.ArtistId, album.SongCount, album.ReleaseType));
        var artist = Assert.Single(result.Artists);
        Assert.Equal(("ext-bridge-artist-a1", "https://covers.example/a1.jpg"), (artist.Id, artist.ImageUrl));

        var search = handler.Requests.First(r => r.RequestUri!.AbsolutePath == "/search");
        Assert.Equal("/search?q=one%20more%20time&songs=20&songOffset=0&albums=10&albumOffset=0&artists=5&artistOffset=0&playlists=0&playlistOffset=0",
            search.RequestUri!.PathAndQuery);
        Assert.Equal($"Bearer {Token}", search.Headers.Authorization?.ToString());
        Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath == "/");
    }

    [Fact]
    public async Task TheAudioFormatIsAskedOnce()
    {
        var handler = new TidalStubHandler()
            .Respond("/search?", $$"""{"songs":[{{Song}}]}""")
            .Respond(Instance + "/", About);
        var metadata = Metadata(handler);

        await metadata.SearchSongsAsync("a");
        await metadata.SearchSongsAsync("b");

        Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath == "/");
    }

    [Fact]
    public async Task SearchPlaylists_AsksOnlyForPlaylists()
    {
        var handler = new TidalStubHandler().Respond("/search?", """
            {"playlists":[{"id":"p1","title":"Workout","owner":"Someone","cover":"https://covers.example/p1.jpg","songCount":50}]}
            """);

        var playlist = Assert.Single(await Metadata(handler).SearchPlaylistsAsync("workout", 5));

        Assert.Equal(("ext-bridge-playlist-p1", "Workout", "Someone", 50), (playlist.Id, playlist.Name, playlist.CuratorName, playlist.TrackCount));
        Assert.Equal(("bridge", "p1"), PlaylistIdHelper.ParsePlaylistId(playlist.Id));
        Assert.Contains("songs=0&songOffset=0&albums=0&albumOffset=0&artists=0&artistOffset=0&playlists=5&playlistOffset=0",
            handler.Requests.Single(r => r.RequestUri!.AbsolutePath == "/search").RequestUri!.Query);
    }

    [Fact]
    public async Task GetAlbum_GivesItsSongsTheAlbumsDetails()
    {
        var bare = """{"id":"s2","title":"Aerodynamic","artists":[{"id":"a1","name":"Daft Punk"}],"track":2,"explicit":true}""";
        var handler = new TidalStubHandler().Respond("/albums/al1", $$"""{{{Album}},"songs":[{{Song}},{{bare}}]}""");

        var album = await Metadata(handler).GetAlbumAsync("bridge", "al1");

        Assert.Equal(2, album!.Songs.Count);
        Assert.True(album.IsExplicit);
        var second = album.Songs[1];
        Assert.Equal(("Discovery", "ext-bridge-album-al1", "Daft Punk", 2, "album"), (second.Album, second.AlbumId, second.AlbumArtist, second.TotalTracks, second.ReleaseType));
        Assert.Equal("https://covers.example/al1.jpg", second.CoverArtUrl);
        Assert.Equal(2001, second.Year);
        Assert.Null(await Metadata(handler).GetAlbumAsync("deezer", "al1"));
    }

    [Fact]
    public async Task ArtistAlbums_WithoutArtistsAreTheArtists()
    {
        var handler = new TidalStubHandler().Respond("/artists/a1", """
            {"id":"a1","name":"Daft Punk","albums":[{"id":"al1","title":"Discovery","type":"single"},{"id":"al2","title":"Collab","artists":[{"id":"x","name":"Other"}]}]}
            """);
        var metadata = Metadata(handler);

        var albums = await metadata.GetArtistAlbumsAsync("bridge", "a1");
        var artist = await metadata.GetArtistAsync("bridge", "a1");

        Assert.Equal(new (string, string?, string?)[] { ("Daft Punk", "ext-bridge-artist-a1", "single"), ("Other", "ext-bridge-artist-x", null) },
            albums.Select(a => (a.Artist, a.ArtistId, a.ReleaseType)));
        Assert.Equal(2, artist!.AlbumCount);
    }

    [Fact]
    public async Task MissingEndpointsAndIdsAreNothing()
    {
        var metadata = Metadata(new TidalStubHandler());

        Assert.Null(await metadata.GetSongAsync("bridge", "s1"));
        Assert.Empty(await metadata.GetSongRadioAsync("bridge", "s1", 10));
        Assert.Empty(await metadata.GetSimilarArtistsAsync("bridge", "a1", 10));
        Assert.Empty((await metadata.SearchAllAsync("x")).Songs);
    }

    [Fact]
    public async Task RadioAndSimilarArtists_AskForTheCount()
    {
        var handler = new TidalStubHandler()
            .Respond("/songs/s1/radio", $$"""[{{Song}},{{Song.Replace("\"s1\"", "\"s9\"")}}]""")
            .Respond("/artists/a1/similar", """[{"id":"a3","name":"Justice"}]""");
        var metadata = Metadata(handler);

        Assert.Equal(new[] { "s1", "s9" }, (await metadata.GetSongRadioAsync("bridge", "s1", 25)).Select(s => s.ExternalId));
        Assert.Equal("ext-bridge-artist-a3", Assert.Single(await metadata.GetSimilarArtistsAsync("bridge", "a1", 5)).Id);
        Assert.Contains(handler.Requests, r => r.RequestUri!.PathAndQuery == "/songs/s1/radio?count=25");
        Assert.Contains(handler.Requests, r => r.RequestUri!.PathAndQuery == "/artists/a1/similar?count=5");
    }

    [Fact]
    public async Task CleanOnly_LeavesExplicitSongsOut()
    {
        var handler = new TidalStubHandler().Respond("/search?", $$"""
            {"songs":[{{Song}},{{Song.Replace("\"explicit\":false", "\"explicit\":true").Replace("\"s1\"", "\"s2\"")}}]}
            """);

        var songs = await Metadata(handler, ExplicitFilter.CleanOnly).SearchSongsAsync("one more time");

        Assert.Equal("s1", Assert.Single(songs).ExternalId);
    }

    [Fact]
    public async Task Download_StreamsTheAudioWithItsLength()
    {
        var bytes = Convert.FromBase64String(NativeMetadataTagsTests.SilentM4a);
        var handler = new TidalStubHandler()
            .Respond("/songs/s1/audio", _ =>
            {
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            })
            .Respond(Instance + "/", About);

        var result = await new TestDownload(this, handler).DownloadAsync("s1");

        Assert.Equal(".m4a", result.Extension);
        Assert.Equal("AAC_128", result.DownloadedQuality);
        Assert.Equal(bytes.Length, result.ContentLength);
        await using var stream = result.DownloadStream;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());
    }

    [Fact]
    public async Task Download_FailsWhenTheBridgeRefuses()
    {
        var handler = new TidalStubHandler().Respond("/songs/s1/audio", "", HttpStatusCode.Forbidden);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => new TestDownload(this, handler).DownloadAsync("s1"));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Theory]
    [InlineData("audio/mp4", ".m4a")]
    [InlineData("audio/flac", ".flac")]
    [InlineData("audio/mpeg", ".mp3")]
    [InlineData(null, ".mp3")]
    public void Extension_FollowsTheContentType(string? contentType, string extension)
        => Assert.Equal(extension, BridgeDownloadService.Extension(contentType));

    private BridgeClient Client(TidalStubHandler handler)
    {
        var settings = Options.Create(new BridgeSettings { Url = Instance + "/", Token = Token });
        var services = new ServiceCollection().AddSingleton(settings).BuildServiceProvider();
        var http = new HttpClient(handler);
        BridgeClient.ConfigureClient(services, http);

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(BridgeClient.HttpClientName)).Returns(http);
        return new BridgeClient(factory.Object, Mock.Of<ILogger<BridgeClient>>());
    }

    private BridgeMetadataService Metadata(TidalStubHandler handler, ExplicitFilter filter = ExplicitFilter.All)
        => new(Client(handler), Options.Create(new SubsonicSettings { ExplicitFilter = filter }));

    /// <summary>Opens what a download reads, without saving it.</summary>
    private sealed class TestDownload(BridgeProviderTests test, TidalStubHandler handler) : BridgeDownloadService(
        TidalTestFactory.HttpClientFactory(new TidalStubHandler()),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Library:DownloadPath"] = test._root }).Build(),
        Mock.Of<ILocalLibraryService>(),
        test.Metadata(handler),
        Options.Create(new SubsonicSettings { StorageMode = StorageMode.Permanent }),
        test.Client(handler),
        Mock.Of<IServiceProvider>(),
        Mock.Of<ILogger<BridgeDownloadService>>())
    {
        public Task<DownloadResult> DownloadAsync(string id) => DownloadTrackAsync(id, new Song { Title = "t", Artist = "a" }, CancellationToken.None);
    }
}
