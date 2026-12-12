using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.AppleMusic;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>
/// Client of alacarte's integration API, which searches the Apple Music catalog and
/// downloads songs into alacarte's music folder.
/// </summary>
public class AlacarteClient
{
    public const string HttpClientName = "Alacarte";

    /// <summary>
    /// alacarte answers a search with at most 25 results of each type.
    /// </summary>
    public const int MaxSearchResults = 25;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);

    // alacarte gives up on a download after 15 minutes and says so
    private static readonly TimeSpan EnsureTimeout = TimeSpan.FromMinutes(16);

    private readonly HttpClient _http;
    private readonly AppleMusicSettings _settings;
    private readonly ILogger<AlacarteClient> _logger;

    public AlacarteClient(IHttpClientFactory httpClientFactory, IOptions<AppleMusicSettings> settings, ILogger<AlacarteClient> logger)
    {
        _http = httpClientFactory.CreateClient(HttpClientName);
        _settings = settings.Value;
        _logger = logger;
    }

    // alacarte converts to FLAC unless told to keep the original files
    public AudioFormat ExpectedFormat => AudioFormat.Flac();

    public static void ConfigureClient(IServiceProvider services, HttpClient client)
    {
        var settings = services.GetRequiredService<IOptions<AppleMusicSettings>>().Value;
        if (!string.IsNullOrWhiteSpace(settings.AlacarteUrl))
        {
            client.BaseAddress = new Uri(settings.AlacarteUrl.Trim().TrimEnd('/') + "/api/integration/v1/");
        }
        if (!string.IsNullOrWhiteSpace(settings.ApiToken))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken.Trim());
        }
        // Each request sets its own limit, a download waits much longer than a lookup
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    public Task<AppleMusicSearch?> SearchAsync(string query, int songs, int albums, int artists, int playlists)
        => GetAsync<AppleMusicSearch>($"search?q={Uri.EscapeDataString(query)}"
            + $"&songs={Limit(songs)}&albums={Limit(albums)}&artists={Limit(artists)}&playlists={Limit(playlists)}");

    public Task<AppleMusicSong?> GetSongAsync(string id) => GetAsync<AppleMusicSong>($"songs/{Uri.EscapeDataString(id)}");

    public Task<AppleMusicAlbum?> GetAlbumAsync(string id) => GetAsync<AppleMusicAlbum>($"albums/{Uri.EscapeDataString(id)}");

    public Task<AppleMusicArtist?> GetArtistAsync(string id) => GetAsync<AppleMusicArtist>($"artists/{Uri.EscapeDataString(id)}");

    public Task<AppleMusicPlaylist?> GetPlaylistAsync(string id) => GetAsync<AppleMusicPlaylist>($"playlists/{Uri.EscapeDataString(id)}");

    /// <summary>
    /// Has alacarte download the song into its music folder, which octo-fiesta sees too, and
    /// returns the file there.
    /// </summary>
    public async Task<string> FetchSongAsync(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.AlacarteMusicPath))
        {
            throw new InvalidOperationException("AppleMusic:AlacarteMusicPath is not set, octo-fiesta cannot reach the files alacarte downloads");
        }

        var ensured = await EnsureSongAsync(id, cancellationToken);
        var file = ResolveInFolder(_settings.AlacarteMusicPath, ensured.Path);
        if (!File.Exists(file))
        {
            throw new FileNotFoundException(
                $"alacarte saved {ensured.Path}, which is not in {_settings.AlacarteMusicPath}. "
                + "AppleMusic:AlacarteMusicPath must be where alacarte's music folder is mounted", file);
        }
        return file;
    }

    /// <summary>
    /// The path alacarte gives is relative to its music folder, and must stay inside it.
    /// </summary>
    internal static string ResolveInFolder(string folder, string relativePath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!full.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"alacarte gave a path outside its music folder: {relativePath}");
        }
        return full;
    }

    /// <summary>
    /// Has alacarte download the song unless it already holds it, and returns where the file is.
    /// </summary>
    private async Task<AlacarteEnsureResult> EnsureSongAsync(string id, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EnsureTimeout);

        using var response = await _http.PostAsync($"songs/{Uri.EscapeDataString(id)}/ensure", null, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"alacarte could not download Apple Music song {id}: {ErrorMessage(body)}", null, response.StatusCode);
        }

        var result = JsonSerializer.Deserialize<AlacarteEnsureResult>(body, JsonOptions);
        if (string.IsNullOrEmpty(result?.Path))
        {
            throw new InvalidOperationException($"alacarte gave no file for Apple Music song {id}");
        }
        return result;
    }

    /// <summary>
    /// A search that alacarte answers proves both the address and the token.
    /// </summary>
    public async Task<HttpStatusCode> CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTimeout);
        using var response = await _http.GetAsync("search?q=&songs=1&albums=0&artists=0&playlists=0", timeout.Token);
        return response.StatusCode;
    }

    public async Task<bool> IsReachableAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await CheckAsync(cancellationToken) == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "alacarte is not reachable");
            return false;
        }
    }

    private static int Limit(int requested) => Math.Clamp(requested, 0, MaxSearchResults);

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

            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("alacarte answered {Status} to {Path}: {Error}",
                    (int)response.StatusCode, path, ErrorMessage(body));
                return null;
            }
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "alacarte request {Path} failed", path);
            return null;
        }
    }

    /// <summary>
    /// alacarte puts its reason in an "error" field.
    /// </summary>
    private static string ErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
            {
                return error.GetString()!;
            }
        }
        catch (JsonException)
        {
        }
        return body.Length > 300 ? body[..300] : body;
    }
}
