using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Local;

/// <summary>
/// Interface for local music library management
/// </summary>
public interface ILocalLibraryService
{
    /// <summary>
    /// Checks if an external song already exists locally
    /// </summary>
    Task<string?> GetLocalPathForExternalSongAsync(string externalProvider, string externalId);

    /// <summary>
    /// Download-path resolver: our own download mapping first, then a live Subsonic library
    /// search (a different release, or a file moved into the library by an external tool).
    /// Hits the network (search3), so it is deliberately separate from the mapping-only
    /// <see cref="GetLocalPathForExternalSongAsync"/> that per-track callers use.
    /// </summary>
    Task<string?> GetOwnedLibraryPathAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Registers a downloaded song in the local library
    /// </summary>
    Task RegisterDownloadedSongAsync(Song song, string localPath, string? downloadedQuality = null);
    
    /// <summary>
    /// Gets the full mapping for an external song (includes quality info)
    /// </summary>
    Task<LocalSongMapping?> GetMappingForExternalSongAsync(string externalProvider, string externalId);

    /// <summary>
    /// Remembers that the provider has nothing better than the downloaded file at this target
    /// quality, so the track is not downloaded again for nothing, even after a restart
    /// </summary>
    Task MarkUpgradeUnavailableAsync(string externalProvider, string externalId, string targetQuality);
    
    /// <summary>
    /// Gets the mapping between external ID and local ID
    /// </summary>
    Task<string?> GetLocalIdForExternalSongAsync(string externalProvider, string externalId);

    /// <summary>
    /// Gets the mapping for a song addressed by its Subsonic library ID
    /// </summary>
    Task<LocalSongMapping?> GetMappingForLocalIdAsync(string localSubsonicId);

    /// <summary>
    /// Triggers or waits for library indexing, then resolves the local ID.
    /// </summary>
    Task<string?> WaitForLocalIdAfterScanAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for an external song being downloaded elsewhere to reach the library, without
    /// triggering a scan. Returns null if it is still missing after <paramref name="timeout"/>.
    /// </summary>
    Task<string?> WaitForLocalIdAsync(string externalProvider, string externalId, TimeSpan timeout, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Parses a song ID to determine if it is external or local
    /// </summary>
    (bool isExternal, string? provider, string? externalId) ParseSongId(string songId);
    
    /// <summary>
    /// Parses an external ID to extract the provider, type and ID
    /// Format: ext-{provider}-{type}-{id} (e.g., ext-deezer-artist-259, ext-deezer-album-96126, ext-deezer-song-12345)
    /// Also supports legacy format: ext-{provider}-{id} (assumes song type)
    /// </summary>
    (bool isExternal, string? provider, string? type, string? externalId) ParseExternalId(string id);
    
    /// <summary>
    /// Stores Subsonic authentication parameters captured from a client request.
    /// These credentials are reused for server-to-server calls (e.g., triggering library scans).
    /// Only stores credentials on the first call, subsequent calls are ignored.
    /// </summary>
    void SetSubsonicCredentials(Dictionary<string, string> parameters);
    
    /// <summary>
    /// Triggers a Subsonic library scan
    /// </summary>
    Task<bool> TriggerLibraryScanAsync(string? localPath = null);
    
    /// <summary>
    /// Gets the current scan status
    /// </summary>
    Task<ScanStatus?> GetScanStatusAsync();

    /// <summary>
    /// Finds all Navidrome playlists that contain a given song ID
    /// </summary>
    Task<List<(string PlaylistId, string PlaylistName)>> FindPlaylistsContainingSongAsync(string songId);

    /// <summary>
    /// Migrates playlist entries from an old song ID to a new song ID, preserving playlist order
    /// </summary>
    Task MigratePlaylistEntriesAsync(string oldSongId, string newSongId, List<(string PlaylistId, string PlaylistName)> affectedPlaylists);
}
