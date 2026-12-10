using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Tests;

public class CachedMetadataServiceTests
{
    private readonly Mock<IMusicMetadataService> _provider = new();

    private static Album NewAlbum() => new()
    {
        Id = "ext-deezer-album-1", Title = "Outrun", Artist = "Kavinsky",
        Songs = [new Song { Title = "Nightcall", Artists = [new Artist { Name = "Kavinsky" }], ExpectedFormat = AudioFormat.Flac() }]
    };

    [Fact]
    public async Task AnswerIsAskedOnceThenKept()
    {
        _provider.Setup(p => p.GetAlbumAsync("deezer", "1")).ReturnsAsync(NewAlbum);
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        await cache.GetAlbumAsync("deezer", "1");
        var second = await cache.GetAlbumAsync("deezer", "1");

        Assert.Equal("Nightcall", second!.Songs.Single().Title);
        Assert.Equal(AudioFormat.Flac(), second.Songs.Single().ExpectedFormat);
        _provider.Verify(p => p.GetAlbumAsync("deezer", "1"), Times.Once);
    }

    [Fact]
    public async Task ChangingAnAnswer_LeavesTheKeptOneAlone()
    {
        _provider.Setup(p => p.GetAlbumAsync("deezer", "1")).ReturnsAsync(NewAlbum);
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        var first = await cache.GetAlbumAsync("deezer", "1");
        first!.Songs.Single().Artists.Add(new Artist { Name = "Guest" });
        first.Songs.Single().LocalPath = "/music/a.flac";

        var second = await cache.GetAlbumAsync("deezer", "1");
        Assert.Single(second!.Songs.Single().Artists);
        Assert.Null(second.Songs.Single().LocalPath);
    }

    [Fact]
    public async Task RequestsAtTheSameTime_ShareOneCall()
    {
        var answer = new TaskCompletionSource<Album?>();
        _provider.Setup(p => p.GetAlbumAsync("deezer", "1")).Returns(answer.Task);
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        var requests = Enumerable.Range(0, 5).Select(_ => cache.GetAlbumAsync("deezer", "1")).ToList();
        answer.SetResult(NewAlbum());
        var albums = await Task.WhenAll(requests);

        Assert.All(albums, a => Assert.Equal("Outrun", a!.Title));
        Assert.Equal(5, albums.Distinct().Count());
        _provider.Verify(p => p.GetAlbumAsync("deezer", "1"), Times.Once);
    }

    [Fact]
    public async Task MissingOrEmptyAnswers_AreAskedAgain()
    {
        _provider.Setup(p => p.GetSongAsync("deezer", "1")).ReturnsAsync((Song?)null);
        _provider.Setup(p => p.GetArtistAlbumsAsync("deezer", "2")).ReturnsAsync(() => new List<Album>());
        _provider.Setup(p => p.SearchAllAsync("x", 20, 20, 20)).ReturnsAsync(() => new SearchResult());
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        for (var i = 0; i < 2; i++)
        {
            Assert.Null(await cache.GetSongAsync("deezer", "1"));
            Assert.Empty(await cache.GetArtistAlbumsAsync("deezer", "2"));
            Assert.Empty((await cache.SearchAllAsync("x")).Songs);
        }

        _provider.Verify(p => p.GetSongAsync("deezer", "1"), Times.Exactly(2));
        _provider.Verify(p => p.GetArtistAlbumsAsync("deezer", "2"), Times.Exactly(2));
        _provider.Verify(p => p.SearchAllAsync("x", 20, 20, 20), Times.Exactly(2));
    }

    [Fact]
    public async Task AFailure_ReachesTheCallerAndIsNotKept()
    {
        _provider.SetupSequence(p => p.GetAlbumAsync("deezer", "1"))
            .ThrowsAsync(new HttpRequestException("quota"))
            .ReturnsAsync(NewAlbum());
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAlbumAsync("deezer", "1"));
        Assert.NotNull(await cache.GetAlbumAsync("deezer", "1"));
    }

    [Fact]
    public async Task AnswerIsAskedAgainOnceExpired()
    {
        _provider.Setup(p => p.GetAlbumAsync("deezer", "1")).ReturnsAsync(NewAlbum);
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMilliseconds(50));

        await cache.GetAlbumAsync("deezer", "1");
        await Task.Delay(150);
        await cache.GetAlbumAsync("deezer", "1");

        _provider.Verify(p => p.GetAlbumAsync("deezer", "1"), Times.Exactly(2));
    }

    [Fact]
    public async Task DifferentQuestions_AreKeptApart()
    {
        _provider.Setup(p => p.SearchSongsAsync("a", 20)).ReturnsAsync(() => [new Song { Title = "A" }]);
        _provider.Setup(p => p.SearchSongsAsync("a", 50)).ReturnsAsync(() => [new Song { Title = "A50" }]);
        _provider.Setup(p => p.GetPlaylistTracksAsync("deezer", "1")).ReturnsAsync(() => [new Song { Title = "P" }]);
        var cache = new CachedMetadataService(_provider.Object, TimeSpan.FromMinutes(10));

        Assert.Equal("A", (await cache.SearchSongsAsync("a")).Single().Title);
        Assert.Equal("A50", (await cache.SearchSongsAsync("a", 50)).Single().Title);
        Assert.Equal("P", (await cache.GetPlaylistTracksAsync("deezer", "1")).Single().Title);
    }
}
