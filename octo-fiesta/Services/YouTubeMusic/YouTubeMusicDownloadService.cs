using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using YoutubeExplode.Videos.Streams;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// Downloads YouTube Music songs with YoutubeExplode, without an account. The AAC stream is
/// saved as YouTube serves it, in an M4A, so nothing is converted.
/// </summary>
public class YouTubeMusicDownloadService : BaseDownloadService
{
    private const string AlbumPrefix = "ext-youtubemusic-album-";
    private const string Quality = "AAC_128";

    /// <summary>
    /// The stream YouTube serves without an account, AAC at 128 kbps.
    /// </summary>
    public static readonly AudioFormat ExpectedFormat = AudioFormat.Aac(128);

    private readonly YouTubeVisitorSession _youtube;

    public YouTubeMusicDownloadService(
        YouTubeVisitorSession youtube,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILocalLibraryService localLibraryService,
        IMusicMetadataService metadataService,
        IOptions<SubsonicSettings> subsonicSettings,
        IServiceProvider serviceProvider,
        ILogger<YouTubeMusicDownloadService> logger)
        : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings.Value, serviceProvider, logger)
    {
        _youtube = youtube;
    }

    protected override string ProviderName => YouTubeMusicMetadataService.ProviderName;

    public override Task<bool> IsAvailableAsync() => Task.FromResult(true);

    protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
    {
        Logger.LogInformation("Downloading YouTube Music song {TrackId}: {Artist} - {Title}", trackId, song.Artist, song.Title);

        // Recordings delivered by a label name it, the owner and the writers in their description
        try
        {
            var video = await _youtube.Client.Videos.GetAsync(trackId, cancellationToken);
            YouTubeMusicParser.ApplyDescription(song, video.Description);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Could not read the description of YouTube Music song {TrackId}", trackId);
        }

        return await _youtube.RunAsync(async youtube =>
        {
            var manifest = await youtube.Videos.Streams.GetManifestAsync(trackId, cancellationToken);
            var audio = manifest.GetAudioOnlyStreams()
                .Where(s => s.Container == Container.Mp4 && s.AudioCodec.StartsWith("mp4a.40.2", StringComparison.Ordinal))
                .TryGetWithHighestBitrate()
                ?? throw new InvalidOperationException($"YouTube serves no AAC stream for {trackId}");

            var stream = await youtube.Videos.Streams.GetAsync(audio, cancellationToken);
            return new DownloadResult(stream, ".m4a", Quality) { ContentLength = audio.Size.Bytes };
        }, cancellationToken);
    }

    protected override string? ExtractExternalIdFromAlbumId(string albumId)
        => albumId.StartsWith(AlbumPrefix) ? albumId[AlbumPrefix.Length..] : null;

    // YouTube serves a single AAC quality without an account
    protected override string? GetTargetQuality() => null;
}
