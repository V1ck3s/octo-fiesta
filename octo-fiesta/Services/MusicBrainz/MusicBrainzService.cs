using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.MusicBrainz;

/// <summary>
/// Finds a downloaded track's MusicBrainz ids, the recording from its ISRC and the release
/// from its barcode, so players and scrobblers can link it to MusicBrainz and the Cover Art Archive.
/// </summary>
public class MusicBrainzService
{
    public const string HttpClientName = "MusicBrainz";
    private const string BaseUrl = "https://musicbrainz.org/ws/2";

    // MusicBrainz allows one request per second and answers 503 to anything faster
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(1100);
    // A busy server says how long to wait; a track is written without its ids after this many tries
    private const int Attempts = 3;

    private readonly HttpClient _httpClient;
    private readonly SubsonicSettings _settings;
    private readonly ILogger<MusicBrainzService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _nextRequest = DateTime.MinValue;

    // Every track of an album has the same barcode, so the release is looked up once
    private readonly ConcurrentDictionary<string, string?> _releaseByBarcode = new();

    public MusicBrainzService(IHttpClientFactory httpClientFactory, IOptions<SubsonicSettings> settings, ILogger<MusicBrainzService> logger)
    {
        _httpClient = httpClientFactory.CreateClient(HttpClientName);
        _settings = settings.Value;
        _logger = logger;
    }

    public bool Enabled => _settings.MusicBrainzLookup;

    /// <summary>The ids MusicBrainz knows for the track, each null when it has none or did not answer.</summary>
    public async Task<(string? RecordingId, string? ReleaseId)> FindIdsAsync(Song song, CancellationToken cancellationToken)
    {
        var recordingId = string.IsNullOrWhiteSpace(song.Isrc) ? null : await FindRecordingIdAsync(song.Isrc.Trim(), cancellationToken);
        var releaseId = string.IsNullOrWhiteSpace(song.Barcode) ? null : await FindReleaseIdAsync(song.Barcode.Trim(), cancellationToken);
        return (recordingId, releaseId);
    }

    private async Task<string?> FindRecordingIdAsync(string isrc, CancellationToken cancellationToken)
    {
        using var json = await GetJsonAsync($"{BaseUrl}/isrc/{Uri.EscapeDataString(isrc)}?fmt=json", cancellationToken);
        if (json == null || !json.RootElement.TryGetProperty("recordings", out var recordings))
        {
            return null;
        }

        return recordings.EnumerateArray()
            .Select(r => r.TryGetProperty("id", out var id) ? id.GetString() : null)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));
    }

    private async Task<string?> FindReleaseIdAsync(string barcode, CancellationToken cancellationToken)
    {
        if (_releaseByBarcode.TryGetValue(barcode, out var known))
        {
            return known;
        }

        using var json = await GetJsonAsync($"{BaseUrl}/release?query=barcode:{Uri.EscapeDataString(barcode)}&fmt=json", cancellationToken);
        if (json == null || !json.RootElement.TryGetProperty("releases", out var releases))
        {
            return null;
        }

        // The search also returns near matches; only a release with this very barcode is the album.
        // MusicBrainz and the providers do not agree on leading zeros (UPC-A against EAN-13).
        var wanted = barcode.TrimStart('0');
        var releaseId = releases.EnumerateArray()
            .Where(r => r.TryGetProperty("barcode", out var b) && b.GetString()?.TrimStart('0') == wanted)
            .Select(r => r.TryGetProperty("id", out var id) ? id.GetString() : null)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

        _releaseByBarcode[barcode] = releaseId;
        return releaseId;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = _nextRequest - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }
                _nextRequest = DateTime.UtcNow + Spacing;

                using var response = await _httpClient.GetAsync(url, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
                }

                _logger.LogDebug("MusicBrainz answered {StatusCode} for {Url}", (int)response.StatusCode, url);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt == Attempts)
                {
                    return null;
                }

                if (response.Headers.RetryAfter?.Delta is { } retryAfter && retryAfter > Spacing)
                {
                    _nextRequest = DateTime.UtcNow + retryAfter;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug(ex, "MusicBrainz lookup failed for {Url}", url);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
