using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Subsonic;

/// <summary>
/// Handles parsing Subsonic API responses and merging local with external search results.
/// </summary>
public class SubsonicModelMapper
{
    private readonly SubsonicResponseBuilder _responseBuilder;
    private readonly ILogger<SubsonicModelMapper> _logger;

    public SubsonicModelMapper(
        SubsonicResponseBuilder responseBuilder,
        ILogger<SubsonicModelMapper> logger)
    {
        _responseBuilder = responseBuilder;
        _logger = logger;
    }

    /// <summary>
    /// Parses a Subsonic search response and extracts songs, albums, and artists.
    /// </summary>
    public (List<object> Songs, List<object> Albums, List<object> Artists) ParseSearchResponse(
        byte[] responseBody,
        string? contentType)
    {
        var songs = new List<object>();
        var albums = new List<object>();
        var artists = new List<object>();

        try
        {
            var content = Encoding.UTF8.GetString(responseBody);
            
            if (contentType?.Contains("json") == true)
            {
                var jsonDoc = JsonDocument.Parse(content);
                if (jsonDoc.RootElement.TryGetProperty("subsonic-response", out var response) &&
                    response.TryGetProperty("searchResult3", out var searchResult))
                {
                    if (searchResult.TryGetProperty("song", out var songElements))
                    {
                        foreach (var song in songElements.EnumerateArray())
                        {
                            songs.Add(_responseBuilder.ConvertSubsonicJsonElement(song, true));
                        }
                    }
                    if (searchResult.TryGetProperty("album", out var albumElements))
                    {
                        foreach (var album in albumElements.EnumerateArray())
                        {
                            albums.Add(_responseBuilder.ConvertSubsonicJsonElement(album, true));
                        }
                    }
                    if (searchResult.TryGetProperty("artist", out var artistElements))
                    {
                        foreach (var artist in artistElements.EnumerateArray())
                        {
                            artists.Add(_responseBuilder.ConvertSubsonicJsonElement(artist, true));
                        }
                    }
                }
            }
            else
            {
                var xmlDoc = XDocument.Parse(content);
                var ns = xmlDoc.Root?.GetDefaultNamespace() ?? XNamespace.None;
                var searchResult = xmlDoc.Descendants(ns + "searchResult3").FirstOrDefault();
                
                if (searchResult != null)
                {
                    foreach (var song in searchResult.Elements(ns + "song"))
                    {
                        songs.Add(_responseBuilder.ConvertSubsonicXmlElement(song, "song"));
                    }
                    foreach (var album in searchResult.Elements(ns + "album"))
                    {
                        albums.Add(_responseBuilder.ConvertSubsonicXmlElement(album, "album"));
                    }
                    foreach (var artist in searchResult.Elements(ns + "artist"))
                    {
                        artists.Add(_responseBuilder.ConvertSubsonicXmlElement(artist, "artist"));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error parsing Subsonic search response");
        }

        return (songs, albums, artists);
    }

    /// <summary>
    /// Merges local and external search results (songs, albums, artists, playlists).
    /// </summary>
    public (List<object> MergedSongs, List<object> MergedAlbums, List<object> MergedArtists) MergeSearchResults(
        List<object> localSongs,
        List<object> localAlbums,
        List<object> localArtists,
        SearchResult externalResult,
        List<ExternalPlaylist> externalPlaylists,
        bool isJson)
    {
        // The provider often lists the same album twice (explicit/clean, re-uploads): keep one,
        // the one with the most tracks (first in the provider's order on a tie).
        externalResult.Albums = externalResult.Albums
            .Select((album, index) => (album, index))
            .GroupBy(x => SongKey(x.album.Title, x.album.Artist))
            .Select(g => g.OrderByDescending(x => x.album.SongCount ?? 0).ThenBy(x => x.index).First())
            .OrderBy(x => x.index)
            .Select(x => x.album)
            .ToList();

        if (isJson)
        {
            return MergeSearchResultsJson(localSongs, localAlbums, localArtists, externalResult, externalPlaylists);
        }
        else
        {
            return MergeSearchResultsXml(localSongs, localAlbums, localArtists, externalResult, externalPlaylists);
        }
    }

    private static string SongKey(string? title, string? artist)
        => Common.StringNormalizer.CreateComparisonKey(title) + "\u0001" + Common.StringNormalizer.CreateComparisonKey(artist);

    private static void AddLocalAlbum(Dictionary<string, int> tracks, string? title, string? artist, int songCount)
    {
        var key = SongKey(title, artist);
        tracks[key] = Math.Max(songCount, tracks.GetValueOrDefault(key));
    }

    // Search results often carry no track count (null or 0): then the size is unknown and the
    // external album is kept rather than risk hiding the rest of a partial local album.
    private static Dictionary<string, int> ExternalAlbumTracks(IEnumerable<Album> albums)
    {
        var tracks = new Dictionary<string, int>();
        foreach (var a in albums)
        {
            var key = SongKey(a.Title, a.Artist);
            tracks[key] = Math.Max(a.SongCount ?? 0, tracks.GetValueOrDefault(key));
        }
        return tracks;
    }

    // A local album the provider has more tracks of: the external album replaces it in results.
    private static bool LocalAlbumIsPartial(Dictionary<string, int> externalTracks, string? title, string? artist, int localCount)
        => externalTracks.TryGetValue(SongKey(title, artist), out var ext) && ext > localCount;

    private static bool LocalAlbumIsComplete(Dictionary<string, int> tracks, Album external)
        => external.SongCount is > 0
           && tracks.TryGetValue(SongKey(external.Title, external.Artist), out var local)
           && local >= external.SongCount;

    private (List<object> MergedSongs, List<object> MergedAlbums, List<object> MergedArtists) MergeSearchResultsJson(
        List<object> localSongs,
        List<object> localAlbums,
        List<object> localArtists,
        SearchResult externalResult,
        List<ExternalPlaylist> externalPlaylists)
    {
        var localSongKeys = new HashSet<string>();
        foreach (var s in localSongs)
        {
            if (s is Dictionary<string, object> dict)
            {
                var title = dict.TryGetValue("title", out var t) ? t?.ToString() : null;
                var artist = dict.TryGetValue("artist", out var a) ? a?.ToString() : null;
                localSongKeys.Add(SongKey(title, artist));
            }
        }

        var mergedSongs = localSongs
            .Concat(externalResult.Songs
                .Where(s => !localSongKeys.Contains(SongKey(s.Title, s.Artist)))
                .Select(s => _responseBuilder.ConvertSongToJson(s)))
            .ToList();

        // Same album locally and externally (same title + artist): show only one. The local one if
        // it has at least as many tracks; otherwise the fuller external one (tracks already in the
        // library are played from the local file, see GetOwnedLibraryPathAsync). Unknown external
        // track counts (null or 0) keep both.
        var localAlbumTracks = new Dictionary<string, int>();
        foreach (var al in localAlbums)
        {
            if (al is Dictionary<string, object> dict)
            {
                var name = dict.TryGetValue("name", out var n) ? n?.ToString()
                    : dict.TryGetValue("title", out var t) ? t?.ToString() : null;
                var artist = dict.TryGetValue("artist", out var a) ? a?.ToString() : null;
                var count = dict.TryGetValue("songCount", out var c) && int.TryParse(c?.ToString(), out var ci) ? ci : 0;
                AddLocalAlbum(localAlbumTracks, name, artist, count);
            }
        }

        var externalAlbumTracks = ExternalAlbumTracks(externalResult.Albums);

        // Merge albums with playlists (playlists appear as albums with genre "Playlist")
        var mergedAlbums = localAlbums
            .Where(al => al is not Dictionary<string, object> d || !LocalAlbumIsPartial(externalAlbumTracks,
                d.TryGetValue("name", out var n) ? n?.ToString() : d.TryGetValue("title", out var t) ? t?.ToString() : null,
                d.TryGetValue("artist", out var a) ? a?.ToString() : null,
                d.TryGetValue("songCount", out var c) && int.TryParse(c?.ToString(), out var ci) ? ci : 0))
            .Concat(externalResult.Albums
                .Where(a => !LocalAlbumIsComplete(localAlbumTracks, a))
                .Select(a => _responseBuilder.ConvertAlbumToJson(a)))
            .Concat(externalPlaylists.Select(p => ConvertPlaylistToAlbumJson(p)))
            .ToList();
        
        // Deduplicate artists by name - prefer local artists over external ones
        var localArtistNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artist in localArtists)
        {
            if (artist is Dictionary<string, object> dict && dict.TryGetValue("name", out var nameObj))
            {
                localArtistNames.Add(nameObj?.ToString() ?? "");
            }
        }
        
        var mergedArtists = localArtists.ToList();
        foreach (var externalArtist in externalResult.Artists)
        {
            // Only add external artist if no local artist with same name exists
            if (!localArtistNames.Contains(externalArtist.Name))
            {
                mergedArtists.Add(_responseBuilder.ConvertArtistToJson(externalArtist));
            }
        }

        return (mergedSongs, mergedAlbums, mergedArtists);
    }

    private (List<object> MergedSongs, List<object> MergedAlbums, List<object> MergedArtists) MergeSearchResultsXml(
        List<object> localSongs,
        List<object> localAlbums,
        List<object> localArtists,
        SearchResult externalResult,
        List<ExternalPlaylist> externalPlaylists)
    {
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        
        // Deduplicate artists by name - prefer local artists over external ones
        var localArtistNamesXml = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedArtists = new List<object>();
        
        foreach (var artist in localArtists.Cast<XElement>())
        {
            var name = artist.Attribute("name")?.Value;
            if (!string.IsNullOrEmpty(name))
            {
                localArtistNamesXml.Add(name);
            }
            artist.Name = ns + "artist";
            mergedArtists.Add(artist);
        }
        
        foreach (var artist in externalResult.Artists)
        {
            // Only add external artist if no local artist with same name exists
            if (!localArtistNamesXml.Contains(artist.Name))
            {
                mergedArtists.Add(_responseBuilder.ConvertArtistToXml(artist, ns));
            }
        }
        
        // Albums
        var mergedAlbums = new List<object>();
        var localAlbumTracks = new Dictionary<string, int>();
        var externalAlbumTracks = ExternalAlbumTracks(externalResult.Albums);
        foreach (var album in localAlbums.Cast<XElement>())
        {
            album.Name = ns + "album";
            var title = album.Attribute("name")?.Value ?? album.Attribute("title")?.Value;
            var artist = album.Attribute("artist")?.Value;
            var count = int.TryParse(album.Attribute("songCount")?.Value, out var c) ? c : 0;
            AddLocalAlbum(localAlbumTracks, title, artist, count);
            if (LocalAlbumIsPartial(externalAlbumTracks, title, artist, count)) continue;
            mergedAlbums.Add(album);
        }
        foreach (var album in externalResult.Albums)
        {
            if (LocalAlbumIsComplete(localAlbumTracks, album)) continue;
            mergedAlbums.Add(_responseBuilder.ConvertAlbumToXml(album, ns));
        }
        // Add playlists as albums
        foreach (var playlist in externalPlaylists)
        {
            mergedAlbums.Add(ConvertPlaylistToAlbumXml(playlist, ns));
        }
        
        // Songs
        var mergedSongs = new List<object>();
        var localSongKeys = new HashSet<string>();
        foreach (var song in localSongs.Cast<XElement>())
        {
            song.Name = ns + "song";
            localSongKeys.Add(SongKey(song.Attribute("title")?.Value, song.Attribute("artist")?.Value));
            mergedSongs.Add(song);
        }
        foreach (var song in externalResult.Songs)
        {
            if (localSongKeys.Contains(SongKey(song.Title, song.Artist))) continue;
            mergedSongs.Add(_responseBuilder.ConvertSongToXml(song, ns));
        }

        return (mergedSongs, mergedAlbums, mergedArtists);
    }
    
    /// <summary>
    /// Converts an ExternalPlaylist to a JSON object representing an album.
    /// Playlists are represented as albums with genre "Playlist" and artist "🎵 {Provider} {Curator}".
    /// </summary>
    private Dictionary<string, object> ConvertPlaylistToAlbumJson(ExternalPlaylist playlist)
    {
        var artistName = $"🎵 {char.ToUpper(playlist.Provider[0])}{playlist.Provider.Substring(1)}";
        if (!string.IsNullOrEmpty(playlist.CuratorName))
        {
            artistName += $" {playlist.CuratorName}";
        }
        
        var artistId = $"curator-{playlist.Provider}-{playlist.CuratorName?.ToLowerInvariant().Replace(" ", "-") ?? "unknown"}";
        
        var album = new Dictionary<string, object>
        {
            ["id"] = playlist.Id,
            ["name"] = playlist.Name,
            ["artist"] = artistName,
            ["artistId"] = artistId,
            ["genre"] = "Playlist",
            ["songCount"] = playlist.TrackCount,
            ["duration"] = playlist.Duration,
            ["created"] = playlist.CreatedDate.HasValue ? playlist.CreatedDate.Value.ToUniversalTime().ToString("o") : System.DateTime.UtcNow.ToString("o")
        };
        
        if (playlist.CreatedDate.HasValue)
        {
            album["year"] = playlist.CreatedDate.Value.Year;
        }
        
        if (!string.IsNullOrEmpty(playlist.CoverUrl))
        {
            album["coverArt"] = playlist.Id;
        }
        
        return album;
    }
    
    /// <summary>
    /// Converts an ExternalPlaylist to an XML element representing an album.
    /// Playlists are represented as albums with genre "Playlist" and artist "🎵 {Provider} {Curator}".
    /// </summary>
    private XElement ConvertPlaylistToAlbumXml(ExternalPlaylist playlist, XNamespace ns)
    {
        var artistName = $"🎵 {char.ToUpper(playlist.Provider[0])}{playlist.Provider.Substring(1)}";
        if (!string.IsNullOrEmpty(playlist.CuratorName))
        {
            artistName += $" {playlist.CuratorName}";
        }
        
        var artistId = $"curator-{playlist.Provider}-{playlist.CuratorName?.ToLowerInvariant().Replace(" ", "-") ?? "unknown"}";
        
        var album = new XElement(ns + "album",
            new XAttribute("id", playlist.Id),
            new XAttribute("name", playlist.Name),
            new XAttribute("artist", artistName),
            new XAttribute("artistId", artistId),
            new XAttribute("genre", "Playlist"),
            new XAttribute("songCount", playlist.TrackCount),
            new XAttribute("duration", playlist.Duration),
            new XAttribute("created", playlist.CreatedDate.HasValue ? playlist.CreatedDate.Value.ToUniversalTime().ToString("o") : System.DateTime.UtcNow.ToString("o"))
        );
        
        if (playlist.CreatedDate.HasValue)
        {
            album.Add(new XAttribute("year", playlist.CreatedDate.Value.Year));
        }
        
        if (!string.IsNullOrEmpty(playlist.CoverUrl))
        {
            album.Add(new XAttribute("coverArt", playlist.Id));
        }
        
        return album;
    }
}
