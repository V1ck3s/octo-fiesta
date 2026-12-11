using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

public class BaseDownloadServiceAlbumUpgradeTests : IDisposable
{
    private const string Provider = "fake";
    private const string AlbumId = "album-1";
    private const string OwnedTrackId = "track-owned";

    private readonly string _testDownloadPath;
    private string _ownedTrackPath;

    public BaseDownloadServiceAlbumUpgradeTests()
    {
        _testDownloadPath = Path.Combine(Path.GetTempPath(), "octo-fiesta-album-upgrade-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_testDownloadPath);

        _ownedTrackPath = Path.Combine(_testDownloadPath, "owned.mp3");
        File.WriteAllText(_ownedTrackPath, "mp3");
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDownloadPath))
        {
            Directory.Delete(_testDownloadPath, true);
        }
    }

    [Fact]
    public async Task DownloadFullAlbum_WhenAutoUpgradeEnabled_UpgradesTrackBelowTargetQuality()
    {
        var service = CreateService(autoUpgradeQuality: true);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Equal(new[] { OwnedTrackId }, service.DownloadedTrackIds);
    }

    [Fact]
    public async Task DownloadFullAlbum_WhenAutoUpgradeDisabled_LeavesOwnedTrackAlone()
    {
        var service = CreateService(autoUpgradeQuality: false);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Empty(service.DownloadedTrackIds);
    }

    [Fact]
    public async Task QualityUpgrade_KeepsOldFileUntilNewOneIsWritten()
    {
        var service = CreateService(autoUpgradeQuality: true);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Equal(new[] { true }, service.OldFilePresentDuringDownload);
        Assert.False(File.Exists(_ownedTrackPath));
        Assert.Single(Directory.GetFiles(_testDownloadPath, "*.flac", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task QualityUpgrade_WhenDownloadFails_LeavesOldFileUntouched()
    {
        var service = CreateService(autoUpgradeQuality: true);
        service.FailDownload = true;

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Equal("mp3", File.ReadAllText(_ownedTrackPath));
        Assert.Equal(new[] { "owned.mp3" }, Directory.GetFiles(_testDownloadPath, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName));
    }

    [Fact]
    public async Task QualityUpgrade_WithSameFileName_ReplacesFileInPlace()
    {
        var targetPath = PathHelper.BuildTrackPath(_testDownloadPath, CreateSong(), ".flac",
            new SubsonicSettings().FolderTemplate, "FLAC");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.WriteAllText(targetPath, "old");
        _ownedTrackPath = targetPath;
        var service = CreateService(autoUpgradeQuality: true);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Equal(new[] { targetPath }, Directory.GetFiles(Path.GetDirectoryName(targetPath)!));
        Assert.NotEqual("old", File.ReadAllText(targetPath));
    }

    [Fact]
    public async Task DownloadFullAlbum_TagsTheFeaturedArtistsTheListingLeavesOut()
    {
        var listed = CreateSong();
        listed.Artists = [new Artist { Name = "Artist" }];
        listed.AlbumId = AlbumId;
        var single = CreateSong();
        single.AlbumId = AlbumId;
        single.Artists = [new Artist { Name = "Artist" }, new Artist { Name = "Guest" }];
        var service = CreateService(autoUpgradeQuality: true, listedSong: listed, singleSong: single);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Equal(new[] { "Artist", "Guest" }, service.DownloadedSongs.Single().Artists.Select(a => a.Name));
    }

    [Fact]
    public async Task QualityUpgrade_WhenTheProviderHasNothingBetter_IsNotTriedAgain()
    {
        var service = CreateService(autoUpgradeQuality: true);
        service.ServedQuality = "MP3_320";

        await service.DownloadAlbumAsync(AlbumId);
        Assert.Equal("FLAC", service.Mapping.UpgradeUnavailableFor);

        // A fresh service stands for a restart: only the saved mapping remembers the attempt
        var afterRestart = CreateService(autoUpgradeQuality: true, mapping: service.Mapping);
        await afterRestart.DownloadAlbumAsync(AlbumId);

        Assert.Single(service.DownloadedTrackIds);
        Assert.Empty(afterRestart.DownloadedTrackIds);
    }

    [Fact]
    public async Task QualityUpgrade_IsTriedAgainOnceTheTargetChanges()
    {
        var service = CreateService(autoUpgradeQuality: true);
        service.Mapping.UpgradeUnavailableFor = "FLAC_24";

        await service.DownloadAlbumAsync(AlbumId);

        Assert.Single(service.DownloadedTrackIds);
    }

    private static Song CreateSong() => new()
    {
        ExternalId = OwnedTrackId,
        Title = "Owned",
        Artist = "Artist",
        Album = "Album"
    };

    [Fact]
    public async Task QualityUpgrade_InCacheMode_ReplacesLibraryFile()
    {
        var service = CreateService(autoUpgradeQuality: true, StorageMode.Cache);

        await service.DownloadAlbumAsync(AlbumId);

        Assert.False(File.Exists(_ownedTrackPath));
        var upgraded = Assert.Single(Directory.GetFiles(_testDownloadPath, "*.flac", SearchOption.AllDirectories));
        Assert.Equal(upgraded, service.Mapping.LocalPath);
        Assert.Equal("FLAC", service.Mapping.DownloadedQuality);
    }

    private FakeAlbumUpgradeDownloadService CreateService(bool autoUpgradeQuality, StorageMode storageMode = StorageMode.Permanent,
        Song? listedSong = null, Song? singleSong = null, LocalSongMapping? mapping = null)
    {
        mapping ??= new LocalSongMapping
        {
            ExternalProvider = Provider,
            ExternalId = OwnedTrackId,
            LocalPath = _ownedTrackPath,
            DownloadedQuality = "MP3_320"
        };

        var song = listedSong ?? CreateSong();

        var localLibraryServiceMock = new Mock<ILocalLibraryService>();
        localLibraryServiceMock
            .Setup(x => x.GetLocalPathForExternalSongAsync(Provider, OwnedTrackId))
            .ReturnsAsync(() => mapping.LocalPath);
        localLibraryServiceMock
            .Setup(x => x.GetMappingForExternalSongAsync(Provider, OwnedTrackId))
            .ReturnsAsync(() => mapping);
        localLibraryServiceMock
            .Setup(x => x.RegisterDownloadedSongAsync(It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<Song, string, string?>((_, localPath, quality) =>
            {
                mapping.LocalPath = localPath;
                mapping.DownloadedQuality = quality;
            })
            .Returns(Task.CompletedTask);
        localLibraryServiceMock
            .Setup(x => x.MarkUpgradeUnavailableAsync(Provider, OwnedTrackId, It.IsAny<string>()))
            .Callback<string, string, string>((_, _, target) => mapping.UpgradeUnavailableFor = target)
            .Returns(Task.CompletedTask);
        localLibraryServiceMock
            .Setup(x => x.TriggerLibraryScanAsync())
            .ReturnsAsync(true);

        var metadataServiceMock = new Mock<IMusicMetadataService>();
        metadataServiceMock
            .Setup(x => x.GetAlbumAsync(Provider, AlbumId))
            .ReturnsAsync(new Album { Id = AlbumId, Title = "Album", Artist = "Artist", Songs = new List<Song> { song } });
        metadataServiceMock
            .Setup(x => x.GetSongAsync(Provider, OwnedTrackId))
            .ReturnsAsync(singleSong ?? song);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Library:DownloadPath"] = _testDownloadPath
            })
            .Build();

        return new FakeAlbumUpgradeDownloadService(
            mapping,
            new Mock<IHttpClientFactory>().Object,
            config,
            localLibraryServiceMock.Object,
            metadataServiceMock.Object,
            new SubsonicSettings { AutoUpgradeQuality = autoUpgradeQuality, StorageMode = storageMode },
            new Mock<IServiceProvider>().Object,
            NullLogger.Instance);
    }

    private sealed class FakeAlbumUpgradeDownloadService : BaseDownloadService
    {
        protected override string ProviderName => Provider;

        public List<string> DownloadedTrackIds { get; } = new();
        public List<Song> DownloadedSongs { get; } = new();
        public List<bool> OldFilePresentDuringDownload { get; } = new();
        public bool FailDownload { get; set; }
        public string ServedQuality { get; set; } = "FLAC";

        public FakeAlbumUpgradeDownloadService(
            LocalSongMapping mapping,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILocalLibraryService localLibraryService,
            IMusicMetadataService metadataService,
            SubsonicSettings subsonicSettings,
            IServiceProvider serviceProvider,
            ILogger logger)
            : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings, serviceProvider, logger)
        {
            Mapping = mapping;
        }

        public LocalSongMapping Mapping { get; }

        public Task DownloadAlbumAsync(string albumExternalId) => DownloadFullAlbumAsync(albumExternalId);

        public override Task<bool> IsAvailableAsync() => Task.FromResult(true);

        protected override string? ExtractExternalIdFromAlbumId(string albumId) => albumId;

        protected override string? GetTargetQuality() => "FLAC";

        protected override Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
        {
            DownloadedTrackIds.Add(trackId);
            DownloadedSongs.Add(song);
            OldFilePresentDuringDownload.Add(LocalLibraryService.GetMappingForExternalSongAsync(Provider, trackId).Result is { } m
                && File.Exists(m.LocalPath));
            if (FailDownload)
            {
                throw new HttpRequestException("download failed");
            }
            var stream = new MemoryStream(new byte[] { 0x66, 0x4C, 0x61, 0x43 });
            return Task.FromResult(new DownloadResult(stream, ".flac", ServedQuality));
        }
    }
}
