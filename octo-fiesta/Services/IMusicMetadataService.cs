using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services;

/// <summary>
/// Interface for external music metadata search service
/// (Deezer API, Spotify API, MusicBrainz, etc.)
/// </summary>
public interface IMusicMetadataService
{
    /// <summary>
    /// Searches for songs on external providers
    /// </summary>
    /// <param name="query">Search term</param>
    /// <param name="limit">Maximum number of results</param>
    /// <returns>List of found songs</returns>
    Task<List<Song>> SearchSongsAsync(string query, int limit = 20);
    
    /// <summary>
    /// Searches for albums on external providers
    /// </summary>
    Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20);
    
    /// <summary>
    /// Searches for artists on external providers
    /// </summary>
    Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20);
    
    /// <summary>
    /// Combined search (songs, albums, artists)
    /// </summary>
    Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20);
    
    /// <summary>
    /// Gets details of an external song
    /// </summary>
    Task<Song?> GetSongAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Gets details of an external album with its songs
    /// </summary>
    Task<Album?> GetAlbumAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Gets details of an external artist
    /// </summary>
    Task<Artist?> GetArtistAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Gets an artist's albums
    /// </summary>
    Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Searches for playlists on external providers
    /// </summary>
    /// <param name="query">Search term</param>
    /// <param name="limit">Maximum number of results</param>
    /// <returns>List of found playlists</returns>
    Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20);
    
    /// <summary>
    /// Gets details of an external playlist (metadata only, not tracks)
    /// </summary>
    /// <param name="externalProvider">Provider name (e.g., "deezer", "qobuz")</param>
    /// <param name="externalId">Playlist ID from the provider</param>
    /// <returns>Playlist details or null if not found</returns>
    Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId);
    
    /// <summary>
    /// Gets all tracks from an external playlist
    /// </summary>
    /// <param name="externalProvider">Provider name (e.g., "deezer", "qobuz")</param>
    /// <param name="externalId">Playlist ID from the provider</param>
    /// <returns>List of songs in the playlist</returns>
    Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId);

    /// <summary>
    /// Gets an album (with its songs) by its barcode (UPC/EAN), or null when the provider
    /// has none or does not support barcode lookups.
    /// </summary>
    Task<Album?> GetAlbumByBarcodeAsync(string barcode) => Task.FromResult<Album?>(null);

    /// <summary>
    /// Gets the playlist a link to the provider's site points to, or null when the link is not
    /// one of the provider's playlist links or the provider does not support them.
    /// </summary>
    Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link) => Task.FromResult<ExternalPlaylist?>(null);

    /// <summary>
    /// Artists the provider finds similar to an artist, or an empty list when it has none.
    /// </summary>
    Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit)
        => Task.FromResult(new List<Artist>());

    /// <summary>
    /// The provider's radio started from a song, in the provider's order, or an empty list when
    /// it has none. Some providers open it with the song itself and some do not.
    /// </summary>
    Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit)
        => Task.FromResult(new List<Song>());

    /// <summary>
    /// The provider's radio started from an artist, or an empty list when it has none.
    /// </summary>
    Task<List<Song>> GetArtistRadioAsync(string externalProvider, string externalId, int limit)
        => Task.FromResult(new List<Song>());
}
