namespace octo_fiesta.Services.Tidal;

/// <summary>
/// Tidal's own API, called with the tokens of the account logged in with --tidal-login.
/// </summary>
public class TidalOfficialApi : ITidalApi
{
    private readonly HttpClient _httpClient;
    private readonly TidalAuthService _auth;
    private readonly ILogger<TidalOfficialApi> _logger;

    public TidalOfficialApi(IHttpClientFactory httpClientFactory, TidalAuthService auth, ILogger<TidalOfficialApi> logger)
    {
        _httpClient = httpClientFactory.CreateClient(TidalHttpClientConfiguration.AuthClientName);
        _auth = auth;
        _logger = logger;
    }

    public async Task<bool> IsAvailableAsync()
    {
        if (!_auth.IsConfigured)
        {
            _logger.LogWarning("Tidal is not authenticated. Run the login helper with --tidal-login");
            return false;
        }

        try
        {
            return await _auth.GetSessionAsync() is not null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tidal service not available");
            return false;
        }
    }

    /// <summary>
    /// The country code is appended automatically because every catalogue endpoint requires it.
    /// </summary>
    public async Task<string?> GetAsync(string path)
    {
        try
        {
            var separator = path.Contains('?') ? '&' : '?';
            var countryCode = await _auth.GetCountryCodeAsync();
            var url = $"{TidalHttpClientConfiguration.ApiBaseUrl}{path}{separator}countryCode={countryCode}";

            using var request = await _auth.CreateAuthenticatedRequestAsync(HttpMethod.Get, url);
            using var response = await _httpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Tidal API returned {StatusCode} for {Path}", response.StatusCode, path);
                return null;
            }

            return await response.Content.ReadAsStringAsync();
        }
        catch (InvalidOperationException ex)
        {
            // Missing or revoked credentials. Every search would otherwise dump a stack trace.
            _logger.LogWarning("Skipping the Tidal API call for {Path}: {Reason}", path, ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to call the Tidal API for {Path}", path);
            return null;
        }
    }

    public async Task<string?> GetPlaybackInfoAsync(string trackId, string quality, CancellationToken cancellationToken)
    {
        var countryCode = await _auth.GetCountryCodeAsync(cancellationToken);
        var url = $"{TidalHttpClientConfiguration.ApiBaseUrl}/tracks/{trackId}/playbackinfopostpaywall"
                  + $"?audioquality={quality}&playbackmode=STREAM&assetpresentation=FULL"
                  + $"&countryCode={countryCode}";

        using var request = await _auth.CreateAuthenticatedRequestAsync(HttpMethod.Get, url, cancellationToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Tidal playback info for track {TrackId} at quality {Quality} returned {StatusCode}: {Body}",
                trackId, quality, response.StatusCode, body);
            return null;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
