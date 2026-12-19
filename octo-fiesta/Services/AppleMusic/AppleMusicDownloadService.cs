using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>
/// Downloads Apple Music songs through alacarte, which decrypts them with its wrapper and saves
/// them in its own music folder. Each file then moves into octo-fiesta's library like any other
/// download, with octo-fiesta's folder layout and tags.
/// </summary>
public class AppleMusicDownloadService : BaseDownloadService
{
    private const string AlbumPrefix = "ext-applemusic-album-";

    private readonly AlacarteClient _client;

    public AppleMusicDownloadService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILocalLibraryService localLibraryService,
        IMusicMetadataService metadataService,
        IOptions<SubsonicSettings> subsonicSettings,
        AlacarteClient client,
        IServiceProvider serviceProvider,
        ILogger<AppleMusicDownloadService> logger)
        : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings.Value, serviceProvider, logger)
    {
        _client = client;
    }

    protected override string ProviderName => AppleMusicMetadataService.ProviderName;

    public override Task<bool> IsAvailableAsync() => _client.IsReachableAsync(CancellationToken.None);

    protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
    {
        Logger.LogInformation("Asking alacarte for Apple Music song {TrackId}: {Artist} - {Title}", trackId, song.Artist, song.Title);
        var file = await _client.FetchSongAsync(trackId, cancellationToken);

        // Gone from alacarte's folder once octo-fiesta has its own copy
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);

        return new DownloadResult(stream, Path.GetExtension(file).ToLowerInvariant(), DetectQuality(file))
        {
            ContentLength = stream.Length
        };
    }

    protected override string? ExtractExternalIdFromAlbumId(string albumId)
        => albumId.StartsWith(AlbumPrefix) ? albumId[AlbumPrefix.Length..] : null;

    // alacarte's own setting decides the format
    protected override string? GetTargetQuality() => null;

    /// <summary>
    /// alacarte saves FLAC by default, and can keep ALAC, AAC or Dolby Atmos in an M4A instead.
    /// </summary>
    internal static string? DetectQuality(string file)
    {
        try
        {
            using var tagFile = TagLib.File.Create(file);
            if (tagFile is TagLib.Flac.File)
            {
                return tagFile.Properties.BitsPerSample > 16 ? "FLAC_24" : "FLAC";
            }

            var codecs = string.Join(' ', tagFile.Properties.Codecs.Select(c => c?.Description));
            if (codecs.Contains("alac", StringComparison.OrdinalIgnoreCase)) return "ALAC";
            if (codecs.Contains("mp4a", StringComparison.OrdinalIgnoreCase)) return "AAC_256";
            return null;
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or IOException)
        {
            return null;
        }
    }
}
