using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.PostDownload;

namespace octo_fiesta.Tests;

public class BaseDownloadServicePostDownloadTests : IDisposable
{
    private const string Provider = "fake";
    private const string AlbumId = "album-1";

    private readonly string _artist = "PostDownloadArtist" + Guid.NewGuid().ToString("N");
    private readonly string _testDownloadPath = Path.Combine(Path.GetTempPath(), "octo-fiesta-post-download-tests-" + Guid.NewGuid());
    private readonly Mock<ILocalLibraryService> _localLibraryServiceMock = new();
    private readonly Mock<IPostDownloadHook> _hookMock = new();
    private readonly ConcurrentDictionary<string, string> _registeredPaths = new();
    private readonly TaskCompletionSource<IReadOnlyList<string>> _albumPaths = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BaseDownloadServicePostDownloadTests()
    {
        _localLibraryServiceMock
            .Setup(x => x.RegisterDownloadedSongAsync(It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<Song, string, string?>((song, path, _) => _registeredPaths[song.ExternalId!] = path)
            .Returns(Task.CompletedTask);
        _localLibraryServiceMock
            .Setup(x => x.GetLocalPathForExternalSongAsync(Provider, It.IsAny<string>()))
            .ReturnsAsync((string _, string id) => _registeredPaths.TryGetValue(id, out var path) ? path : null);

        _hookMock.SetupGet(x => x.HasAlbumCommand).Returns(true);
        _hookMock
            .Setup(x => x.AlbumDownloaded(It.IsAny<Album>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
            .Callback<Album, string, string, IReadOnlyList<string>>((_, _, _, paths) => _albumPaths.TrySetResult(paths));
    }

    public void Dispose()
    {
        foreach (var path in new[] { _testDownloadPath, Path.Combine(PathHelper.GetCachePath(), _artist) })
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
    }

    [Fact]
    public async Task PermanentDownload_RunsTheTrackHook()
    {
        var service = CreateService(new SubsonicSettings());

        var path = await service.DownloadSongAsync(Provider, "track-1");

        _hookMock.Verify(x => x.TrackDownloaded(It.Is<Song>(s => s.ExternalId == "track-1"), path), Times.Once);
    }

    [Fact]
    public async Task CacheDownload_DoesNotRunTheTrackHook()
    {
        var service = CreateService(new SubsonicSettings { StorageMode = StorageMode.Cache });

        await service.DownloadSongAsync(Provider, "track-1");

        _hookMock.Verify(x => x.TrackDownloaded(It.IsAny<Song>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AlbumMode_RunsTheAlbumHookWithEveryTrackOnceTheAlbumIsDone()
    {
        var service = CreateService(new SubsonicSettings { DownloadMode = DownloadMode.Album });

        var playedPath = await service.DownloadSongAsync(Provider, "track-1");

        var paths = await _albumPaths.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, paths.Count);
        Assert.Contains(playedPath, paths);
        Assert.All(paths, p => Assert.True(File.Exists(p)));
        _hookMock.Verify(x => x.AlbumDownloaded(
            It.Is<Album>(a => a.Title == "Album"), Provider, AlbumId, It.IsAny<IReadOnlyList<string>>()), Times.Once);
    }

    [Fact]
    public async Task StarredAlbum_RunsTheAlbumHook()
    {
        var service = CreateService(new SubsonicSettings());

        service.DownloadFullAlbumInBackground(Provider, AlbumId);

        var paths = await _albumPaths.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, paths.Count);
    }

    [Fact]
    public async Task AlbumAlreadyInLibrary_DoesNotRunTheAlbumHook()
    {
        var service = CreateService(new SubsonicSettings());
        await service.DownloadSongAsync(Provider, "track-1");
        await service.DownloadSongAsync(Provider, "track-2");

        service.DownloadFullAlbumInBackground(Provider, AlbumId);

        // Nothing to wait on when the hook is skipped; give the background task time to finish
        await Task.Delay(500);
        _hookMock.Verify(x => x.AlbumDownloaded(
            It.IsAny<Album>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
    }

    private FakeDownloadService CreateService(SubsonicSettings settings)
    {
        Song Track(string id, int number) => new()
        {
            ExternalProvider = Provider,
            ExternalId = id,
            Title = "Title " + id,
            Artist = _artist,
            Album = "Album",
            AlbumId = AlbumId,
            Track = number
        };

        var tracks = new List<Song> { Track("track-1", 1), Track("track-2", 2) };

        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync(Provider, AlbumId))
            .ReturnsAsync(new Album { Id = AlbumId, Title = "Album", Artist = _artist, Songs = tracks });
        foreach (var track in tracks)
        {
            metadataServiceMock
                .Setup(x => x.GetSongAsync(Provider, track.ExternalId!))
                .ReturnsAsync(track);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Library:DownloadPath"] = _testDownloadPath
            })
            .Build();

        var serviceProviderMock = new Mock<IServiceProvider>();
        serviceProviderMock.Setup(x => x.GetService(typeof(IPostDownloadHook))).Returns(_hookMock.Object);

        return new FakeDownloadService(
            new Mock<IHttpClientFactory>().Object,
            config,
            _localLibraryServiceMock.Object,
            metadataServiceMock.Object,
            settings,
            serviceProviderMock.Object,
            NullLogger.Instance);
    }

    private sealed class FakeDownloadService : BaseDownloadService
    {
        protected override string ProviderName => Provider;

        public FakeDownloadService(
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILocalLibraryService localLibraryService,
            IMusicMetadataService metadataService,
            SubsonicSettings subsonicSettings,
            IServiceProvider serviceProvider,
            ILogger logger)
            : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings, serviceProvider, logger)
        {
        }

        public override Task<bool> IsAvailableAsync() => Task.FromResult(true);

        protected override string? ExtractExternalIdFromAlbumId(string albumId) => albumId;

        protected override string? GetTargetQuality() => "MP3_320";

        protected override Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
        {
            var stream = new MemoryStream(new byte[] { 0x49, 0x44, 0x33 });
            return Task.FromResult(new DownloadResult(stream, "mp3", "MP3_320"));
        }
    }
}
