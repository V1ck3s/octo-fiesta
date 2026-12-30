using octo_fiesta.Services.Common;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace octo_fiesta.Services.Deezer;

/// <summary>
/// Metadata service implementation using the Deezer API (free, no key required)
/// </summary>
public class DeezerMetadataService : IMusicMetadataService
{
    private readonly HttpClient _httpClient;
    private readonly SubsonicSettings _settings;
    private const string BaseUrl = "https://api.deezer.com";
    private const string GatewayUrl = "https://www.deezer.com/ajax/gw-light.php";
    private const string CoverCdn = "https://cdn-images.dzcdn.net/images/cover";

    private readonly string? _quality;
    private readonly DeezerAccount? _account;

    public DeezerMetadataService(IHttpClientFactory httpClientFactory, IOptions<SubsonicSettings> settings,
        IOptions<DeezerSettings>? deezerSettings = null, DeezerAccount? account = null)
    {
        _httpClient = httpClientFactory.CreateClient();
        _settings = settings.Value;
        _quality = deezerSettings?.Value.Quality;
        _account = account;
    }

    // What downloads are expected to deliver, announced for tracks not downloaded yet
    private AudioFormat ExpectedFormat => GetExpectedFormat(_quality, _account?.BestFormat);

    /// <summary>
    /// Deezer serves FLAC at CD quality, the MP3 formats when asked for them (the same choice
    /// the download service makes), and never more than the account can stream.
    /// </summary>
    internal static AudioFormat GetExpectedFormat(string? quality, AudioFormat? accountBest = null)
    {
        var configured = quality?.ToUpperInvariant() switch
        {
            "MP3_320" => AudioFormat.Mp3_320,
            "MP3_128" => AudioFormat.Mp3_128,
            _ => AudioFormat.Flac()
        };
        return accountBest != null && accountBest.BitRate < configured.BitRate ? accountBest : configured;
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
    {
        try
        {
            var url = $"{BaseUrl}/search/track?q={Uri.EscapeDataString(query)}&limit={limit}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return new List<Song>();
            var result = JsonDocument.Parse(json);
            
            var songs = new List<Song>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var track in data.EnumerateArray())
                {
                    var song = ParseDeezerTrack(track);
                    if (ShouldIncludeSong(song))
                    {
                        songs.Add(song);
                    }
                }
            }
            
            return songs;
        }
        catch
        {
            return new List<Song>();
        }
    }

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
    {
        try
        {
            var url = $"{BaseUrl}/search/album?q={Uri.EscapeDataString(query)}&limit={limit}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return new List<Album>();
            var result = JsonDocument.Parse(json);
            
            var albums = new List<Album>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var album in data.EnumerateArray())
                {
                    albums.Add(ParseDeezerAlbum(album));
                }
            }
            
            return albums;
        }
        catch
        {
            return new List<Album>();
        }
    }

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
    {
        try
        {
            var url = $"{BaseUrl}/search/artist?q={Uri.EscapeDataString(query)}&limit={limit}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return new List<Artist>();
            var result = JsonDocument.Parse(json);
            
            var artists = new List<Artist>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var artist in data.EnumerateArray())
                {
                    artists.Add(ParseDeezerArtist(artist));
                }
            }
            
            return artists;
        }
        catch
        {
            return new List<Artist>();
        }
    }

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        // Execute searches in parallel
        var songsTask = SearchSongsAsync(query, songLimit);
        var albumsTask = SearchAlbumsAsync(query, albumLimit);
        var artistsTask = SearchArtistsAsync(query, artistLimit);

        await Task.WhenAll(songsTask, albumsTask, artistsTask);

        var songs = await songsTask;
        var albums = await albumsTask;
        var artists = await artistsTask;

        // /search/album ranks by popularity — recent releases get pushed past the limit.
        // For exact artist matches, pull the full discography so latest albums surface.
        var matchedArtist = artists.FirstOrDefault(a =>
            string.Equals(a.Name, query, StringComparison.OrdinalIgnoreCase));
        if (matchedArtist != null && !string.IsNullOrEmpty(matchedArtist.ExternalId))
        {
            var discography = await GetArtistAlbumsAsync("deezer", matchedArtist.ExternalId);
            foreach (var a in discography)
            {
                if (string.IsNullOrEmpty(a.Artist)) a.Artist = matchedArtist.Name;
                if (string.IsNullOrEmpty(a.ArtistId)) a.ArtistId = matchedArtist.Id;
            }

            var seen = new HashSet<string>(albums.Select(a => a.ExternalId ?? a.Id));
            foreach (var a in discography)
            {
                if (seen.Add(a.ExternalId ?? a.Id)) albums.Add(a);
            }
        }

        return new SearchResult { Songs = songs, Albums = albums, Artists = artists };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return null;
        
        var url = $"{BaseUrl}/track/{externalId}";
        var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
        if (json == null) return null;

        var track = JsonDocument.Parse(json).RootElement;
        
        if (track.TryGetProperty("error", out _)) return null;
        
        // For an individual track, get full metadata
        var song = ParseDeezerTrackFull(track);
        
        // Get additional info from album (genre, total track count, label, copyright)
        if (track.TryGetProperty("album", out var albumRef) &&
            albumRef.TryGetProperty("id", out var albumIdEl))
        {
            var albumId = albumIdEl.GetInt64().ToString();
            try
            {
                var albumUrl = $"{BaseUrl}/album/{albumId}";
                var albumJson = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, albumUrl);
                if (albumJson != null)
                {
                    var albumData = JsonDocument.Parse(albumJson).RootElement;
                    
                    // Genre
                    if (albumData.TryGetProperty("genres", out var genres) && 
                        genres.TryGetProperty("data", out var genresData) &&
                        genresData.GetArrayLength() > 0 &&
                        genresData[0].TryGetProperty("name", out var genreName))
                    {
                        song.Genre = genreName.GetString();
                    }
                    
                    // Total track count
                    if (albumData.TryGetProperty("nb_tracks", out var nbTracks))
                    {
                        song.TotalTracks = nbTracks.GetInt32();
                    }
                    
                    // Label
                    if (albumData.TryGetProperty("label", out var label))
                    {
                        song.Label = label.GetString();
                    }
                    
                    if (albumData.TryGetProperty("record_type", out var recordType) &&
                        recordType.ValueKind == JsonValueKind.String)
                    {
                        song.ReleaseType = recordType.GetString();
                    }

                    // Cover art XL if not already set
                    if (string.IsNullOrEmpty(song.CoverArtUrlLarge))
                    {
                        if (albumData.TryGetProperty("cover_xl", out var coverXl))
                        {
                            song.CoverArtUrlLarge = coverXl.GetString();
                        }
                        else if (albumData.TryGetProperty("cover_big", out var coverBig))
                        {
                            song.CoverArtUrlLarge = coverBig.GetString();
                        }
                    }
                }
            }
            catch
            {
                // If we can't get the album, continue with track info only
            }
        }
        
        return song;
    }

    // www.deezer.com/fr/playlist/908622995, the language part being optional
    private static readonly Regex PlaylistPath = new(@"^/(?:[a-z]{2}(?:-[a-z]{2})?/)?playlist/(\d+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link)
    {
        // The app shares link.deezer.com/s/... links, which redirect to the playlist page
        if (link.Host.Equals("link.deezer.com", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var response = await _httpClient.GetAsync(link, HttpCompletionOption.ResponseHeadersRead);
                link = response.RequestMessage?.RequestUri ?? link;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        if (!link.Host.Equals("deezer.com", StringComparison.OrdinalIgnoreCase)
            && !link.Host.Equals("www.deezer.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = PlaylistPath.Match(link.AbsolutePath);
        return match.Success ? await GetPlaylistAsync("deezer", match.Groups[1].Value) : null;
    }

    public async Task<Album?> GetAlbumByBarcodeAsync(string barcode)
    {
        // Deezer resolves "upc:<code>" to the album carrying that barcode
        foreach (var variant in BarcodeHelper.Variants(barcode))
        {
            var album = await GetAlbumAsync("deezer", $"upc:{variant}");
            if (album != null) return album;
        }

        return null;
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return null;
        
        var url = $"{BaseUrl}/album/{externalId}";
        var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
        if (json == null) return null;

        var albumElement = JsonDocument.Parse(json).RootElement;
        
        if (albumElement.TryGetProperty("error", out _)) return null;
        
        var album = ParseDeezerAlbum(albumElement);
        var barcode = albumElement.TryGetProperty("upc", out var upcEl) ? upcEl.GetString() : null;

        // Deezer /album/{id} embeds only the first 25 tracks in tracks.data.
        // Use the tracklist endpoint and follow pagination to load all tracks.
        if (albumElement.TryGetProperty("tracklist", out var tracklistEl))
        {
            var tracklistUrl = tracklistEl.GetString();
            if (!string.IsNullOrWhiteSpace(tracklistUrl))
            {
                var nextPageUrl = $"{tracklistUrl}?limit=1000";
                int trackIndex = 1;

                while (!string.IsNullOrWhiteSpace(nextPageUrl))
                {
                    var tracklistJson = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, nextPageUrl);
                    if (tracklistJson == null) break;

                    var tracklistElement = JsonDocument.Parse(tracklistJson).RootElement;

                    if (!tracklistElement.TryGetProperty("data", out var pageTracks)) break;

                    foreach (var track in pageTracks.EnumerateArray())
                    {
                        // Pass the album artist to ensure proper folder organization
                        var song = ParseDeezerTrack(track, trackIndex, album.Artist);

                        // Ensure album metadata is set (tracks in album response may not have full album object)
                        song.Album = album.Title;
                        song.AlbumId = album.Id;
                        song.AlbumArtist = album.Artist;
                        song.Year ??= album.Year;
                        song.Genre ??= album.Genre;
                        song.ReleaseType ??= album.ReleaseType;
                        song.TotalTracks ??= album.SongCount;
                        song.CoverArtUrl ??= album.CoverArtUrl;
                        song.CoverArtUrlLarge ??= album.CoverArtUrlLarge;
                        song.Barcode ??= barcode;

                        if (ShouldIncludeSong(song))
                        {
                            album.Songs.Add(song);
                        }
                        trackIndex++;
                    }

                    nextPageUrl = tracklistElement.TryGetProperty("next", out var nextEl)
                        ? nextEl.GetString()
                        : null;
                }

                return album;
            }
        }

        // Fallback for unexpected responses without a tracklist URL.
        // Get album songs
        if (albumElement.TryGetProperty("tracks", out var tracks) &&
            tracks.TryGetProperty("data", out var tracksData))
        {
            int trackIndex = 1;
            foreach (var track in tracksData.EnumerateArray())
            {
                // Pass the album artist to ensure proper folder organization
                var song = ParseDeezerTrack(track, trackIndex, album.Artist);

                // Ensure album metadata is set (tracks in album response may not have full album object)
                song.Album = album.Title;
                song.AlbumId = album.Id;
                song.AlbumArtist = album.Artist;
                song.Year ??= album.Year;
                song.Genre ??= album.Genre;
                song.ReleaseType ??= album.ReleaseType;
                song.TotalTracks ??= album.SongCount;
                song.CoverArtUrl ??= album.CoverArtUrl;
                song.CoverArtUrlLarge ??= album.CoverArtUrlLarge;

                if (ShouldIncludeSong(song))
                {
                    album.Songs.Add(song);
                }
                trackIndex++;
            }
        }

        return album;
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return null;
        
        var url = $"{BaseUrl}/artist/{externalId}";
        var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
        if (json == null) return null;

        var artist = JsonDocument.Parse(json).RootElement;
        
        if (artist.TryGetProperty("error", out _)) return null;
        
        return ParseDeezerArtist(artist);
    }

    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return new List<Album>();

        // Deezer returns 25 albums per page by default: ask for more and follow "next"
        // so big discographies are complete.
        var albums = new List<Album>();
        string? url = $"{BaseUrl}/artist/{externalId}/albums?limit=500";
        for (var page = 0; page < 10 && !string.IsNullOrWhiteSpace(url); page++)
        {
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) break;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var album in data.EnumerateArray())
                {
                    albums.Add(ParseDeezerAlbum(album));
                }
            }
            url = doc.RootElement.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
        }

        return albums;
    }

    public async Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "deezer") return new List<Artist>();

        var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, $"{BaseUrl}/artist/{externalId}/related?limit={limit}");
        if (json == null) return new List<Artist>();

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Select(ParseDeezerArtist).Take(limit).ToList()
            : new List<Artist>();
    }

    /// <summary>
    /// The track mix the Deezer app offers on a track. Only its private API serves it, which
    /// answers a visitor without an account.
    /// </summary>
    public async Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "deezer") return new List<Song>();

        try
        {
            using var session = new HttpRequestMessage(HttpMethod.Get,
                $"{GatewayUrl}?method=deezer.getUserData&input=3&api_version=1.0&api_token=");
            using var sessionResponse = await _httpClient.SendAsync(session);
            using var user = JsonDocument.Parse(await sessionResponse.Content.ReadAsStringAsync());
            var token = user.RootElement.GetProperty("results").GetProperty("checkForm").GetString();
            var sid = sessionResponse.Headers.TryGetValues("Set-Cookie", out var cookies)
                ? cookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith("sid=", StringComparison.Ordinal))
                : null;

            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{GatewayUrl}?method=song.getSearchTrackMix&input=3&api_version=1.0&api_token={token}")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { sng_id = externalId, start_with_input_track = "false" }))
            };
            if (sid != null)
            {
                request.Headers.Add("Cookie", sid);
            }

            using var response = await _httpClient.SendAsync(request);
            using var mix = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!mix.RootElement.TryGetProperty("results", out var results)
                || !results.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return new List<Song>();
            }

            return data.EnumerateArray()
                .Select(ParseGatewayTrack)
                .Where(ShouldIncludeSong)
                .Take(limit)
                .ToList();
        }
        catch (Exception)
        {
            return new List<Song>();
        }
    }

    public async Task<List<Song>> GetArtistRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != "deezer") return new List<Song>();

        var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, $"{BaseUrl}/artist/{externalId}/radio?limit={limit}");
        if (json == null) return new List<Song>();

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Select(t => ParseDeezerTrack(t)).Where(ShouldIncludeSong).Take(limit).ToList()
            : new List<Song>();
    }

    /// <summary>
    /// A track as the private API gives it, with upper case fields and numbers as strings.
    /// </summary>
    private Song ParseGatewayTrack(JsonElement track)
    {
        string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int? Number(string name) => int.TryParse(Text(track, name), out var value) ? value : null;

        var title = Text(track, "SNG_TITLE") ?? "";
        var version = Text(track, "VERSION");
        var artistId = Text(track, "ART_ID");
        var albumId = Text(track, "ALB_ID");
        var picture = Text(track, "ALB_PICTURE");
        int? explicitLyrics = track.TryGetProperty("EXPLICIT_TRACK_CONTENT", out var content)
            && content.TryGetProperty("EXPLICIT_LYRICS_STATUS", out var status) && status.ValueKind == JsonValueKind.Number
                ? status.GetInt32()
                : null;
        var artists = track.TryGetProperty("ARTISTS", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
                .Where(a => Text(a, "ART_ID") != null)
                .Select(a => new Artist
                {
                    Id = $"ext-deezer-artist-{Text(a, "ART_ID")}",
                    Name = Text(a, "ART_NAME") ?? "",
                    IsLocal = false,
                    ExternalProvider = "deezer",
                    ExternalId = Text(a, "ART_ID")
                })
                .ToList()
            : new List<Artist>();

        return new Song
        {
            Title = string.IsNullOrEmpty(version) ? title : $"{title} {version}",
            Artist = Text(track, "ART_NAME") ?? "",
            Artists = artists,
            ArtistId = artistId == null ? null : $"ext-deezer-artist-{artistId}",
            Album = Text(track, "ALB_TITLE") ?? "",
            AlbumId = albumId == null ? null : $"ext-deezer-album-{albumId}",
            Isrc = Text(track, "ISRC"),
            Duration = Number("DURATION"),
            Track = Number("TRACK_NUMBER"),
            DiscNumber = Number("DISK_NUMBER"),
            CoverArtUrl = picture == null ? null : $"{CoverCdn}/{picture}/500x500-000000-80-0-0.jpg",
            CoverArtUrlLarge = picture == null ? null : $"{CoverCdn}/{picture}/1000x1000-000000-80-0-0.jpg",
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = Text(track, "SNG_ID"),
            ExpectedFormat = ExpectedFormat,
            ExplicitContentLyrics = explicitLyrics
        };
    }

    private Song ParseDeezerTrack(JsonElement track, int? fallbackTrackNumber = null, string? albumArtist = null)
    {
        var externalId = track.GetProperty("id").GetInt64().ToString();
        
        // Try to get track_position from API, fallback to provided index
        int? trackNumber = track.TryGetProperty("track_position", out var trackPos)
            ? trackPos.GetInt32()
            : fallbackTrackNumber;

        int? discNumber = track.TryGetProperty("disk_number", out var diskNum)
            ? diskNum.GetInt32()
            : null;

        // Explicit content lyrics value
        int? explicitContentLyrics = track.TryGetProperty("explicit_content_lyrics", out var ecl) 
            ? ecl.GetInt32() 
            : null;
        
        var mainArtist = track.TryGetProperty("artist", out var artist) 
            ? artist.GetProperty("name").GetString() ?? "" 
            : "";
        
        return new Song
        {
            Title = track.GetProperty("title").GetString() ?? "",
            Artist = mainArtist,
            // Album track lists carry the ISRC too
            Isrc = track.TryGetProperty("isrc", out var isrc) ? isrc.GetString() : null,
            Artists = track.TryGetProperty("artist", out var artistForList)
                ? new List<Artist> { ParseDeezerArtist(artistForList) }
                : new List<Artist>(),
            ArtistId = track.TryGetProperty("artist", out var artistForId)
                ? $"ext-deezer-artist-{artistForId.GetProperty("id").GetInt64()}"
                : null,
            Album = track.TryGetProperty("album", out var album)
                ? album.GetProperty("title").GetString() ?? ""
                : "",
            AlbumId = track.TryGetProperty("album", out var albumForId)
                ? $"ext-deezer-album-{albumForId.GetProperty("id").GetInt64()}"
                : null,
            Duration = track.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : null,
            Track = trackNumber,
            DiscNumber = discNumber,
            CoverArtUrl = track.TryGetProperty("album", out var albumForCover)
                ? GetDisplayCover(albumForCover)
                : null,
            CoverArtUrlLarge = track.TryGetProperty("album", out var albumForCoverXL) && 
                            albumForCoverXL.TryGetProperty("cover_xl", out var coverxl)
                ? coverxl.GetString()
                : (track.TryGetProperty("album", out var albumForCoverBig) &&
                   albumForCoverBig.TryGetProperty("cover_big", out var coverBig)
                    ? coverBig.GetString()
                    : null),
            AlbumArtist = albumArtist,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId,
            ExpectedFormat = ExpectedFormat,
            ExplicitContentLyrics = explicitContentLyrics
        };
    }

    /// <summary>
    /// Parses a Deezer track with all available metadata
    /// Used for GetSongAsync which returns complete data
    /// </summary>
    private Song ParseDeezerTrackFull(JsonElement track)
    {
        var externalId = track.GetProperty("id").GetInt64().ToString();
        
        // Track position et disc number
        int? trackNumber = track.TryGetProperty("track_position", out var trackPos) 
            ? trackPos.GetInt32() 
            : null;
        int? discNumber = track.TryGetProperty("disk_number", out var diskNum) 
            ? diskNum.GetInt32() 
            : null;
        
        // BPM
        int? bpm = track.TryGetProperty("bpm", out var bpmVal) && bpmVal.ValueKind == JsonValueKind.Number
            ? (int)bpmVal.GetDouble() 
            : null;
        
        // ISRC
        string? isrc = track.TryGetProperty("isrc", out var isrcVal) 
            ? isrcVal.GetString() 
            : null;
        
        // Release date from album
        string? releaseDate = null;
        int? year = null;
        if (track.TryGetProperty("release_date", out var relDate))
        {
            releaseDate = relDate.GetString();
            if (!string.IsNullOrEmpty(releaseDate) && releaseDate.Length >= 4)
            {
                if (int.TryParse(releaseDate.Substring(0, 4), out var y))
                    year = y;
            }
        }
        else if (track.TryGetProperty("album", out var albumForDate) && 
                 albumForDate.TryGetProperty("release_date", out var albumRelDate))
        {
            releaseDate = albumRelDate.GetString();
            if (!string.IsNullOrEmpty(releaseDate) && releaseDate.Length >= 4)
            {
                if (int.TryParse(releaseDate.Substring(0, 4), out var y))
                    year = y;
            }
        }
        
        // Contributors. Deezer lists all performing artists here (with their ids),
        // so we use them both for the Contributors names and the typed Artists list.
        var contributors = new List<string>();
        var contributorArtists = new List<Artist>();
        if (track.TryGetProperty("contributors", out var contribs))
        {
            foreach (var contrib in contribs.EnumerateArray())
            {
                if (contrib.TryGetProperty("name", out var contribName))
                {
                    var name = contribName.GetString();
                    if (!string.IsNullOrEmpty(name))
                    {
                        contributors.Add(name);
                        contributorArtists.Add(ParseDeezerArtist(contrib));
                    }
                }
            }
        }
        
        // Album artist (first artist from album, or main track artist)
        string? albumArtist = null;
        if (track.TryGetProperty("album", out var albumForArtist) && 
            albumForArtist.TryGetProperty("artist", out var albumArtistEl))
        {
            albumArtist = albumArtistEl.TryGetProperty("name", out var aName) 
                ? aName.GetString() 
                : null;
        }
        
        // Cover art URLs: display size (500 px) and the largest for embedding
        string? coverMedium = null;
        string? coverLarge = null;
        if (track.TryGetProperty("album", out var albumForCover))
        {
            coverMedium = GetDisplayCover(albumForCover);
            coverLarge = albumForCover.TryGetProperty("cover_xl", out var cxl) 
                ? cxl.GetString() 
                : (albumForCover.TryGetProperty("cover_big", out var cb) ? cb.GetString() : null);
        }
        
        // Explicit content lyrics value
        int? explicitContentLyrics = track.TryGetProperty("explicit_content_lyrics", out var ecl) 
            ? ecl.GetInt32() 
            : null;
        
        var mainArtist = track.TryGetProperty("artist", out var artist) 
            ? artist.GetProperty("name").GetString() ?? "" 
            : "";
        
        return new Song
        {
            Title = track.GetProperty("title").GetString() ?? "",
            Artist = mainArtist,
            Artists = contributorArtists.Count > 0
                ? contributorArtists
                : (track.TryGetProperty("artist", out var mainArtistForList)
                    ? new List<Artist> { ParseDeezerArtist(mainArtistForList) }
                    : new List<Artist>()),
            ArtistId = track.TryGetProperty("artist", out var artistForId)
                ? $"ext-deezer-artist-{artistForId.GetProperty("id").GetInt64()}" 
                : null,
            Album = track.TryGetProperty("album", out var album) 
                ? album.GetProperty("title").GetString() ?? "" 
                : "",
            AlbumId = track.TryGetProperty("album", out var albumForId) 
                ? $"ext-deezer-album-{albumForId.GetProperty("id").GetInt64()}" 
                : null,
            Duration = track.TryGetProperty("duration", out var duration) 
                ? duration.GetInt32() 
                : null,
            Track = trackNumber,
            DiscNumber = discNumber,
            Year = year,
            Bpm = bpm,
            Isrc = isrc,
            ReleaseDate = releaseDate,
            AlbumArtist = albumArtist,
            Contributors = contributors,
            CoverArtUrl = coverMedium,
            CoverArtUrlLarge = coverLarge,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId,
            ExpectedFormat = ExpectedFormat,
            ExplicitContentLyrics = explicitContentLyrics
        };
    }

    private Album ParseDeezerAlbum(JsonElement album)
    {
        var externalId = album.GetProperty("id").GetInt64().ToString();
        
        return new Album
        {
            Id = $"ext-deezer-album-{externalId}",
            Title = album.GetProperty("title").GetString() ?? "",
            Artist = album.TryGetProperty("artist", out var artist) 
                ? artist.GetProperty("name").GetString() ?? "" 
                : "",
            ArtistId = album.TryGetProperty("artist", out var artistForId) 
                ? $"ext-deezer-artist-{artistForId.GetProperty("id").GetInt64()}" 
                : null,
            Year = album.TryGetProperty("release_date", out var releaseDate) 
                ? int.TryParse(releaseDate.GetString()?.Split('-')[0], out var year) ? year : null
                : null,
            SongCount = album.TryGetProperty("nb_tracks", out var nbTracks) 
                ? nbTracks.GetInt32() 
                : null,
            CoverArtUrl = GetDisplayCover(album),
            CoverArtUrlLarge = album.TryGetProperty("cover_xl", out var coverXl)
                ? coverXl.GetString()
                : (album.TryGetProperty("cover_big", out var coverBig)
                    ? coverBig.GetString()
                    : null),
            Genre = album.TryGetProperty("genres", out var genres) && 
                    genres.TryGetProperty("data", out var genresData) &&
                    genresData.GetArrayLength() > 0
                ? genresData[0].GetProperty("name").GetString()
                : null,
            ReleaseType = album.TryGetProperty("record_type", out var recordType) 
                ? recordType.GetString() 
                : null,
            IsExplicit = album.TryGetProperty("explicit_lyrics", out var explicitLyrics) &&
                         explicitLyrics.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? explicitLyrics.GetBoolean()
                : null,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId
        };
    }

    private Artist ParseDeezerArtist(JsonElement artist)
    {
        var externalId = artist.GetProperty("id").GetInt64().ToString();
        
        return new Artist
        {
            Id = $"ext-deezer-artist-{externalId}",
            Name = artist.GetProperty("name").GetString() ?? "",
            ImageUrl = artist.TryGetProperty("picture_big", out var pictureBig) 
                ? pictureBig.GetString() 
                : (artist.TryGetProperty("picture_medium", out var picture) 
                    ? picture.GetString()
                    : null),
            AlbumCount = artist.TryGetProperty("nb_album", out var nbAlbum) 
                ? nbAlbum.GetInt32() 
                : null,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId
        };
    }

    /// <summary>
    /// How many playlists to ask Deezer for before ranking. Its public search puts
    /// any user's playlist with an exact title first, so Deezer's own editorial
    /// playlists ("Christmas Hits" by "Laeti - Deezer Pop Editor") typically sit
    /// around rank 20 and would never make the cut of a small limit.
    /// </summary>
    private const int PlaylistSearchPool = 50;

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
    {
        try
        {
            var pool = Math.Max(limit, PlaylistSearchPool);
            var url = $"{BaseUrl}/search/playlist?q={Uri.EscapeDataString(query)}&limit={pool}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return new List<ExternalPlaylist>();

            var result = JsonDocument.Parse(json);
            
            var playlists = new List<ExternalPlaylist>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var playlist in data.EnumerateArray())
                {
                    playlists.Add(ParseDeezerPlaylist(playlist));
                }
            }

            // Editorial playlists first; OrderBy is stable, so Deezer's own order holds within each group.
            return playlists
                .OrderBy(p => IsDeezerEditorial(p.CuratorName) ? 0 : 1)
                .Take(limit)
                .ToList();
        }
        catch
        {
            return new List<ExternalPlaylist>();
        }
    }
    
    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return null;
        
        try
        {
            var url = $"{BaseUrl}/playlist/{externalId}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return null;

            var playlistElement = JsonDocument.Parse(json).RootElement;

            if (playlistElement.TryGetProperty("error", out _)) return null;
            
            return ParseDeezerPlaylist(playlistElement);
        }
        catch
        {
            return null;
        }
    }
    
    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (externalProvider != "deezer") return new List<Song>();
        
        try
        {
            var url = $"{BaseUrl}/playlist/{externalId}";
            var json = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, url);
            if (json == null) return new List<Song>();

            var playlistElement = JsonDocument.Parse(json).RootElement;

            if (playlistElement.TryGetProperty("error", out _)) return new List<Song>();
            
            var songs = new List<Song>();
            
            // Get playlist name for album field
            var playlistName = playlistElement.TryGetProperty("title", out var titleEl)
                ? titleEl.GetString() ?? "Unknown Playlist"
                : "Unknown Playlist";

            // Deezer playlist/{id} embeds at most 400 tracks in tracks.data.
            // Use the dedicated tracklist endpoint and follow pagination to load all tracks.
            if (playlistElement.TryGetProperty("tracklist", out var tracklistEl))
            {
                var tracklistUrl = tracklistEl.GetString();
                if (!string.IsNullOrWhiteSpace(tracklistUrl))
                {
                    var nextPageUrl = $"{tracklistUrl}?limit=1000";

                    while (!string.IsNullOrWhiteSpace(nextPageUrl))
                    {
                        var tracklistJson = await DeezerPublicApi.GetJsonWithRetryAsync(_httpClient, nextPageUrl);
                        if (tracklistJson == null)
                        {
                            break;
                        }

                        var tracklistElement = JsonDocument.Parse(tracklistJson).RootElement;

                        if (!tracklistElement.TryGetProperty("data", out var pageTracks))
                        {
                            break;
                        }
                        
                        foreach (var track in pageTracks.EnumerateArray())
                        {
                            // For playlists, use the track's own artist (not a single album artist)
                            var song = ParseDeezerTrack(track);

                            // Override album name to be the playlist name
                            song.Album = playlistName;

                            if (ShouldIncludeSong(song))
                            {
                                song.Track = songs.Count + 1;
                                songs.Add(song);
                            }
                        }

                        nextPageUrl = tracklistElement.TryGetProperty("next", out var nextEl)
                            ? nextEl.GetString()
                            : null;
                    }

                    return songs;
                }
            }

            // Fallback for unexpected Deezer responses without tracklist URL.
            if (playlistElement.TryGetProperty("tracks", out var tracks) &&
                tracks.TryGetProperty("data", out var tracksData))
            {
                foreach (var track in tracksData.EnumerateArray())
                {
                    var song = ParseDeezerTrack(track);
                    song.Album = playlistName;

                    if (ShouldIncludeSong(song))
                    {
                        song.Track = songs.Count + 1;
                        songs.Add(song);
                    }
                }
            }
            
            return songs;
        }
        catch
        {
            return new List<Song>();
        }
    }

    /// <summary>
    /// Deezer's editorial playlists are curated by staff accounts named like
    /// "Laeti - Deezer Pop Editor" or "Rudy - Deezer Moods Editor".
    /// </summary>
    internal static bool IsDeezerEditorial(string? curatorName)
        => !string.IsNullOrEmpty(curatorName)
           && curatorName.Contains("deezer", StringComparison.OrdinalIgnoreCase)
           && curatorName.Contains("editor", StringComparison.OrdinalIgnoreCase);

    private ExternalPlaylist ParseDeezerPlaylist(JsonElement playlist)
    {
        var externalId = playlist.GetProperty("id").GetInt64().ToString();
        
        // Get curator/creator name
        string? curatorName = null;
        if (playlist.TryGetProperty("user", out var user) &&
            user.TryGetProperty("name", out var userName))
        {
            curatorName = userName.GetString();
        }
        else if (playlist.TryGetProperty("creator", out var creator) &&
                 creator.TryGetProperty("name", out var creatorName))
        {
            curatorName = creatorName.GetString();
        }
        
        // Get creation date
        DateTime? createdDate = null;
        if (playlist.TryGetProperty("creation_date", out var creationDateEl))
        {
            var dateStr = creationDateEl.GetString();
            if (!string.IsNullOrEmpty(dateStr) && DateTime.TryParse(dateStr, out var date))
            {
                createdDate = date;
            }
        }
        
        return new ExternalPlaylist
        {
            Id = Common.PlaylistIdHelper.CreatePlaylistId("deezer", externalId),
            Name = playlist.GetProperty("title").GetString() ?? "",
            Description = playlist.TryGetProperty("description", out var desc) 
                ? desc.GetString() 
                : null,
            CuratorName = curatorName,
            Provider = "deezer",
            ExternalId = externalId,
            TrackCount = playlist.TryGetProperty("nb_tracks", out var nbTracks) 
                ? nbTracks.GetInt32() 
                : 0,
            Duration = playlist.TryGetProperty("duration", out var duration) 
                ? duration.GetInt32() 
                : 0,
            CoverUrl = playlist.TryGetProperty("picture_big", out var pictureBig) 
                    ? pictureBig.GetString() 
                    : (playlist.TryGetProperty("picture_medium", out var picture) 
                    ? picture.GetString()
                    : null),
            CreatedDate = createdDate
        };
    }

    /// <summary>
    /// Determines whether a song should be included based on the explicit content filter setting
    /// </summary>
    /// <param name="song">The song to check</param>
    /// <returns>True if the song should be included, false otherwise</returns>
    private bool ShouldIncludeSong(Song song)
    {
        // If no explicit content info, include the song
        if (song.ExplicitContentLyrics == null)
            return true;
        
        return _settings.ExplicitFilter switch
        {
            // All: No filtering, include everything
            ExplicitFilter.All => true,
            
            // ExplicitOnly: Exclude clean/edited versions (value 3)
            // Include: 0 (naturally clean), 1 (explicit), 2 (not applicable), 6/7 (unknown)
            ExplicitFilter.ExplicitOnly => song.ExplicitContentLyrics != 3,
            
            // CleanOnly: Only show clean content
            // Include: 0 (naturally clean), 3 (clean/edited version)
            // Exclude: 1 (explicit)
            ExplicitFilter.CleanOnly => song.ExplicitContentLyrics != 1,
            
            _ => true
        };
    }

    /// <summary>
    /// The album cover at display size (500 px), the 250 px one when that is all there is.
    /// </summary>
    private static string? GetDisplayCover(JsonElement album)
    {
        foreach (var name in new[] { "cover_big", "cover_medium" })
        {
            if (album.TryGetProperty(name, out var cover) && cover.ValueKind == JsonValueKind.String)
            {
                return cover.GetString();
            }
        }
        return null;
    }
}
