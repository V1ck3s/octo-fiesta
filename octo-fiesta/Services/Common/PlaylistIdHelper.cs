namespace octo_fiesta.Services.Common;

/// <summary>
/// Helper class for handling external playlist IDs.
/// Playlist IDs use the format "ext-{provider}-playlist-{externalId}",
/// e.g. "ext-deezer-playlist-123456". The legacy format "pl-{provider}-{externalId}"
/// is still accepted, so IDs already cached by clients keep working.
///
/// The "ext-" prefix matters: clients that support the octoFiesta OpenSubsonic
/// extension recognise external items by it, and drop or misplace search results
/// that do not carry it.
/// </summary>
public static class PlaylistIdHelper
{
    private const string LegacyPrefix = "pl-";
    private const string ExternalPrefix = "ext-";
    private const string PlaylistType = "playlist";

    // Known external providers for playlists
    private static readonly string[] KnownProviders = { "deezer", "qobuz", "tidal", "yandex", "applemusic", "youtubemusic", "netease" };

    /// <summary>
    /// Checks if an ID represents an external playlist, in the current
    /// ("ext-{provider}-playlist-{externalId}") or legacy ("pl-{provider}-{externalId}") format.
    /// </summary>
    public static bool IsExternalPlaylist(string? id) => TryParse(id, out _, out _);

    /// <summary>
    /// Parses a playlist ID to extract provider and external ID.
    /// </summary>
    /// <param name="id">The playlist ID, in the current or legacy format</param>
    /// <returns>A tuple containing (provider, externalId)</returns>
    /// <exception cref="ArgumentException">Thrown if the ID format is invalid</exception>
    public static (string provider, string externalId) ParsePlaylistId(string id)
    {
        if (!TryParse(id, out var provider, out var externalId))
        {
            throw new ArgumentException(
                $"Invalid playlist ID format. Expected 'ext-{{provider}}-playlist-{{externalId}}' or 'pl-{{provider}}-{{externalId}}', got '{id}'",
                nameof(id));
        }

        return (provider, externalId);
    }

    /// <summary>
    /// Creates a playlist ID from provider and external ID.
    /// </summary>
    /// <param name="provider">The provider name (e.g., "deezer", "qobuz")</param>
    /// <param name="externalId">The external ID from the provider</param>
    /// <returns>A playlist ID in format "ext-{provider}-playlist-{externalId}"</returns>
    public static string CreatePlaylistId(string provider, string externalId)
    {
        if (string.IsNullOrEmpty(provider))
        {
            throw new ArgumentException("Provider cannot be null or empty", nameof(provider));
        }

        if (string.IsNullOrEmpty(externalId))
        {
            throw new ArgumentException("External ID cannot be null or empty", nameof(externalId));
        }

        return $"{ExternalPrefix}{provider.ToLowerInvariant()}-{PlaylistType}-{externalId}";
    }

    private static bool TryParse(string? id, out string provider, out string externalId)
    {
        provider = "";
        externalId = "";
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        foreach (var known in KnownProviders)
        {
            var current = $"{ExternalPrefix}{known}-{PlaylistType}-";
            var legacy = $"{LegacyPrefix}{known}-";
            var prefix = id.StartsWith(current, StringComparison.OrdinalIgnoreCase) ? current
                : id.StartsWith(legacy, StringComparison.OrdinalIgnoreCase) ? legacy
                : null;
            if (prefix == null)
            {
                continue;
            }

            externalId = id.Substring(prefix.Length);
            if (externalId.Length == 0)
            {
                return false;
            }

            provider = known;
            return true;
        }

        return false;
    }
}
