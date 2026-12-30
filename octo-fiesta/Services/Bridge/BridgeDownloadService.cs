using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.Bridge;

/// <summary>
/// Downloads a bridge's songs from <c>/songs/{id}/audio</c>, saved as the bridge serves them. With the
/// length the bridge announces, a song plays while it downloads.
/// </summary>
public class BridgeDownloadService : BaseDownloadService
{
    private const string AlbumPrefix = "ext-bridge-album-";

    private readonly BridgeClient _client;

    public BridgeDownloadService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILocalLibraryService localLibraryService,
        IMusicMetadataService metadataService,
        IOptions<SubsonicSettings> subsonicSettings,
        BridgeClient client,
        IServiceProvider serviceProvider,
        ILogger<BridgeDownloadService> logger)
        : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings.Value, serviceProvider, logger)
    {
        _client = client;
    }

    protected override string ProviderName => BridgeMetadataService.ProviderName;

    public override Task<bool> IsAvailableAsync() => _client.IsReachableAsync(CancellationToken.None);

    protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
    {
        Logger.LogInformation("Downloading bridge song {TrackId}: {Artist} - {Title}", trackId, song.Artist, song.Title);
        var response = await _client.OpenAudioAsync(trackId, cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        var stream = await HttpResponseStream.CreateAsync(response, cancellationToken);
        return new DownloadResult(stream, Extension(contentType), Quality(contentType, await _client.GetExpectedFormatAsync()))
        {
            ContentLength = stream.ContentLength
        };
    }

    /// <summary>The file extension of the audio's Content-Type; MP3 when it names none octo-fiesta knows.</summary>
    internal static string Extension(string? contentType) => contentType?.Trim().ToLowerInvariant() switch
    {
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "audio/aac" => ".m4a",
        "audio/flac" or "audio/x-flac" => ".flac",
        _ => ".mp3"
    };

    /// <summary>The quality saved with the file, from the format the bridge announces for its audio.</summary>
    internal static string? Quality(string? contentType, AudioFormat? announced) => Extension(contentType) switch
    {
        ".flac" => "FLAC",
        ".m4a" => $"AAC_{(announced?.Codec == "aac" ? announced.BitRate : 128)}",
        ".mp3" => $"MP3_{(announced?.Codec == "mp3" ? announced.BitRate : 320)}",
        _ => null
    };

    protected override string? ExtractExternalIdFromAlbumId(string albumId)
        => albumId.StartsWith(AlbumPrefix) ? albumId[AlbumPrefix.Length..] : null;

    // A bridge serves one quality
    protected override string? GetTargetQuality() => null;
}
