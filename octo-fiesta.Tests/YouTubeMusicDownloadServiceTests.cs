using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.YouTubeMusic;
using static octo_fiesta.Services.Common.BaseDownloadService;

namespace octo_fiesta.Tests;

/// <summary>
/// The audio stream must not wait for the video description: it only feeds tags, which are written
/// once the download ends, while playback waits on the stream.
/// </summary>
public class YouTubeMusicDownloadServiceTests
{
    private const string LabelDescription = "Provided to YouTube by Test Label\n\nSong · Artist\n\nComposer: Jane Doe";

    private sealed class TestService : YouTubeMusicDownloadService
    {
        private readonly Func<Task<string?>> _description;

        public TestService(Func<Task<string?>> description) : base(
            new YouTubeVisitorSession(NullLogger<YouTubeVisitorSession>.Instance),
            new Mock<IHttpClientFactory>().Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Library:DownloadPath"] = Path.Combine(Path.GetTempPath(), "octo-yt-tests") }).Build(),
            new Mock<ILocalLibraryService>().Object,
            new Mock<IMusicMetadataService>().Object,
            Options.Create(new SubsonicSettings()),
            new Mock<IServiceProvider>().Object,
            NullLogger<YouTubeMusicDownloadService>.Instance)
        {
            _description = description;
        }

        public Task<DownloadResult> Download(string trackId, Song song) => DownloadTrackAsync(trackId, song, CancellationToken.None);

        protected override Task<string?> FetchDescriptionAsync(string trackId, CancellationToken cancellationToken) => _description();

        protected override Task<DownloadResult> OpenAudioStreamAsync(string trackId, CancellationToken cancellationToken)
            => Task.FromResult(new DownloadResult(new MemoryStream([1, 2, 3]), ".m4a", "AAC_128") { ContentLength = 3 });
    }

    [Fact]
    public async Task DownloadTrack_ReturnsStreamBeforeDescriptionCompletes()
    {
        var service = new TestService(async () => { await Task.Delay(2000); return LabelDescription; });

        var watch = Stopwatch.StartNew();
        var result = await service.Download("vid", new Song { Title = "Song", Artist = "Artist" });
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 500, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(3, result.ContentLength);
    }

    [Fact]
    public async Task DownloadTrack_AppliesDescriptionBeforeTagging()
    {
        var song = new Song { Title = "Song", Artist = "Artist" };
        var service = new TestService(() => Task.FromResult<string?>(LabelDescription));

        var result = await service.Download("vid", song);
        Assert.NotNull(result.PendingMetadata);
        await result.PendingMetadata!;

        Assert.Equal("Test Label", song.Label);
        Assert.Equal("Jane Doe", song.Composer);
    }

    [Fact]
    public async Task DownloadTrack_DescriptionFailureDoesNotFailDownload()
    {
        var song = new Song { Title = "Song", Artist = "Artist" };
        var service = new TestService(() => Task.FromException<string?>(new HttpRequestException("youtube said no")));

        var result = await service.Download("vid", song);

        Assert.Equal(3, result.ContentLength);
        Assert.NotNull(result.PendingMetadata);
        await result.PendingMetadata!; // completes without throwing
        Assert.Null(song.Label);
    }
}
