using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// The private API of music.youtube.com, as its web player calls it. It answers a visitor
/// without an account. Texts come in English so that labels such as "Album" or "Single" can be read.
/// </summary>
public class YouTubeMusicClient
{
    public const string HttpClientName = "YouTubeMusic";

    private const string BaseUrl = "https://music.youtube.com/youtubei/v1/";
    private const string ClientVersion = "1.20251201.01.00";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<YouTubeMusicClient> _logger;

    public YouTubeMusicClient(IHttpClientFactory httpClientFactory, ILogger<YouTubeMusicClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public static void ConfigureClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Origin", "https://music.youtube.com");
        client.DefaultRequestHeaders.Referrer = new Uri("https://music.youtube.com/");
    }

    /// <summary>
    /// A search, narrowed to one kind of item by <paramref name="filter"/>.
    /// </summary>
    public Task<JsonNode?> SearchAsync(string query, string filter, CancellationToken cancellationToken = default)
        => PostAsync("search", new JsonObject { ["query"] = query, ["params"] = filter }, cancellationToken);

    public Task<JsonNode?> BrowseAsync(string browseId, string? parameters = null, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject { ["browseId"] = browseId };
        if (parameters != null)
        {
            payload["params"] = parameters;
        }
        return PostAsync("browse", payload, cancellationToken);
    }

    /// <summary>
    /// The next page of a long list, such as the tracks of a playlist past the first hundred.
    /// </summary>
    public Task<JsonNode?> ContinueAsync(string token, CancellationToken cancellationToken = default)
        => PostAsync("browse", new JsonObject { ["continuation"] = token }, cancellationToken);

    /// <summary>
    /// The queue the player builds from a song or a playlist, which also describes the song itself.
    /// </summary>
    public Task<JsonNode?> NextAsync(string? videoId, string? playlistId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject { ["isAudioOnly"] = true };
        if (videoId != null)
        {
            payload["videoId"] = videoId;
        }
        if (playlistId != null)
        {
            payload["playlistId"] = playlistId;
        }
        return PostAsync("next", payload, cancellationToken);
    }

    private async Task<JsonNode?> PostAsync(string endpoint, JsonObject payload, CancellationToken cancellationToken)
    {
        payload["context"] = new JsonObject
        {
            ["client"] = new JsonObject
            {
                ["clientName"] = "WEB_REMIX",
                ["clientVersion"] = ClientVersion,
                ["hl"] = "en"
            }
        };

        try
        {
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _httpClientFactory.CreateClient(HttpClientName)
                .PostAsync($"{BaseUrl}{endpoint}?prettyPrint=false", content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("YouTube Music {Endpoint} answered {Status}", endpoint, (int)response.StatusCode);
                return null;
            }

            return JsonNode.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "YouTube Music {Endpoint} failed", endpoint);
            return null;
        }
    }
}
