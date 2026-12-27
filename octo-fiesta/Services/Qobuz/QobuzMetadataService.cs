using octo_fiesta.Services.Common;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace octo_fiesta.Services.Qobuz;

/// <summary>
/// Metadata service implementation using the Qobuz API
/// Uses user authentication token instead of email/password
/// </summary>
public class QobuzMetadataService : IMusicMetadataService
{
    private readonly HttpClient _httpClient;
    private readonly SubsonicSettings _settings;
    private readonly QobuzBundleService _bundleService;
    private readonly ILogger<QobuzMetadataService> _logger;
    private readonly string? _userAuthToken;
    private readonly string? _userId;

    // Format ID downloads ask for, which caps what a track is delivered in
    private readonly int _formatId;
    
    private const string BaseUrl = "https://www.qobuz.com/api.json/0.2/";

    public QobuzMetadataService(
        IHttpClientFactory httpClientFactory, 
        IOptions<SubsonicSettings> settings,
        IOptions<QobuzSettings> qobuzSettings,
        QobuzBundleService bundleService,
        ILogger<QobuzMetadataService> logger)
    {
        _httpClient = httpClientFactory.CreateClient();
        _settings = settings.Value;
        _bundleService = bundleService;
        _logger = logger;
        
        var qobuzConfig = qobuzSettings.Value;
        _userAuthToken = qobuzConfig.UserAuthToken;
        _userId = qobuzConfig.UserId;
        _formatId = QobuzQuality.GetFormatId(qobuzConfig.Quality);
        
        // Set up default headers
        _httpClient.DefaultRequestHeaders.Add("User-Agent", 
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0");
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}track/search?query={Uri.EscapeDataString(query)}&limit={limit}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return new List<Song>();
            
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonDocument.Parse(json);
            
            var songs = new List<Song>();
            if (result.RootElement.TryGetProperty("tracks", out var tracks) &&
                tracks.TryGetProperty("items", out var items))
            {
                foreach (var track in items.EnumerateArray())
                {
                    var song = ParseQobuzTrackFull(track);
                    if (ShouldIncludeSong(song))
                    {
                        songs.Add(song);
                    }
                }
            }
            
            return _settings.ExplicitFilter == ExplicitFilter.PreferExplicit
                ? songs.OrderByDescending(song => song.IsExplicit == true).ToList()
                : songs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search songs for query: {Query}", query);
            return new List<Song>();
        }
    }

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}album/search?query={Uri.EscapeDataString(query)}&limit={limit}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return new List<Album>();
            
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonDocument.Parse(json);
            
            var albums = new List<Album>();
            if (result.RootElement.TryGetProperty("albums", out var albumsData) &&
                albumsData.TryGetProperty("items", out var items))
            {
                foreach (var album in items.EnumerateArray())
                {
                    albums.Add(ParseQobuzAlbum(album));
                }
            }
            
            return _settings.ExplicitFilter == ExplicitFilter.PreferExplicit
                ? albums.OrderByDescending(album => album.IsExplicit == true).ToList()
                : albums;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search albums for query: {Query}", query);
            return new List<Album>();
        }
    }

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}artist/search?query={Uri.EscapeDataString(query)}&limit={limit}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return new List<Artist>();
            
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonDocument.Parse(json);
            
            var artists = new List<Artist>();
            if (result.RootElement.TryGetProperty("artists", out var artistsData) &&
                artistsData.TryGetProperty("items", out var items))
            {
                foreach (var artist in items.EnumerateArray())
                {
                    artists.Add(ParseQobuzArtist(artist));
                }
            }
            
            return artists;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search artists for query: {Query}", query);
            return new List<Artist>();
        }
    }

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var songsTask = SearchSongsAsync(query, songLimit);
        var albumsTask = SearchAlbumsAsync(query, albumLimit);
        var artistsTask = SearchArtistsAsync(query, artistLimit);
        
        await Task.WhenAll(songsTask, albumsTask, artistsTask);
        
        return new SearchResult
        {
            Songs = await songsTask,
            Albums = await albumsTask,
            Artists = await artistsTask
        };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return null;
        
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}track/get?track_id={externalId}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return null;
            
            var json = await response.Content.ReadAsStringAsync();
            var track = JsonDocument.Parse(json).RootElement;
            
            if (track.TryGetProperty("error", out _)) return null;
            
            return ParseQobuzTrackFull(track);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get song {ExternalId}", externalId);
            return null;
        }
    }

    public async Task<Album?> GetAlbumByBarcodeAsync(string barcode)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}catalog/search?query={Uri.EscapeDataString(barcode.TrimStart('0'))}&type=albums&limit=25&app_id={appId}";

            var response = await GetWithAuthAsync(url);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync();
                var result = JsonDocument.Parse(json);
                if (result.RootElement.TryGetProperty("albums", out var albumsData) &&
                    albumsData.TryGetProperty("items", out var items))
                {
                    // a text search: keep only the album whose own barcode matches
                    foreach (var item in items.EnumerateArray())
                    {
                        var upc = item.TryGetProperty("upc", out var upcEl) ? upcEl.GetString() : null;
                        var id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                        if (id != null && BarcodeHelper.AreEqual(upc, barcode))
                        {
                            return await GetAlbumAsync("qobuz", id);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search album by barcode {Barcode}", barcode);
        }

        // many Qobuz album ids are the barcode itself
        foreach (var variant in BarcodeHelper.Variants(barcode))
        {
            var album = await GetAlbumAsync("qobuz", variant);
            if (album != null) return album;
        }

        return null;
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return null;
        
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}album/get?album_id={externalId}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return null;
            
            var json = await response.Content.ReadAsStringAsync();
            var albumElement = JsonDocument.Parse(json).RootElement;
            
            if (albumElement.TryGetProperty("error", out _)) return null;
            
            var album = ParseQobuzAlbum(albumElement);
            
            // Get album tracks
            if (albumElement.TryGetProperty("tracks", out var tracks) &&
                tracks.TryGetProperty("items", out var tracksData))
            {
                foreach (var track in tracksData.EnumerateArray())
                {
                    var song = ParseQobuzTrackFull(track);
                    
                    // Ensure album metadata is set (tracks in album response may not have full album object)
                    song.Album = album.Title;
                    song.AlbumId = album.Id;
                    song.AlbumArtist = album.Artist;
                    ReadReleaseMetadata(song, albumElement);
                    song.Year ??= album.Year;
                    song.Genre ??= album.Genre;
                    song.TotalTracks ??= album.SongCount;
                    song.CoverArtUrl ??= album.CoverArtUrl;
                    song.CoverArtUrlLarge ??= album.CoverArtUrlLarge;
                    
                    if (ShouldIncludeSong(song))
                    {
                        album.Songs.Add(song);
                    }
                }
            }
            
            return album;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get album {ExternalId}", externalId);
            return null;
        }
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return null;
        
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}artist/get?artist_id={externalId}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return null;
            
            var json = await response.Content.ReadAsStringAsync();
            var artist = JsonDocument.Parse(json).RootElement;
            
            if (artist.TryGetProperty("error", out _)) return null;
            
            return ParseQobuzArtist(artist);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get artist {ExternalId}", externalId);
            return null;
        }
    }

    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return new List<Album>();
        
        try
        {
            var albums = new List<Album>();
            var appId = await _bundleService.GetAppIdAsync();
            int offset = 0;
            const int limit = 500;
            
            // Qobuz requires pagination for artist albums
            while (true)
            {
                var url = $"{BaseUrl}artist/get?artist_id={externalId}&app_id={appId}&limit={limit}&offset={offset}&extra=albums";
                
                var response = await GetWithAuthAsync(url);
                if (!response.IsSuccessStatusCode) break;
                
                var json = await response.Content.ReadAsStringAsync();
                var result = JsonDocument.Parse(json);
                
                if (!result.RootElement.TryGetProperty("albums", out var albumsData) ||
                    !albumsData.TryGetProperty("items", out var items))
                {
                    break;
                }
                
                var itemsArray = items.EnumerateArray().ToList();
                if (itemsArray.Count == 0) break;
                
                foreach (var album in itemsArray)
                {
                    albums.Add(ParseQobuzAlbum(album));
                }
                
                // If we got less than the limit, we've reached the end
                if (itemsArray.Count < limit) break;
                
                offset += limit;
            }
            
            return albums;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get artist albums for {ExternalId}", externalId);
            return new List<Album>();
        }
    }

    public async Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "qobuz") return new List<Artist>();

        var items = await GetItemsAsync($"artist/getSimilarArtists?artist_id={externalId}&limit={limit}", "artists");
        return items.Select(ParseQobuzArtist).Take(limit).ToList();
    }

    public async Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "qobuz") return new List<Song>();

        var items = await GetItemsAsync($"radio/track?track_id={externalId}", "tracks");
        return items.Select(ParseQobuzTrack).Where(ShouldIncludeSong).Take(limit).ToList();
    }

    public async Task<List<Song>> GetArtistRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "qobuz") return new List<Song>();

        var items = await GetItemsAsync($"radio/artist?artist_id={externalId}", "tracks");
        return items.Select(ParseQobuzTrack).Where(ShouldIncludeSong).Take(limit).ToList();
    }

    /// <summary>
    /// The items of the page an API path answers under the given name, or none when it fails.
    /// </summary>
    private async Task<List<JsonElement>> GetItemsAsync(string path, string name)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            using var response = await GetWithAuthAsync($"{BaseUrl}{path}&app_id={appId}");
            if (!response.IsSuccessStatusCode) return new List<JsonElement>();

            var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            return root.TryGetProperty(name, out var page) && page.TryGetProperty("items", out var items)
                   && items.ValueKind == JsonValueKind.Array
                ? items.EnumerateArray().ToList()
                : new List<JsonElement>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Qobuz {Path} failed", path);
            return new List<JsonElement>();
        }
    }

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
    {
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}playlist/search?query={Uri.EscapeDataString(query)}&limit={limit}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return new List<ExternalPlaylist>();
            
            var json = await response.Content.ReadAsStringAsync();
            var result = JsonDocument.Parse(json);
            
            var playlists = new List<ExternalPlaylist>();
            if (result.RootElement.TryGetProperty("playlists", out var playlistsData) &&
                playlistsData.TryGetProperty("items", out var items))
            {
                foreach (var playlist in items.EnumerateArray())
                {
                    playlists.Add(ParseQobuzPlaylist(playlist));
                }
            }
            
            return playlists;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search playlists for query: {Query}", query);
            return new List<ExternalPlaylist>();
        }
    }
    
    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return null;
        
        try
        {
            var appId = await _bundleService.GetAppIdAsync();
            var url = $"{BaseUrl}playlist/get?playlist_id={externalId}&app_id={appId}";
            
            var response = await GetWithAuthAsync(url);
            if (!response.IsSuccessStatusCode) return null;
            
            var json = await response.Content.ReadAsStringAsync();
            var playlistElement = JsonDocument.Parse(json).RootElement;
            
            if (playlistElement.TryGetProperty("error", out _)) return null;
            
            return ParseQobuzPlaylist(playlistElement);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get playlist {ExternalId}", externalId);
            return null;
        }
    }
    
    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "qobuz") return new List<Song>();
        
        try
        {
            var songs = new List<Song>();
            var appId = await _bundleService.GetAppIdAsync();
            var playlistName = "Unknown Playlist";
            int trackIndex = 1;
            int offset = 0;
            const int limit = 500;
            
            // Qobuz returns only 50 playlist tracks per response, so pagination is required
            while (true)
            {
                var url = $"{BaseUrl}playlist/get?playlist_id={externalId}&app_id={appId}&extra=tracks&limit={limit}&offset={offset}";
                
                var response = await GetWithAuthAsync(url);
                if (!response.IsSuccessStatusCode) break;
                
                var json = await response.Content.ReadAsStringAsync();
                var playlistElement = JsonDocument.Parse(json).RootElement;
                
                if (playlistElement.TryGetProperty("error", out _)) break;
                
                // Get playlist name for album field
                if (offset == 0 && playlistElement.TryGetProperty("name", out var nameEl))
                {
                    playlistName = nameEl.GetString() ?? playlistName;
                }
                
                if (!playlistElement.TryGetProperty("tracks", out var tracks) ||
                    !tracks.TryGetProperty("items", out var tracksData))
                {
                    break;
                }
                
                var itemsArray = tracksData.EnumerateArray().ToList();
                if (itemsArray.Count == 0) break;
                
                foreach (var track in itemsArray)
                {
                    // For playlists, use the track's own artist (not a single album artist)
                    var song = ParseQobuzTrackFull(track);
                    
                    // Override album name to be the playlist name
                    song.Album = playlistName;
                    song.Track = trackIndex;
                    
                    if (ShouldIncludeSong(song))
                    {
                        songs.Add(song);
                    }
                    trackIndex++;
                }
                
                // If we got less than the limit, we've reached the end
                if (itemsArray.Count < limit) break;
                
                offset += limit;
            }
            
            return songs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get playlist tracks for {ExternalId}", externalId);
            return new List<Song>();
        }
    }
    
    private ExternalPlaylist ParseQobuzPlaylist(JsonElement playlist)
    {
        var externalId = GetIdAsString(playlist.GetProperty("id"));
        
        // Get curator/creator name
        string? curatorName = null;
        if (playlist.TryGetProperty("owner", out var owner) &&
            owner.TryGetProperty("name", out var ownerName))
        {
            curatorName = ownerName.GetString();
        }
        
        // Get creation date
        DateTime? createdDate = null;
        if (playlist.TryGetProperty("created_at", out var createdAtEl))
        {
            var timestamp = createdAtEl.GetInt64();
            createdDate = DateTimeOffset.FromUnixTimeSeconds(timestamp).DateTime;
        }
        
        // Get cover URL from images
        string? coverUrl = null;
        if (playlist.TryGetProperty("images300", out var images300))
        {
            var imagesArray = images300.EnumerateArray().ToList();
            if (imagesArray.Count > 0)
            {
                coverUrl = imagesArray[0].GetString();
            }
        }
        else if (playlist.TryGetProperty("image_rectangle", out var imageRect))
        {
            var imagesArray = imageRect.EnumerateArray().ToList();
            if (imagesArray.Count > 0)
            {
                coverUrl = imagesArray[0].GetString();
            }
        }
        
        return new ExternalPlaylist
        {
            Id = Common.PlaylistIdHelper.CreatePlaylistId("qobuz", externalId),
            Name = playlist.TryGetProperty("name", out var name)
                ? name.GetString() ?? ""
                : "",
            Description = playlist.TryGetProperty("description", out var desc)
                ? desc.GetString()
                : null,
            CuratorName = curatorName,
            Provider = "qobuz",
            ExternalId = externalId,
            TrackCount = playlist.TryGetProperty("tracks_count", out var tracksCount)
                ? tracksCount.GetInt32()
                : 0,
            Duration = playlist.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : 0,
            CoverUrl = coverUrl,
            CreatedDate = createdDate
        };
    }

    /// <summary>
    /// Safely gets an ID value as a string, handling both number and string types from JSON
    /// </summary>
    private string GetIdAsString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt64().ToString(),
            JsonValueKind.String => element.GetString() ?? "",
            _ => ""
        };
    }

    /// <summary>
    /// Makes an HTTP GET request with Qobuz authentication headers
    /// </summary>
    private async Task<HttpResponseMessage> GetWithAuthAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        
        var appId = await _bundleService.GetAppIdAsync();
        request.Headers.Add("X-App-Id", appId);
        
        if (!string.IsNullOrEmpty(_userAuthToken))
        {
            request.Headers.Add("X-User-Auth-Token", _userAuthToken);
        }
        
        return await _httpClient.SendAsync(request);
    }

    private Song ParseQobuzTrack(JsonElement track)
    {
        var externalId = GetIdAsString(track.GetProperty("id"));
        
        var title = track.GetProperty("title").GetString() ?? "";
        
        // Add version to title if present (e.g., "Remastered", "Live")
        if (track.TryGetProperty("version", out var version))
        {
            var versionStr = version.GetString();
            if (!string.IsNullOrEmpty(versionStr))
            {
                title = $"{title} ({versionStr})";
            }
        }
        
        // For classical music, prepend work name
        if (track.TryGetProperty("work", out var work))
        {
            var workStr = work.GetString();
            if (!string.IsNullOrEmpty(workStr))
            {
                title = $"{workStr}: {title}";
            }
        }
        
        // Radios credit the track's artists in a list instead of a performer
        JsonElement? performer = track.TryGetProperty("performer", out var performerEl)
            ? performerEl
            : track.TryGetProperty("artists", out var artistList) && artistList.ValueKind == JsonValueKind.Array
              && artistList.GetArrayLength() > 0
                ? artistList[0]
                : null;

        var performerName = ReadArtistName(performer) ?? "";
        var performerRawId = performer is { } performerForId ? GetIdAsString(performerForId.GetProperty("id")) : null;
        var performerArtistId = performerRawId != null ? $"ext-qobuz-artist-{performerRawId}" : null;

        var albumTitle = track.TryGetProperty("album", out var album)
            ? album.GetProperty("title").GetString() ?? ""
            : "";
        
        var albumId = track.TryGetProperty("album", out var albumForId)
            ? $"ext-qobuz-album-{GetIdAsString(albumForId.GetProperty("id"))}"
            : null;
        
        // Get album artist
        var albumArtist = track.TryGetProperty("album", out var albumForArtist) &&
                          albumForArtist.TryGetProperty("artist", out var albumArtistEl)
            ? ReadArtistName(albumArtistEl)
            : performerName;
        
        return new Song
        {
            Title = title,
            Artist = performerName,
            Artists = !string.IsNullOrEmpty(performerName)
                ? new List<Artist> { new Artist { Id = performerArtistId ?? "", Name = performerName, IsLocal = false, ExternalProvider = "qobuz", ExternalId = performerRawId } }
                : new List<Artist>(),
            ArtistId = performerArtistId,
            Album = albumTitle,
            AlbumId = albumId,
            AlbumArtist = albumArtist,
            Duration = track.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : null,
            Track = track.TryGetProperty("track_number", out var trackNum)
                ? trackNum.GetInt32()
                : track.TryGetProperty("physical_support", out var support) && support.TryGetProperty("track_number", out var supportTrack)
                    ? supportTrack.GetInt32()
                    : null,
            DiscNumber = track.TryGetProperty("media_number", out var mediaNum)
                ? mediaNum.GetInt32()
                : track.TryGetProperty("physical_support", out var supportDisc) && supportDisc.TryGetProperty("media_number", out var supportMedia)
                    ? supportMedia.GetInt32()
                    : null,
            CoverArtUrl = GetCoverArtUrl(track),
            IsLocal = false,
            ExternalProvider = "qobuz",
            IsExplicit = ReadParentalWarning(track),
            ExternalId = externalId,
            Isrc = track.TryGetProperty("isrc", out var isrc) && isrc.ValueKind == JsonValueKind.String ? isrc.GetString() : null,
            ExpectedFormat = QobuzQuality.ExpectedFormat(_formatId,
                GetMaximum(track, "maximum_bit_depth") is { } depth ? (int)depth : null,
                GetMaximum(track, "maximum_sampling_rate"))
        };
    }

    /// <summary>
    /// A track's maximum resolution field, taken from its album when the track lacks it.
    /// </summary>
    private static double? GetMaximum(JsonElement track, string property)
    {
        if (track.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number)
        {
            return value.GetDouble();
        }
        if (track.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object
            && album.TryGetProperty(property, out var albumValue) && albumValue.ValueKind == JsonValueKind.Number)
        {
            return albumValue.GetDouble();
        }
        return null;
    }

    private Song ParseQobuzTrackFull(JsonElement track)
    {
        var song = ParseQobuzTrack(track);
        
        // Add additional metadata for full track
        if (track.TryGetProperty("composer", out var composer) &&
            composer.ValueKind == JsonValueKind.Object &&
            composer.TryGetProperty("name", out var composerName))
        {
            song.Contributors = new List<string> { composerName.GetString() ?? "" };
        }
        
        if (track.TryGetProperty("isrc", out var isrc))
        {
            song.Isrc = isrc.GetString();
        }
        
        if (track.TryGetProperty("copyright", out var copyright))
        {
            song.Copyright = FormatCopyright(copyright.GetString() ?? "");
        }
        
        // Get release date from album
        if (track.TryGetProperty("album", out var album))
        {
            if (album.TryGetProperty("release_date_original", out var releaseDate))
            {
                var dateStr = releaseDate.GetString();
                song.ReleaseDate = dateStr;
                
                if (!string.IsNullOrEmpty(dateStr) && dateStr.Length >= 4)
                {
                    if (int.TryParse(dateStr.Substring(0, 4), out var year))
                    {
                        song.Year = year;
                    }
                }
            }
            
            if (album.TryGetProperty("tracks_count", out var tracksCount) &&
                tracksCount.ValueKind == JsonValueKind.Number)
            {
                song.TotalTracks = tracksCount.GetInt32();
            }
            
            if (album.TryGetProperty("genres_list", out var genres))
            {
                song.Genre = FormatGenres(genres);
            }
            
            ReadReleaseMetadata(song, album);

            // Get large cover art
            song.CoverArtUrlLarge = GetLargeCoverArtUrl(album);
        }
        
        return song;
    }

    private static bool? ReadParentalWarning(JsonElement element)
    {
        if (!element.TryGetProperty("parental_warning", out var warning)) return null;
        return warning.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when warning.TryGetInt32(out var value) && value == 1 => true,
            JsonValueKind.Number when warning.TryGetInt32(out var value) && value == 0 => false,
            _ => null
        };
    }

    private void ReadReleaseMetadata(Song song, JsonElement album)
    {
        if (album.TryGetProperty("upc", out var upc) && upc.ValueKind == JsonValueKind.String)
            song.Barcode = upc.GetString();
        if (album.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.Object &&
            label.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            song.Label = name.GetString();
        if (string.IsNullOrEmpty(song.Copyright) && album.TryGetProperty("copyright", out var copyright) &&
            copyright.ValueKind == JsonValueKind.String)
            song.Copyright = FormatCopyright(copyright.GetString() ?? "");
    }

    private Album ParseQobuzAlbum(JsonElement album)
    {
        var externalId = GetIdAsString(album.GetProperty("id"));
        
        var title = album.GetProperty("title").GetString() ?? "";
        
        // Add version to title if present
        if (album.TryGetProperty("version", out var version))
        {
            var versionStr = version.GetString();
            if (!string.IsNullOrEmpty(versionStr))
            {
                title = $"{title} ({versionStr})";
            }
        }
        
        var artistName = album.TryGetProperty("artist", out var artist)
            ? ReadArtistName(artist) ?? ""
            : "";
        
        int? year = null;
        if (album.TryGetProperty("release_date_original", out var releaseDate))
        {
            var dateStr = releaseDate.GetString();
            if (!string.IsNullOrEmpty(dateStr) && dateStr.Length >= 4)
            {
                if (int.TryParse(dateStr.Substring(0, 4), out var y))
                {
                    year = y;
                }
            }
        }
        
        return new Album
        {
            Id = $"ext-qobuz-album-{externalId}",
            IsExplicit = ReadParentalWarning(album),
            Title = title,
            Artist = artistName,
            ArtistId = album.TryGetProperty("artist", out var artistForId)
                ? $"ext-qobuz-artist-{GetIdAsString(artistForId.GetProperty("id"))}"
                : null,
            Year = year,
            SongCount = album.TryGetProperty("tracks_count", out var tracksCount)
                ? tracksCount.GetInt32()
                : null,
            CoverArtUrl = GetCoverArtUrl(album),
            CoverArtUrlLarge = GetLargeCoverArtUrl(album),
            Genre = album.TryGetProperty("genres_list", out var genres)
                ? FormatGenres(genres)
                : null,
            IsLocal = false,
            ExternalProvider = "qobuz",
            ExternalId = externalId
        };
    }

    // Qobuz can pad artist names with spaces, which prevents matching local library entries.
    private static string? ReadArtistName(JsonElement? artist) => artist?.GetProperty("name").GetString()?.Trim();

    private Artist ParseQobuzArtist(JsonElement artist)
    {
        var externalId = GetIdAsString(artist.GetProperty("id"));
        
        return new Artist
        {
            Id = $"ext-qobuz-artist-{externalId}",
            Name = ReadArtistName(artist) ?? "",
            ImageUrl = GetArtistImageUrl(artist),
            AlbumCount = artist.TryGetProperty("albums_count", out var albumsCount)
                ? albumsCount.GetInt32()
                : null,
            IsLocal = false,
            ExternalProvider = "qobuz",
            ExternalId = externalId
        };
    }

    /// <summary>
    /// Extracts cover art URL from track or album element
    /// </summary>
    private string? GetCoverArtUrl(JsonElement element)
    {
        // For tracks, get album image
        if (element.TryGetProperty("album", out var album))
        {
            element = album;
        }
        
        if (element.TryGetProperty("image", out var image) &&
            image.ValueKind == JsonValueKind.Object)
        {
            // Prefer large (600x600), fallback to thumbnail, then small
            if (image.TryGetProperty("large", out var large))
            {
                return large.GetString();
            }
            if (image.TryGetProperty("thumbnail", out var thumbnail))
            {
                return thumbnail.GetString();
            }
            if (image.TryGetProperty("small", out var small))
            {
                return small.GetString();
            }
        }
        
        return null;
    }

    /// <summary>
    /// Gets large cover art URL (600x600 or original)
    /// </summary>
    private string? GetLargeCoverArtUrl(JsonElement album)
    {
        if (album.TryGetProperty("image", out var image) &&
            image.ValueKind == JsonValueKind.Object &&
            image.TryGetProperty("large", out var large))
        {
            var url = large.GetString();
            // Replace _600.jpg with _org.jpg for original quality
            return url?.Replace("_600.jpg", "_org.jpg");
        }
        
        return null;
    }

    /// <summary>
    /// Gets artist image URL
    /// </summary>
    private string? GetArtistImageUrl(JsonElement artist)
    {
        if (artist.TryGetProperty("image", out var image) &&
            image.ValueKind == JsonValueKind.Object &&
            image.TryGetProperty("large", out var large))
        {
            return large.GetString();
        }
        
        return null;
    }

    /// <summary>
    /// Formats Qobuz genre list into a readable string
    /// Example: ["Pop/Rock", "Pop/Rock→Rock"] becomes "Pop, Rock"
    /// </summary>
    private string FormatGenres(JsonElement genresList)
    {
        var genres = new List<string>();
        
        foreach (var genre in genresList.EnumerateArray())
        {
            var genreStr = genre.GetString();
            if (!string.IsNullOrEmpty(genreStr))
            {
                // Extract individual genres from paths like "Pop/Rock→Rock→Alternative"
                var parts = genreStr.Split(new[] { '/', '→' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    var trimmed = part.Trim();
                    if (!genres.Contains(trimmed))
                    {
                        genres.Add(trimmed);
                    }
                }
            }
        }
        
        return string.Join(", ", genres);
    }

    /// <summary>
    /// Formats copyright string
    /// Replaces (P) with ℗ and (C) with ©
    /// </summary>
    private string FormatCopyright(string copyright)
    {
        return copyright
            .Replace("(P)", "℗")
            .Replace("(C)", "©");
    }

    // Unknown advisory remains visible in every mode; absence is not evidence of clean content.
    private bool ShouldIncludeSong(Song song) => _settings.ExplicitFilter switch
    {
        ExplicitFilter.ExplicitOnly => song.IsExplicit != false,
        ExplicitFilter.CleanOnly => song.IsExplicit != true,
        _ => true
    };
}
