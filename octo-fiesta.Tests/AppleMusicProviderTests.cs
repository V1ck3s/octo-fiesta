using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.AppleMusic;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

/// <summary>
/// The Apple Music provider, which reads the catalog and downloads through alacarte's integration API.
/// </summary>
public class AppleMusicProviderTests : IDisposable
{
    private const string Instance = "http://alacarte.local:7373";
    private const string Token = "integration-token";

    private const string Song = """
        {"id":"1440833098","title":"One More Time","artist":"Daft Punk","artistId":"5468295",
         "album":"Discovery","albumId":"1440833007","albumArtist":null,"track":1,"disc":1,"durationMs":320357,
         "isrc":"GBDUW0000053","year":2001,"releaseDate":"2001-03-07","genre":"Electronic","composer":"Thomas Bangalter",
         "explicit":false,"artworkUrl":"https://is1.mzstatic.com/600x600bb.jpg","artworkUrlLarge":"https://is1.mzstatic.com/1400x1400bb.jpg"}
        """;

    private const string Album = """
        {"id":"1440833007","title":"Discovery","artist":"Daft Punk","artistId":"5468295","year":2001,"trackCount":14,
         "genre":"Electronic","releaseType":"album","upc":"0724384960650","label":"Parlophone","copyright":"℗ 2001 Daft Life",
         "artworkUrl":"https://is1.mzstatic.com/600x600bb.jpg","artworkUrlLarge":"https://is1.mzstatic.com/1400x1400bb.jpg"
        """;

    private const string AlacM4a = "AAAAHGZ0eXBNNEEgAAACAE00QSBpc29taXNvMgAAAAhmcmVlAAAAHW1kYXQAABAAAACgAAAPCAEAAAAAAAAA+XgAAAKqbW9vdgAAAGxtdmhkAAAAAAAAAAAAAAAAAAAfQAAAAFAAAQAAAQAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAdV0cmFrAAAAXHRraGQAAAADAAAAAAAAAAAAAAABAAAAAAAAAFAAAAAAAAAAAAAAAAEBAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAkZWR0cwAAABxlbHN0AAAAAAAAAAEAAABQAAAAAAABAAAAAAFNbWRpYQAAACBtZGhkAAAAAAAAAAAAAAAAAAAfQAAAAFBVxAAAAAAALWhkbHIAAAAAAAAAAHNvdW4AAAAAAAAAAAAAAABTb3VuZEhhbmRsZXIAAAAA+G1pbmYAAAAQc21oZAAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAAvHN0YmwAAABYc3RzZAAAAAAAAAABAAAASGFsYWMAAAAAAAAAAQAAAAAAAAAAAAEAEAAAAAAfQAAAAAAAJGFsYWMAAAAAAAAQAAAQKAoOAQAAAAAgBAAB9AAAAB9AAAAAGHN0dHMAAAAAAAAAAQAAAAEAAABQAAAAHHN0c2MAAAAAAAAAAQAAAAEAAAABAAAAAQAAABRzdHN6AAAAAAAAABUAAAABAAAAFHN0Y28AAAAAAAAAAQAAACwAAABhdWR0YQAAAFltZXRhAAAAAAAAACFoZGxyAAAAAAAAAABtZGlyYXBwbAAAAAAAAAAAAAAAACxpbHN0AAAAJKl0b28AAAAcZGF0YQAAAAEAAAAATGF2ZjYzLjEuMTAy";

    private const string Flac24 = "ZkxhQ4AAACIAUABQAAANAAANAfQBcAAAAFDOpn/65iDmQQ7QWQ3G7JuS//hkDABPogAAAADWWA==";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "octo-fiesta-applemusic-" + Guid.NewGuid());
    private string AlacartePath => Path.Combine(_root, "alacarte");
    private string LibraryPath => Path.Combine(_root, "library");

    public AppleMusicProviderTests()
    {
        Directory.CreateDirectory(AlacartePath);
        Directory.CreateDirectory(LibraryPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task SearchAll_AsksAlacarteOnceWithTheToken()
    {
        var handler = new TidalStubHandler().Respond("/api/integration/v1/search", $$"""
            {"songs":[{{Song}}],"albums":[{{Album}}}],
             "artists":[{"id":"5468295","name":"Daft Punk","artworkUrl":"https://is1.mzstatic.com/a.jpg"}],"playlists":[]}
            """);

        var result = await Metadata(handler).SearchAllAsync("one more time", 20, 40, 5);

        var song = Assert.Single(result.Songs);
        Assert.Equal("ext-applemusic-album-1440833007", song.AlbumId);
        Assert.Equal("ext-applemusic-artist-5468295", song.ArtistId);
        Assert.Equal(320, song.Duration);
        Assert.Equal("GBDUW0000053", song.Isrc);
        Assert.Equal("flac", song.ExpectedFormat?.Suffix);
        Assert.Equal("ext-applemusic-album-1440833007", Assert.Single(result.Albums).Id);
        Assert.Equal("Daft Punk", Assert.Single(result.Artists).Name);

        var request = Assert.Single(handler.Requests);
        Assert.Equal($"Bearer {Token}", request.Headers.Authorization?.ToString());
        Assert.Equal("/api/integration/v1/search?q=one%20more%20time&songs=20&albums=25&artists=5&playlists=0",
            request.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task GetAlbum_GivesItsTracksTheAlbumDetails()
    {
        var handler = new TidalStubHandler()
            .Respond("/albums/1440833007", $$"""{{Album}},"tracks":[{{Song}}]}""");

        var album = await Metadata(handler).GetAlbumAsync("applemusic", "1440833007");

        var song = Assert.Single(album!.Songs);
        Assert.Equal("Daft Punk", song.AlbumArtist);
        Assert.Equal(14, song.TotalTracks);
        Assert.Equal("0724384960650", song.Barcode);
        Assert.Equal("Parlophone", song.Label);
        Assert.Equal("album", song.ReleaseType);
    }

    [Fact]
    public async Task CleanOnly_LeavesExplicitSongsOut()
    {
        var handler = new TidalStubHandler().Respond("/search", $$"""
            {"songs":[{{Song}},{{Song.Replace("\"explicit\":false", "\"explicit\":true").Replace("1440833098", "2")}}]}
            """);

        var songs = await Metadata(handler, ExplicitFilter.CleanOnly).SearchSongsAsync("one more time");

        Assert.Equal("1440833098", Assert.Single(songs).ExternalId);
    }

    [Fact]
    public async Task PlaylistTracks_AreNumberedInPlaylistOrder()
    {
        var handler = new TidalStubHandler().Respond("/playlists/pl.u-abc", $$"""
            {"id":"pl.u-abc","name":"Mix","trackCount":2,
             "tracks":[{{Song}},{{Song.Replace("\"track\":1", "\"track\":7").Replace("1440833098", "2")}}]}
            """);

        var songs = await Metadata(handler).GetPlaylistTracksAsync("applemusic", "pl.u-abc");

        Assert.Equal(new int?[] { 1, 2 }, songs.Select(s => s.Track));
    }

    [Fact]
    public async Task PlaylistLink_OpensTheApplePlaylist()
    {
        var handler = new TidalStubHandler()
            .Respond("/playlists/pl.u-abc", """{"id":"pl.u-abc","name":"Mix","trackCount":0,"tracks":[]}""");

        var playlist = await Metadata(handler).GetPlaylistByUrlAsync(new Uri("https://music.apple.com/fr/playlist/mix/pl.u-abc"));

        Assert.Equal("ext-applemusic-playlist-pl.u-abc", playlist?.Id);
        Assert.Equal(("applemusic", "pl.u-abc"), PlaylistIdHelper.ParsePlaylistId(playlist!.Id));
    }

    [Fact]
    public async Task Download_MovesAlacartesFileIntoTheLibrary()
    {
        var alacarteFile = Path.Combine(AlacartePath, "Daft Punk", "Discovery", "01. One More Time.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(alacarteFile)!);
        await File.WriteAllBytesAsync(alacarteFile, Convert.FromBase64String(Flac24));
        var handler = Ensuring("""{"status":"downloaded","path":"Daft Punk/Discovery/01. One More Time.flac","jobId":"j1"}""");
        var library = new Mock<ILocalLibraryService>();

        var path = await Download(handler, library.Object).DownloadSongAsync("applemusic", "1440833098");

        Assert.StartsWith(LibraryPath, path);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(alacarteFile));
        using (var tagged = TagLib.File.Create(path))
        {
            Assert.Equal("GBDUW0000053", tagged.Tag.ISRC);
        }
        library.Verify(l => l.RegisterDownloadedSongAsync(
            It.Is<Song>(s => s.ExternalId == "1440833098"), path, "FLAC_24"), Times.Once);
        Assert.Equal(HttpMethod.Post, handler.Requests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("/ensure")).Method);
    }

    [Fact]
    public async Task Download_RefusesAPathOutsideAlacartesFolder()
    {
        var handler = Ensuring("""{"status":"existing","path":"../library/secret.flac"}""");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Download(handler, Mock.Of<ILocalLibraryService>()).DownloadSongAsync("applemusic", "1440833098"));
    }

    [Fact]
    public async Task Download_ReportsWhyAlacarteFailed()
    {
        var handler = Ensuring("""{"error":"not released yet"}""", HttpStatusCode.Conflict);

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => Download(handler, Mock.Of<ILocalLibraryService>()).DownloadSongAsync("applemusic", "1440833098"));

        Assert.Contains("not released yet", error.Message);
    }

    [Fact]
    public async Task Quality_IsReadFromTheFile()
    {
        var alac = Path.Combine(AlacartePath, "a.m4a");
        var flac = Path.Combine(AlacartePath, "b.flac");
        var aac = Path.Combine(AlacartePath, "c.m4a");
        await File.WriteAllBytesAsync(alac, Convert.FromBase64String(AlacM4a));
        await File.WriteAllBytesAsync(flac, Convert.FromBase64String(NativeMetadataTagsTests.SilentFlac));
        await File.WriteAllBytesAsync(aac, Convert.FromBase64String(NativeMetadataTagsTests.SilentM4a));

        Assert.Equal("ALAC", AppleMusicDownloadService.DetectQuality(alac));
        Assert.Equal("FLAC", AppleMusicDownloadService.DetectQuality(flac));
        Assert.Equal("AAC_256", AppleMusicDownloadService.DetectQuality(aac));
    }

    /// <summary>
    /// alacarte's answer to the download, then the catalog the download reads its tags from.
    /// </summary>
    private static TidalStubHandler Ensuring(string body, HttpStatusCode status = HttpStatusCode.OK) => new TidalStubHandler()
        .Respond("/songs/1440833098/ensure", body, status)
        .Respond("/songs/1440833098", Song)
        .Respond("/albums/1440833007", $$"""{{Album}},"tracks":[{{Song}}]}""");

    private AlacarteClient Client(TidalStubHandler handler)
    {
        var settings = Options.Create(new AppleMusicSettings
        {
            AlacarteUrl = Instance + "/", ApiToken = Token, AlacarteMusicPath = AlacartePath
        });
        var services = new ServiceCollection().AddSingleton(settings).BuildServiceProvider();
        var http = new HttpClient(handler);
        AlacarteClient.ConfigureClient(services, http);

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(AlacarteClient.HttpClientName)).Returns(http);
        return new AlacarteClient(factory.Object, settings, Mock.Of<ILogger<AlacarteClient>>());
    }

    private AppleMusicMetadataService Metadata(TidalStubHandler handler, ExplicitFilter filter = ExplicitFilter.All)
        => new(Client(handler), Options.Create(new SubsonicSettings { ExplicitFilter = filter }));

    private AppleMusicDownloadService Download(TidalStubHandler handler, ILocalLibraryService library)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Library:DownloadPath"] = LibraryPath })
            .Build();

        return new AppleMusicDownloadService(
            TidalTestFactory.HttpClientFactory(new TidalStubHandler()),
            configuration,
            library,
            Metadata(handler),
            Options.Create(new SubsonicSettings { StorageMode = StorageMode.Permanent }),
            Client(handler),
            Mock.Of<IServiceProvider>(),
            Mock.Of<ILogger<AppleMusicDownloadService>>());
    }
}
