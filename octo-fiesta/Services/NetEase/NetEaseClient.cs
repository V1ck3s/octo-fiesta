using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.NetEase;

/// <summary>
/// The NetEase Cloud Music API served by ncm.squid.wtf. It needs no account and answers plain
/// JSON with direct links to NetEase's CDN.
/// </summary>
public class NetEaseClient
{
    public const string HttpClientName = "NetEase";

    // NetEase's bit rate ids: the lossless file, and the highest lossy one
    public const int LosslessBitRate = 999000;
    public const int Mp3BitRate = 320000;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _baseUrl;
    private readonly ILogger<NetEaseClient> _logger;

    public NetEaseClient(IHttpClientFactory httpClientFactory, IOptions<NetEaseSettings> settings, ILogger<NetEaseClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;

        _baseUrl = (string.IsNullOrWhiteSpace(settings.Value.BaseUrl)
            ? NetEaseSettings.DefaultBaseUrl
            : settings.Value.BaseUrl).Trim().TrimEnd('/');
        if (!_baseUrl.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            _baseUrl += "/api";
        }
    }

    public static void ConfigureClient(HttpClient client)
    {
        // Searches are quick; a CDN stream keeps its own response open for its whole download
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("octo-fiesta (https://github.com/V1ck3s/octo-fiesta)");
    }

    public Task<JsonNode?> SearchAsync(string query, int type, int limit, CancellationToken cancellationToken = default) =>
        GetAsync("cloudsearch", cancellationToken,
            ("keywords", query),
            ("type", type.ToString(CultureInfo.InvariantCulture)),
            ("limit", limit.ToString(CultureInfo.InvariantCulture)));

    public Task<JsonNode?> SongDetailAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync("song/detail", cancellationToken, ("ids", id));

    public async Task<JsonNode?> SongUrlAsync(string id, int bitRate, CancellationToken cancellationToken = default)
    {
        var json = await GetAsync("song/url", cancellationToken,
            ("id", id),
            ("br", bitRate.ToString(CultureInfo.InvariantCulture)));
        return (json?["data"] as JsonArray)?.FirstOrDefault();
    }

    public Task<JsonNode?> AlbumAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync("album", cancellationToken, ("id", id));

    public Task<JsonNode?> ArtistAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync("artists", cancellationToken, ("id", id));

    public Task<JsonNode?> ArtistAlbumsAsync(string id, int limit, int offset, CancellationToken cancellationToken = default) =>
        GetAsync("artist/album", cancellationToken,
            ("id", id),
            ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ("offset", offset.ToString(CultureInfo.InvariantCulture)));

    public Task<JsonNode?> PlaylistAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync("playlist/detail", cancellationToken, ("id", id));

    public Task<JsonNode?> PlaylistTracksAsync(string id, int limit, CancellationToken cancellationToken = default) =>
        GetAsync("playlist/track/all", cancellationToken,
            ("id", id),
            ("limit", limit.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// Opens a CDN file. The caller keeps the response alive while it reads the stream.
    /// </summary>
    public Task<HttpResponseMessage> OpenStreamAsync(string url, CancellationToken cancellationToken) =>
        _httpClientFactory.CreateClient(HttpClientName)
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    private async Task<JsonNode?> GetAsync(string endpoint, CancellationToken cancellationToken, params (string Key, string Value)[] query)
    {
        var url = $"{_baseUrl}/{endpoint}";
        if (query.Length > 0)
        {
            url += "?" + string.Join("&", query.Select(p =>
                $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        }

        try
        {
            using var response = await _httpClientFactory.CreateClient(HttpClientName).GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("NetEase {Endpoint} answered {Status}", endpoint, (int)response.StatusCode);
                return null;
            }

            return JsonNode.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "NetEase {Endpoint} failed", endpoint);
            return null;
        }
    }
}
