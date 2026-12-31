using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.NetEase;

namespace octo_fiesta.Tests;

public class NetEaseProviderTests
{
    [Fact]
    public void SearchSong_MapsTheSearchShape()
    {
        var json = JsonNode.Parse("""
        {
          "id": 26349639,
          "name": "Instant Crush",
          "duration": 337000,
          "artists": [{"id": 90513, "name": "Daft Punk"}],
          "album": {"id": 2462086, "name": "Random Access Memories", "picUrl": "http://p4.music.126.net/a.jpg"}
        }
        """);

        var song = NetEaseParser.ParseSong(json);

        Assert.NotNull(song);
        Assert.Equal("Instant Crush", song.Title);
        Assert.Equal("Daft Punk", song.Artist);
        Assert.Equal("ext-netease-artist-90513", song.ArtistId);
        Assert.Equal("ext-netease-album-2462086", song.AlbumId);
        Assert.Equal(337, song.Duration);
        Assert.Equal("netease", song.ExternalProvider);
        Assert.Equal("26349639", song.ExternalId);
        Assert.Equal("https://p4.music.126.net/a.jpg?param=600y600", song.CoverArtUrl);
        Assert.Equal("flac", song.ExpectedFormat!.Suffix);
    }

    [Fact]
    public void DetailSong_MapsTheDetailShape()
    {
        var json = JsonNode.Parse("""
        {
          "id": 26349639,
          "name": "Instant Crush",
          "dt": 337000,
          "no": 5,
          "cd": "1",
          "publishTime": 1368979200000,
          "ar": [{"id": 90513, "name": "Daft Punk"}, {"id": 36710, "name": "Julian Casablancas"}],
          "al": {"id": 2462086, "name": "Random Access Memories", "picUrl": "http://p4.music.126.net/a.jpg"}
        }
        """);

        var song = NetEaseParser.ParseSong(json);

        Assert.NotNull(song);
        Assert.Equal(2, song.Artists.Count);
        Assert.Equal(5, song.Track);
        Assert.Equal(1, song.DiscNumber);
        Assert.Equal(2013, song.Year);
        Assert.Equal("2013-05-19", song.ReleaseDate);
        Assert.Equal("ext-netease-artist-36710", song.Artists[1].Id);
    }

    [Fact]
    public void Album_WithSongs_FillsTheirAlbumFields()
    {
        var albumJson = JsonNode.Parse("""
        {
          "id": 2462086,
          "name": "Random Access Memories",
          "picUrl": "http://p4.music.126.net/a.jpg",
          "publishTime": 1368720000000,
          "size": 14,
          "type": "专辑",
          "artists": [{"id": 90513, "name": "Daft Punk"}]
        }
        """);
        var songsJson = JsonNode.Parse("""
        [{"id": 26354015, "name": "Give Life Back to Music", "dt": 274459, "no": 1, "cd": "1",
          "ar": [{"id": 90513, "name": "Daft Punk"}],
          "al": {"id": 2462086, "name": "Random Access Memories", "picUrl": "http://p4.music.126.net/a.jpg"}}]
        """);

        var album = NetEaseParser.ParseAlbum(albumJson, songsJson);

        Assert.NotNull(album);
        Assert.Equal("ext-netease-album-2462086", album.Id);
        Assert.Equal("Daft Punk", album.Artist);
        Assert.Equal(14, album.SongCount);
        Assert.Equal("album", album.ReleaseType);
        var song = Assert.Single(album.Songs);
        Assert.Equal(album.Id, song.AlbumId);
        Assert.Equal("Daft Punk", song.AlbumArtist);
        Assert.Equal(14, song.TotalTracks);
        Assert.Equal(1, song.Track);
    }

    [Fact]
    public void Playlist_MapsCuratorAndCover()
    {
        var json = JsonNode.Parse("""
        {
          "id": 47593249,
          "name": "Daft Punk 精选",
          "coverImgUrl": "http://p1.music.126.net/p.jpg",
          "creator": {"nickname": "Amine"},
          "trackCount": 89,
          "createTime": 1421730200347
        }
        """);

        var playlist = NetEaseParser.ParsePlaylist(json);

        Assert.NotNull(playlist);
        Assert.Equal("ext-netease-playlist-47593249", playlist.Id);
        Assert.Equal("netease", playlist.Provider);
        Assert.Equal("Amine", playlist.CuratorName);
        Assert.Equal(89, playlist.TrackCount);
        Assert.Equal("https://p1.music.126.net/p.jpg?param=600y600", playlist.CoverUrl);
    }

    [Fact]
    public void PlaylistId_ForNetEase_IsRecognized()
    {
        var id = PlaylistIdHelper.CreatePlaylistId("netease", "47593249");

        Assert.True(PlaylistIdHelper.IsExternalPlaylist(id));
        Assert.Equal(("netease", "47593249"), PlaylistIdHelper.ParsePlaylistId(id));
    }

    // Trimmed from a live /api/cloudsearch answer
    private const string CloudSearchJson = """
    {"result":{"songs":[{"id":22623248,"name":"One More Time","dt":320293,"no":2,"cd":"1","publishTime":976636800007,
      "ar":[{"id":90513,"name":"Daft Punk"}],
      "al":{"id":2070493,"name":"One More Time","picUrl":"http://p3.music.126.net/upkg0ir1XADiicrP9chVyQ==/109951163620391862.jpg"}}]}}
    """;

    [Fact]
    public async Task SearchSongs_UsesTheEndpointThatReturnsCovers()
    {
        var handler = new StubHandler(_ => CloudSearchJson);
        var metadata = new NetEaseMetadataService(Client(handler), NullLogger<NetEaseMetadataService>.Instance);

        var song = Assert.Single(await metadata.SearchSongsAsync("One More Time"));

        Assert.Equal("/api/cloudsearch", Assert.Single(handler.Requests).AbsolutePath);
        Assert.EndsWith(".jpg?param=600y600", song.CoverArtUrl);
    }

    [Theory]
    [InlineData("\"http://m.example/a.mp3\"", true)]
    [InlineData("null", false)]
    public async Task Validator_FallsBackToMp3_WhenThereIsNoLosslessFile(string mp3Url, bool valid)
    {
        var handler = new StubHandler(uri => uri.AbsolutePath.EndsWith("/cloudsearch")
            ? CloudSearchJson
            : $$"""{"data":[{"url":{{(uri.Query.Contains("br=320000") ? mp3Url : "null")}}}]}""");
        var client = Client(handler);
        var services = new ServiceCollection()
            .AddSingleton(client)
            .AddSingleton<IMusicMetadataService>(new NetEaseMetadataService(client, NullLogger<NetEaseMetadataService>.Instance))
            .BuildServiceProvider();
        var validator = new NetEaseStartupValidator(Options.Create(new NetEaseSettings()), new HttpClient(handler), services);

        var result = await validator.ValidateAsync(CancellationToken.None);

        Assert.Equal(valid, result.IsValid);
        Assert.Equal(3, handler.Requests.Count);
    }

    private static NetEaseClient Client(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return new NetEaseClient(factory.Object, Options.Create(new NetEaseSettings()), NullLogger<NetEaseClient>.Instance);
    }

    private sealed class StubHandler(Func<Uri, string> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request.RequestUri!), Encoding.UTF8, "application/json")
            });
        }
    }
}
