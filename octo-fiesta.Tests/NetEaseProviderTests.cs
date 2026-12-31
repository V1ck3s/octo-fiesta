using System.Text.Json.Nodes;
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
}
