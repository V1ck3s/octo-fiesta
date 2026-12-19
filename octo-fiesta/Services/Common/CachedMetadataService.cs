using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Common;

/// <summary>
/// Keeps the provider's answers for a while. Playing one track asks for the same track and
/// album several times, and clients reload pages as the user goes back and forth.
/// Each caller gets its own copy, so changing a result never changes the cached one.
/// </summary>
public sealed class CachedMetadataService : IMusicMetadataService
{
    // About 50 MB of serialized metadata, the oldest entries going first past it
    private const long MaxCachedBytes = 50L * 1024 * 1024;

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxCachedBytes });
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _loading = new();
    private readonly TimeSpan _duration;

    public CachedMetadataService(IMusicMetadataService inner, TimeSpan duration)
    {
        Inner = inner;
        _duration = duration;
    }

    /// <summary>The provider's own service, which tells which provider this is.</summary>
    public IMusicMetadataService Inner { get; }

    public Task<List<Song>> SearchSongsAsync(string query, int limit = 20) =>
        GetListAsync($"songs|{limit}|{query}", () => Inner.SearchSongsAsync(query, limit));

    public Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20) =>
        GetListAsync($"albums|{limit}|{query}", () => Inner.SearchAlbumsAsync(query, limit));

    public Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20) =>
        GetListAsync($"artists|{limit}|{query}", () => Inner.SearchArtistsAsync(query, limit));

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20) =>
        await GetAsync($"all|{songLimit}|{albumLimit}|{artistLimit}|{query}",
            () => Inner.SearchAllAsync(query, songLimit, albumLimit, artistLimit),
            r => r.Songs.Count + r.Albums.Count + r.Artists.Count > 0)
        ?? new SearchResult();

    public Task<Song?> GetSongAsync(string externalProvider, string externalId) =>
        GetAsync($"song|{externalProvider}|{externalId}", () => Inner.GetSongAsync(externalProvider, externalId));

    public Task<Album?> GetAlbumAsync(string externalProvider, string externalId) =>
        GetAsync($"album|{externalProvider}|{externalId}", () => Inner.GetAlbumAsync(externalProvider, externalId));

    public Task<Artist?> GetArtistAsync(string externalProvider, string externalId) =>
        GetAsync($"artist|{externalProvider}|{externalId}", () => Inner.GetArtistAsync(externalProvider, externalId));

    public Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId) =>
        GetListAsync($"artistAlbums|{externalProvider}|{externalId}", () => Inner.GetArtistAlbumsAsync(externalProvider, externalId));

    public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20) =>
        GetListAsync($"playlists|{limit}|{query}", () => Inner.SearchPlaylistsAsync(query, limit));

    public Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId) =>
        GetAsync($"playlist|{externalProvider}|{externalId}", () => Inner.GetPlaylistAsync(externalProvider, externalId));

    public Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId) =>
        GetListAsync($"playlistTracks|{externalProvider}|{externalId}", () => Inner.GetPlaylistTracksAsync(externalProvider, externalId));

    public Task<Album?> GetAlbumByBarcodeAsync(string barcode) =>
        GetAsync($"barcode|{barcode}", () => Inner.GetAlbumByBarcodeAsync(barcode));

    public Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link) => Inner.GetPlaylistByUrlAsync(link);

    public Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit) =>
        GetListAsync($"similarArtists|{limit}|{externalProvider}|{externalId}", () => Inner.GetSimilarArtistsAsync(externalProvider, externalId, limit));

    public Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit) =>
        GetListAsync($"songRadio|{limit}|{externalProvider}|{externalId}", () => Inner.GetSongRadioAsync(externalProvider, externalId, limit));

    public Task<List<Song>> GetArtistRadioAsync(string externalProvider, string externalId, int limit) =>
        GetListAsync($"artistRadio|{limit}|{externalProvider}|{externalId}", () => Inner.GetArtistRadioAsync(externalProvider, externalId, limit));

    private async Task<List<T>> GetListAsync<T>(string key, Func<Task<List<T>>> load) =>
        await GetAsync<List<T>>(key, async () => await load(), list => list.Count > 0) ?? new List<T>();

    /// <summary>
    /// Nothing and empty answers are not kept: providers give them for a passing failure too.
    /// </summary>
    private async Task<T?> GetAsync<T>(string key, Func<Task<T?>> load, Func<T, bool>? worthKeeping = null) where T : class
    {
        if (!_cache.TryGetValue(key, out byte[]? bytes))
        {
            // Requests made at the same time share one call to the provider
            var loading = _loading.GetOrAdd(key, _ => new Lazy<Task<byte[]?>>(() => LoadAsync(key, load, worthKeeping)));
            try
            {
                bytes = await loading.Value;
            }
            finally
            {
                _loading.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(key, loading));
            }
        }

        return bytes == null ? null : JsonSerializer.Deserialize<T>(bytes);
    }

    private async Task<byte[]?> LoadAsync<T>(string key, Func<Task<T?>> load, Func<T, bool>? worthKeeping) where T : class
    {
        var value = await load();
        if (value == null || worthKeeping?.Invoke(value) == false)
        {
            return null;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        _cache.Set(key, bytes, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = _duration,
            Size = bytes.Length
        });
        return bytes;
    }
}
