using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Bridge;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Bridge;

/// <summary>
/// Client of a bridge: a self-hosted catalog serving the Bridge API (docs/bridge-provider.md).
/// A lookup the bridge does not serve (404) is answered as nothing; any other failure is logged and
/// answered as nothing too, so a bridge that is down only empties its results.
/// </summary>
public class BridgeClient
{
    public const string HttpClientName = "Bridge";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);

    // How long the bridge gets to start sending a song's audio; the transfer itself has no limit
    private static readonly TimeSpan AudioStartTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly ILogger<BridgeClient> _logger;
    private AudioFormat? _expectedFormat;
    private bool _formatKnown;

    public BridgeClient(IHttpClientFactory httpClientFactory, ILogger<BridgeClient> logger)
    {
        _http = httpClientFactory.CreateClient(HttpClientName);
        _logger = logger;
    }

    public static void ConfigureClient(IServiceProvider services, HttpClient client)
    {
        var settings = services.GetRequiredService<IOptions<BridgeSettings>>().Value;
        client.BaseAddress = settings.BaseAddress;
        if (!string.IsNullOrWhiteSpace(settings.Token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token.Trim());
        }
        // Each request sets its own limit: a download lasts much longer than a lookup
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// The bridge's answer to <c>GET /</c> and its status; the about is null unless it answered 200.
    /// </summary>
    public async Task<(HttpStatusCode Status, BridgeAbout? About)> CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTimeout);
        using var response = await _http.GetAsync("", timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }
        var about = JsonSerializer.Deserialize<BridgeAbout>(await response.Content.ReadAsStringAsync(timeout.Token), JsonOptions);
        return (response.StatusCode, about);
    }

    public async Task<bool> IsReachableAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await CheckAsync(cancellationToken)).Status == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            _logger.LogWarning(ex, "The bridge is not reachable");
            return false;
        }
    }

    /// <summary>
    /// The format the bridge's audio comes in, as its <c>GET /</c> names it, asked once; null while it
    /// cannot tell, which clients see as MP3.
    /// </summary>
    public async Task<AudioFormat?> GetExpectedFormatAsync()
    {
        if (_formatKnown)
        {
            return _expectedFormat;
        }
        var about = await GetAsync<BridgeAbout>("");
        _expectedFormat = ToAudioFormat(about?.Audio);
        // Asked again until the bridge answers
        _formatKnown = about != null;
        return _expectedFormat;
    }

    internal static AudioFormat? ToAudioFormat(BridgeAudio? audio) => audio?.ContentType?.Trim().ToLowerInvariant() switch
    {
        "audio/mp4" or "audio/m4a" or "audio/aac" => AudioFormat.Aac(audio.BitRate ?? 128),
        "audio/mpeg" or "audio/mp3" => new AudioFormat("mp3", "audio/mpeg", audio.BitRate ?? 320, "mp3"),
        "audio/flac" or "audio/x-flac" => AudioFormat.Flac(),
        _ => null
    };

    public Task<BridgeSearch?> SearchAsync(string query, int songs, int albums, int artists, int playlists)
        => GetAsync<BridgeSearch>($"search?q={Uri.EscapeDataString(query)}"
            + $"&songs={Math.Max(songs, 0)}&songOffset=0&albums={Math.Max(albums, 0)}&albumOffset=0"
            + $"&artists={Math.Max(artists, 0)}&artistOffset=0&playlists={Math.Max(playlists, 0)}&playlistOffset=0");

    public Task<BridgeSong?> GetSongAsync(string id) => GetAsync<BridgeSong>($"songs/{Uri.EscapeDataString(id)}");

    public Task<BridgeAlbum?> GetAlbumAsync(string id) => GetAsync<BridgeAlbum>($"albums/{Uri.EscapeDataString(id)}");

    public Task<BridgeArtist?> GetArtistAsync(string id) => GetAsync<BridgeArtist>($"artists/{Uri.EscapeDataString(id)}");

    public Task<BridgePlaylist?> GetPlaylistAsync(string id) => GetAsync<BridgePlaylist>($"playlists/{Uri.EscapeDataString(id)}");

    public async Task<List<BridgeSong>> GetSongRadioAsync(string id, int count)
        => await GetAsync<List<BridgeSong>>($"songs/{Uri.EscapeDataString(id)}/radio?count={Math.Max(count, 0)}") ?? [];

    public async Task<List<BridgeArtist>> GetSimilarArtistsAsync(string id, int count)
        => await GetAsync<List<BridgeArtist>>($"artists/{Uri.EscapeDataString(id)}/similar?count={Math.Max(count, 0)}") ?? [];

    /// <summary>
    /// Opens a song's audio. The caller owns the response and reads its body as it arrives.
    /// </summary>
    public async Task<HttpResponseMessage> OpenAudioAsync(string id, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AudioStartTimeout);
        var response = await _http.GetAsync($"songs/{Uri.EscapeDataString(id)}/audio", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"The bridge answered {(int)status} for the audio of song {id}", null, status);
        }
        return response;
    }

    private async Task<T?> GetAsync<T>(string path) where T : class
    {
        using var timeout = new CancellationTokenSource(LookupTimeout);
        try
        {
            using var response = await _http.GetAsync(path, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Bridge lookup returned HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Bridge lookup failed");
            return null;
        }
    }
}
