using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Tidal;

/// <summary>
/// A self-hosted hifi-api instance (https://github.com/binimum/hifi-api). It holds the Tidal
/// accounts and answers with Tidal's own objects inside an envelope, under endpoints of its
/// own, so each v1 path is sent to the endpoint that serves it and the answer is unwrapped.
/// </summary>
public class TidalHifiApi : ITidalApi
{
    private static readonly TimeSpan MaxPlaybackQueuePollDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The search parameter hifi-api takes for each type Tidal's /search takes.
    /// </summary>
    private static readonly Dictionary<string, string> SearchParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TRACKS"] = "s",
        ["ALBUMS"] = "al",
        ["ARTISTS"] = "a",
        ["PLAYLISTS"] = "p"
    };

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly ILogger<TidalHifiApi> _logger;

    internal TimeSpan PlaybackQueueTimeout { get; set; } = TimeSpan.FromMinutes(3);

    internal TimeSpan PlaybackQueuePollDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TidalHifiApi(IHttpClientFactory httpClientFactory, IOptions<TidalSettings> settings, ILogger<TidalHifiApi> logger)
    {
        _httpClient = httpClientFactory.CreateClient(TidalHttpClientConfiguration.HifiApiClientName);
        _baseUri = new Uri(settings.Value.HifiApiUrl!.Trim().TrimEnd('/') + "/");
        _logger = logger;
    }

    public async Task<bool> IsAvailableAsync()
    {
        try
        {
            using var response = await _httpClient.GetAsync(_baseUri);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The hifi-api instance at {Url} is not reachable", _baseUri);
            return false;
        }
    }

    public async Task<string?> GetAsync(string path)
    {
        var separator = path.IndexOf('?');
        var segments = (separator < 0 ? path : path[..separator]).Trim('/').Split('/');
        var query = QueryHelpers.ParseQuery(separator < 0 ? "" : path[separator..]);
        string Query(string name, string fallback = "") => query.TryGetValue(name, out var value) ? value.ToString() : fallback;

        var answer = segments switch
        {
            ["search"] => await SearchAsync(Query("query"), Query("types", "TRACKS"), Query("limit", "25")),
            ["tracks", var id] => (await SendAsync($"info/?id={id}"))?["data"],
            ["tracks", var id, "recommendations"] => (await SendAsync($"recommendations/?id={id}"))?["data"],
            ["pages", "mix"] => MixPage((await SendAsync($"mix/?id={Uri.EscapeDataString(Query("mixId"))}"))?["items"]),
            ["albums", var id] => (await SendAsync($"album/?id={id}&limit=1"))?["data"],
            ["albums", var id, "items"] => Items((await SendAsync($"album/?id={id}&limit={Query("limit", "100")}"))?["data"]?["items"]),
            ["artists", var id] => (await SendAsync($"artist/?id={id}"))?["artist"],
            ["artists", var id, "similar"] => Items((await SendAsync($"artist/similar/?id={id}"))?["artists"]),
            // One call gives albums, EPs and singles together
            ["artists", _, "albums"] when Query("filter") == "EPSANDSINGLES" => Items(new JsonArray()),
            ["artists", var id, "albums"] => (await SendAsync($"artist/?f={id}&skip_tracks=true"))?["albums"],
            ["playlists", var id] => (await SendAsync($"playlist/?id={Uri.EscapeDataString(id)}&limit=1"))?["playlist"],
            ["playlists", var id, "items"] => PlaylistItems(await SendAsync(
                $"playlist/?id={Uri.EscapeDataString(id)}&limit={Query("limit", "100")}&offset={Query("offset", "0")}")),
            _ => null
        };

        return answer?.ToJsonString();
    }

    public async Task<string?> GetPlaybackInfoAsync(string trackId, string quality, CancellationToken cancellationToken)
    {
        var response = await _httpClient.GetAsync(new Uri(_baseUri, $"track/?id={trackId}&quality={quality}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            response = await WaitForQueuedPlaybackAsync(response, trackId, cancellationToken);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "hifi-api playback info for track {TrackId} at quality {Quality} returned {StatusCode}: {Body}",
                    trackId, quality, response.StatusCode, body);
                return null;
            }

            return JsonNode.Parse(body)?["data"]?.ToJsonString();
        }
    }

    /// <summary>
    /// Tracks, albums, artists and playlists are each searched on their own endpoint, so a
    /// search over several types is put back together as Tidal's /search answers it.
    /// </summary>
    private async Task<JsonNode?> SearchAsync(string query, string types, string limit)
    {
        var text = Uri.EscapeDataString(query);
        var searches = types.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(SearchParameters.ContainsKey)
            .Select(async type =>
            {
                var key = type.ToLowerInvariant();
                var data = (await SendAsync($"search/?{SearchParameters[type]}={text}&limit={limit}"))?["data"];
                // Tracks come straight as a page, the other types inside a top-hits answer
                return (Key: key, Page: key == "tracks" ? data : data?[key]);
            });

        var pages = await Task.WhenAll(searches);
        if (pages.All(p => p.Page is null))
        {
            return null;
        }

        var result = new JsonObject();
        foreach (var (key, page) in pages)
        {
            result[key] = page?.DeepClone();
        }

        return result;
    }

    private static JsonNode? Items(JsonNode? items)
        => items is null ? null : new JsonObject { ["items"] = items.DeepClone() };

    /// <summary>
    /// A mix's tracks put back in the page Tidal gives a mix as, its track list module.
    /// </summary>
    private static JsonNode? MixPage(JsonNode? items)
        => items is null ? null : new JsonObject
        {
            ["rows"] = new JsonArray(new JsonObject
            {
                ["modules"] = new JsonArray(new JsonObject
                {
                    ["type"] = "TRACK_LIST",
                    ["pagedList"] = Items(items)
                })
            })
        };

    /// <summary>
    /// The page of a playlist's tracks, with the total Tidal gives on its items page so that
    /// the caller knows when to stop.
    /// </summary>
    private static JsonNode? PlaylistItems(JsonNode? answer)
    {
        if (Items(answer?["items"]) is not JsonObject page)
        {
            return null;
        }

        if (answer?["playlist"]?["numberOfTracks"] is { } total)
        {
            page["totalNumberOfItems"] = total.DeepClone();
        }

        return page;
    }

    private async Task<JsonNode?> SendAsync(string relative)
    {
        try
        {
            using var response = await _httpClient.GetAsync(new Uri(_baseUri, relative));
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("hifi-api returned {StatusCode} for {Path}", response.StatusCode, relative);
                return null;
            }

            return JsonNode.Parse(await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to call hifi-api for {Path}", relative);
            return null;
        }
    }

    /// <summary>
    /// hifi-api answers 202 when all its playback accounts are busy, with the address where
    /// the request can be followed. That address is polled until it gives the track. A request
    /// given up on is cancelled, so that it does not hold an account for nothing.
    /// </summary>
    private async Task<HttpResponseMessage> WaitForQueuedPlaybackAsync(HttpResponseMessage accepted, string trackId, CancellationToken cancellationToken)
    {
        var origin = accepted.RequestMessage?.RequestUri ?? _baseUri;
        string? status = null;
        string? cancel = null;
        try
        {
            using var body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(cancellationToken));
            status = body.RootElement.TryGetProperty("statusUrl", out var statusUrl) ? statusUrl.GetString() : null;
            cancel = body.RootElement.TryGetProperty("cancelUrl", out var cancelUrl) ? cancelUrl.GetString() : null;
        }
        catch (JsonException)
        {
            // The Location header gives the status address too
        }

        status ??= accepted.Headers.Location?.ToString();
        var statusUri = SameHostUri(origin, status)
            ?? throw new InvalidOperationException("hifi-api queued the request without a status address on its own host");
        var cancelUri = SameHostUri(origin, cancel) ?? statusUri;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PlaybackQueueTimeout);
        var response = accepted;
        try
        {
            while (response.StatusCode == HttpStatusCode.Accepted)
            {
                _logger.LogInformation("Track {TrackId} waits in the hifi-api queue, position {Position}",
                    trackId, response.Headers.TryGetValues("X-Playback-Queue-Position", out var position) ? position.First() : "?");

                var delay = response.Headers.RetryAfter?.Delta ?? PlaybackQueuePollDelay;
                await Task.Delay(delay > MaxPlaybackQueuePollDelay ? MaxPlaybackQueuePollDelay : delay, timeout.Token);

                response.Dispose();
                response = await _httpClient.GetAsync(statusUri, timeout.Token);
            }

            return response;
        }
        catch (OperationCanceledException)
        {
            response.Dispose();
            await CancelQueuedPlaybackAsync(cancelUri);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"Track {trackId} waited more than {PlaybackQueueTimeout.TotalSeconds:0}s in the hifi-api queue");
        }
    }

    private async Task CancelQueuedPlaybackAsync(Uri cancelUri)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, cancelUri);
            using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await _httpClient.SendAsync(request, cancelTimeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not cancel the queued hifi-api request {Uri}", cancelUri);
        }
    }

    /// <summary>
    /// The address, resolved against the instance's, when it stays on the instance's host.
    /// </summary>
    private static Uri? SameHostUri(Uri origin, string? address) =>
        !string.IsNullOrEmpty(address) && Uri.TryCreate(origin, address, out var uri)
            && string.Equals(uri.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Authority, origin.Authority, StringComparison.OrdinalIgnoreCase)
            ? uri
            : null;
}
