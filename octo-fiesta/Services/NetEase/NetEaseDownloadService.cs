using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.NetEase;

/// <summary>
/// Downloads NetEase Cloud Music tracks from the CDN links ncm.squid.wtf resolves: lossless FLAC
/// where the track has one, 320 kbps MP3 otherwise. Needs no account.
/// </summary>
public class NetEaseDownloadService : BaseDownloadService
{
    private const string AlbumPrefix = NetEaseParser.AlbumPrefix;

    /// <summary>The lossless file most tracks have; the 320 kbps MP3 is the fallback.</summary>
    public static readonly AudioFormat ExpectedFormat = AudioFormat.Flac();

    private readonly NetEaseClient _client;

    public NetEaseDownloadService(
        NetEaseClient client,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILocalLibraryService localLibraryService,
        IMusicMetadataService metadataService,
        IOptions<SubsonicSettings> subsonicSettings,
        IServiceProvider serviceProvider,
        ILogger<NetEaseDownloadService> logger)
        : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings.Value, serviceProvider, logger)
    {
        _client = client;
    }

    protected override string ProviderName => NetEaseParser.ProviderName;

    public override async Task<bool> IsAvailableAsync()
        => await _client.SearchAsync("Daft Punk", 1, 1, CancellationToken.None) is not null;

    protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
    {
        Logger.LogInformation("Downloading NetEase song {TrackId}: {Artist} - {Title}", trackId, song.Artist, song.Title);

        var lossless = await _client.SongUrlAsync(trackId, NetEaseClient.LosslessBitRate, cancellationToken);
        var result = await OpenAsync(lossless, "flac", "FLAC", cancellationToken);
        if (result != null) return result;

        Logger.LogInformation("NetEase song {TrackId} has no lossless file, taking the 320 kbps MP3", trackId);
        var mp3 = await _client.SongUrlAsync(trackId, NetEaseClient.Mp3BitRate, cancellationToken);
        result = await OpenAsync(mp3, "mp3", "MP3_320", cancellationToken);
        if (result != null) return result;

        throw new InvalidOperationException(
            $"NetEase has no playable file for track {trackId}: it may be region-locked or VIP-only");
    }

    private async Task<DownloadResult?> OpenAsync(JsonNode? item, string expectedType, string quality, CancellationToken cancellationToken)
    {
        var url = NetEaseParser.Str(item?["url"]);
        if (url == null || item?["freeTrialInfo"] is not null) return null;
        if (!string.Equals(NetEaseParser.Str(item?["type"]), expectedType, StringComparison.OrdinalIgnoreCase)) return null;

        // NetEase hands out http links; its CDN serves the same files over https
        url = url.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
        var response = await _client.OpenStreamAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            Logger.LogWarning("NetEase CDN answered {Status} for the {Quality} file", (int)response.StatusCode, quality);
            response.Dispose();
            return null;
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        // The response stays undisposed while the stream is read; it ends with the stream
        return new DownloadResult(stream, "." + expectedType, quality)
        {
            ContentLength = response.Content.Headers.ContentLength ?? NetEaseParser.Long(item?["size"])
        };
    }

    protected override string? ExtractExternalIdFromAlbumId(string albumId)
        => albumId.StartsWith(AlbumPrefix) ? albumId[AlbumPrefix.Length..] : null;

    protected override string? GetTargetQuality() => "FLAC";
}
