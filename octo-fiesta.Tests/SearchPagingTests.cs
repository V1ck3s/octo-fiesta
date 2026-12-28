using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

public class SearchPagingTests
{
    [Theory]
    [InlineData("888880127631")]
    [InlineData("https%3A%2F%2Fwww.deezer.com%2Fplaylist%2F123")]
    public async Task Search3_LaterAlbumPagesSkipDirectProviderLookups(string query)
    {
        var metadata = new Mock<IMusicMetadataService>(MockBehavior.Strict);
        var controller = SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(),
            metadata, $"?query={query}&f=json&albumOffset=1&songCount=0&artistCount=0", out var relayed);

        await controller.Search3();

        Assert.Contains("albumOffset=1", Assert.Single(relayed));
        metadata.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("songOffset=20&artistOffset=10&albumCount=3", 0, 3, 0)]
    [InlineData("albumOffset=10&songCount=4", 4, 0, 20)]
    [InlineData("songOffset=-1&artistOffset=bad&albumCount=0", 20, 0, 20)]
    [InlineData("songOffset=20&artistOffset=10&albumOffset=5", 0, 0, 0)]
    public async Task Search3_OnlyAddsProviderResultsForCategoriesOnTheirFirstPage(
        string parameters, int songs, int albums, int artists)
    {
        // Some providers return all three categories even when one limit is zero.
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(m => m.SearchAllAsync("signal", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new SearchResult
            {
                Songs = [new Song { Title = "Signal", Artist = "Example" }],
                Albums = [new Album { Id = "album", Title = "Signal" }],
                Artists = [new Artist { Id = "artist", Name = "Signal" }]
            });
        metadata.Setup(m => m.SearchPlaylistsAsync("signal", It.IsAny<int>()))
            .ReturnsAsync([new ExternalPlaylist { Id = "playlist", Name = "Signal", Provider = "deezer" }]);
        var controller = SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(),
            metadata, "?query=signal&f=json&" + parameters, out var relayed,
            """{"song":[{"id":"local","title":"Local signal","artist":"Example"}]}""");

        var response = Assert.IsType<JsonResult>(await controller.Search3());
        var results = JsonSerializer.SerializeToElement(response.Value)
            .GetProperty("subsonic-response").GetProperty("searchResult3");

        Assert.Equal("local", results.GetProperty("song")[0].GetProperty("id").GetString());
        Assert.Equal(songs > 0 ? 2 : 1, results.GetProperty("song").GetArrayLength());
        Assert.Equal(albums > 0 ? 2 : 0, results.GetProperty("album").GetArrayLength());
        Assert.Equal(artists > 0 ? 1 : 0, results.GetProperty("artist").GetArrayLength());
        var url = Assert.Single(relayed);
        foreach (var parameter in parameters.Split('&')) Assert.Contains(parameter, url);
        if (songs + albums + artists > 0)
            metadata.Verify(m => m.SearchAllAsync("signal", songs, albums, artists), Times.Once);
        if (albums > 0)
            metadata.Verify(m => m.SearchPlaylistsAsync("signal", Math.Min(albums, 5)), Times.Once);
        metadata.VerifyNoOtherCalls();
    }
}
