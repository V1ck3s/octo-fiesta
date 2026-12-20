using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

/// <summary>
/// search3 rules that keep local search fast and the provider quiet: an optional deadline on the
/// provider, suggestion-sized requests answered locally, and a cap on external results.
/// All three are off by default, so existing setups behave as before.
/// </summary>
public class SubsonicControllerSearchTests
{
    private static SubsonicSettings Settings(int timeoutMs = 0, int suggestionMax = 0, int maxResults = 0) => new()
    {
        Url = "http://localhost:4533",
        EnableExternalPlaylists = false,
        ExternalSearchTimeoutMs = timeoutMs,
        SuggestionMaxCount = suggestionMax,
        ExternalSearchMaxResults = maxResults,
    };

    private static SearchResult Songs(int n) => new()
    {
        Songs = Enumerable.Range(1, n).Select(i => new Song
        {
            Title = $"Song {i}", Artist = "Artist", IsLocal = false,
            ExternalProvider = "youtubemusic", ExternalId = $"v{i}",
        }).ToList(),
    };

    private static Mock<IMusicMetadataService> Provider(SearchResult result, int delayMs = 0)
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns(async () => { if (delayMs > 0) await Task.Delay(delayMs); return result; });
        return metadata;
    }

    private static int ExternalSongCount(IActionResult result)
    {
        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        var search = json.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
        return search.TryGetProperty("song", out var songs)
            ? songs.EnumerateArray().Count(s => s.GetProperty("id").GetString()!.StartsWith("ext-"))
            : 0;
    }

    private static SubsonicController Controller(Mock<IMusicMetadataService> metadata, string query, SubsonicSettings settings)
        => SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(), metadata, query, out _, settings);

    [Fact]
    public async Task Search3_ReturnsLocalResultsWhenProviderExceedsDeadline()
    {
        var metadata = Provider(Songs(3), delayMs: 5000);
        var controller = Controller(metadata, "?query=test&f=json&songCount=20&albumCount=20&artistCount=20", Settings(timeoutMs: 800));

        var watch = Stopwatch.StartNew();
        var result = await controller.Search3();
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 2000, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(0, ExternalSongCount(result));
    }

    [Fact]
    public async Task Search3_SuggestionSizedRequestDoesNotCallProvider()
    {
        var metadata = Provider(Songs(3));
        var controller = Controller(metadata, "?query=te&f=json&songCount=5&albumCount=5&artistCount=5", Settings(suggestionMax: 5));

        await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Search3_CapsExternalSongsAtMax()
    {
        var metadata = Provider(Songs(15));
        var controller = Controller(metadata, "?query=test&f=json&songCount=20&albumCount=20&artistCount=20", Settings(maxResults: 10));

        var result = await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync("test", 10, It.IsAny<int>(), It.IsAny<int>()), Times.Once);
        Assert.True(ExternalSongCount(result) <= 10);
    }

    [Fact]
    public async Task Search3_NoExternalResultsOnLaterPages()
    {
        var metadata = Provider(Songs(3));
        var controller = Controller(metadata, "?query=test&f=json&songCount=20&songOffset=20&albumCount=0&artistCount=0", Settings(maxResults: 10));

        await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Search3_DefaultsPreserveCurrentBehaviour()
    {
        var metadata = Provider(Songs(3));
        var controller = Controller(metadata, "?query=test&f=json&songCount=20&albumCount=20&artistCount=20", Settings());

        await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync("test", 20, 20, 20), Times.Once);
    }

    [Fact]
    public async Task Search3_BlankQueryPassesThroughUntouched()
    {
        var metadata = Provider(Songs(3));
        var controller = SubsonicControllerBarcodeSearchTests.CreateController(new Mock<ILocalLibraryService>(), metadata,
            "?query=&f=json&songCount=500&songOffset=0", out var urls, Settings(timeoutMs: 800, suggestionMax: 5, maxResults: 10));

        await controller.Search3();

        metadata.Verify(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        Assert.Contains(urls, u => u.Contains("rest/search3") && u.Contains("songCount=500"));
    }
}
