using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;

namespace octo_fiesta.Tests;

public class ExternalPlaylistAsPlaylistTests
{
    private static Mock<IMusicMetadataService> Deezer()
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.GetPlaylistAsync("deezer", "908622995")).ReturnsAsync(new ExternalPlaylist
        {
            Id = "ext-deezer-playlist-908622995", Name = "En mode 60", CuratorName = "Alexandre",
            Provider = "deezer", ExternalId = "908622995", TrackCount = 2
        });
        metadata.Setup(x => x.GetPlaylistTracksAsync("deezer", "908622995")).ReturnsAsync(new List<Song>
        {
            new() { ExternalProvider = "deezer", ExternalId = "1", Title = "One", Artist = "A", Album = "X", AlbumId = "ext-deezer-album-9", Duration = 100 },
            new() { ExternalProvider = "deezer", ExternalId = "2", Title = "Two", Artist = "B", Album = "Y", AlbumId = "ext-deezer-album-8", Duration = 200 }
        });
        return metadata;
    }

    [Fact]
    public async Task GetPlaylist_ExternalPlaylist_ListsItsTracks()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "song"),
            Deezer(), "?id=ext-deezer-playlist-908622995&f=json", out var proxied);

        var result = await controller.GetPlaylist();

        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        var playlist = json.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
        Assert.Equal("En mode 60", playlist.GetProperty("name").GetString());
        Assert.Equal(2, playlist.GetProperty("songCount").GetInt32());
        Assert.Equal(300, playlist.GetProperty("duration").GetInt32());
        Assert.Equal(new[] { "ext-deezer-song-1", "ext-deezer-song-2" },
            playlist.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("ext-deezer-album-9", playlist.GetProperty("entry")[0].GetProperty("albumId").GetString());
        Assert.Empty(proxied);
    }

    [Fact]
    public async Task GetPlaylist_ExternalPlaylist_Xml_HasEntries()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "song"),
            Deezer(), "?id=ext-deezer-playlist-908622995", out _);

        var result = await controller.GetPlaylist();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var playlist = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlist");
        Assert.Equal(2, playlist.Elements().Count(e => e.Name.LocalName == "entry"));
    }

    [Fact]
    public async Task GetPlaylist_UnknownExternalPlaylist_IsNotFound()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "song"),
            new Mock<IMusicMetadataService>(), "?id=ext-deezer-playlist-1&f=json", out _);

        var result = await controller.GetPlaylist();

        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        Assert.Equal(70, json.RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task GetPlaylist_LibraryPlaylist_GoesToTheSubsonicServer()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "song"),
            new Mock<IMusicMetadataService>(), "?id=abc123&f=json", out var proxied);
        controller.ControllerContext.HttpContext.Request.Path = "/rest/getPlaylist.view";
        controller.ControllerContext.HttpContext.Request.Method = "GET";

        await controller.GetPlaylist();

        Assert.Contains(proxied, url => url.Contains("/rest/getPlaylist.view?id=abc123"));
    }
}
