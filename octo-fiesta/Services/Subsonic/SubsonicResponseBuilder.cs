using Microsoft.AspNetCore.Mvc;
using System.Xml.Linq;
using System.Text.Json;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Subsonic;

/// <summary>
/// Handles building Subsonic API responses in both XML and JSON formats.
/// </summary>
public class SubsonicResponseBuilder
{
    private const string SubsonicNamespace = "http://subsonic.org/restapi";
    private const string SubsonicVersion = "1.16.1";

    /// <summary>
    /// Creates a generic Subsonic response with status "ok".
    /// </summary>
    public IActionResult CreateResponse(string format, string elementName, object data)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new { status = "ok", version = SubsonicVersion });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + elementName)
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a successful Subsonic response holding an empty element (e.g. albumInfo).
    /// </summary>
    public IActionResult CreateEmptyElementResponse(string format, string elementName)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = SubsonicVersion,
                [elementName] = new Dictionary<string, object>()
            });
        }

        return CreateResponse(format, elementName, new { });
    }

    /// <summary>
    /// Creates a Subsonic error response.
    /// </summary>
    public IActionResult CreateError(string format, int code, string message)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new 
            { 
                status = "failed", 
                version = SubsonicVersion,
                error = new { code, message }
            });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "failed"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + "error",
                    new XAttribute("code", code),
                    new XAttribute("message", message)
                )
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a Subsonic response containing a single song.
    /// </summary>
    public IActionResult CreateSongResponse(string format, Song song)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new 
            { 
                status = "ok", 
                version = SubsonicVersion,
                song = ConvertSongToJson(song)
            });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                ConvertSongToXml(song, ns)
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates an OpenSubsonic getLyricsBySongId response (a <c>lyricsList</c> with a single
    /// <c>structuredLyrics</c> entry). A null or empty <paramref name="lyrics"/> yields an empty
    /// lyrics list, which clients treat as "no lyrics available".
    /// </summary>
    public IActionResult CreateLyricsBySongIdResponse(string format, SongLyrics? lyrics)
    {
        var hasContent = lyrics is { HasContent: true };

        if (format == "json")
        {
            object lyricsList = hasContent
                ? new
                {
                    structuredLyrics = new[]
                    {
                        new
                        {
                            displayArtist = lyrics!.DisplayArtist,
                            displayTitle = lyrics.DisplayTitle,
                            lang = string.IsNullOrEmpty(lyrics.Lang) ? "xxx" : lyrics.Lang,
                            offset = lyrics.Offset,
                            synced = lyrics.Synced,
                            line = lyrics.Lines.Select(l => lyrics.Synced
                                ? (object)new { start = l.StartMs, value = l.Text }
                                : new { value = l.Text }).ToList()
                        }
                    }
                }
                : new { };

            return CreateJsonResponse(new
            {
                status = "ok",
                version = SubsonicVersion,
                lyricsList
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var lyricsListElement = new XElement(ns + "lyricsList");

        if (hasContent)
        {
            var structured = new XElement(ns + "structuredLyrics",
                new XAttribute("displayArtist", lyrics!.DisplayArtist),
                new XAttribute("displayTitle", lyrics.DisplayTitle),
                new XAttribute("lang", string.IsNullOrEmpty(lyrics.Lang) ? "xxx" : lyrics.Lang),
                new XAttribute("offset", lyrics.Offset),
                new XAttribute("synced", lyrics.Synced.ToString().ToLowerInvariant()));

            foreach (var line in lyrics.Lines)
            {
                var lineElement = new XElement(ns + "line", line.Text);
                if (lyrics.Synced)
                {
                    lineElement.Add(new XAttribute("start", line.StartMs));
                }
                structured.Add(lineElement);
            }

            lyricsListElement.Add(structured);
        }

        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                lyricsListElement
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a Subsonic response containing an album with songs.
    /// </summary>
    public IActionResult CreateAlbumResponse(string format, Album album)
    {
        var totalDuration = album.Songs.Sum(s => s.Duration ?? 0);
        
        if (format == "json")
        {
            return CreateJsonResponse(new 
            { 
                status = "ok", 
                version = SubsonicVersion,
                album = new
                {
                    id = album.Id,
                    name = album.Title,
                    artist = album.Artist,
                    artistId = album.ArtistId,
                    coverArt = album.Id,
                    songCount = album.Songs.Count > 0 ? album.Songs.Count : (album.SongCount ?? 0),
                    duration = totalDuration,
                    year = album.Year ?? 0,
                    genre = album.Genre ?? "",
                    created = System.DateTime.UtcNow.ToString("o"),
                    isCompilation = false,
                    displayArtist = album.Artist ?? "",
                    song = (album.Songs ?? Enumerable.Empty<Song>()).Select(s => ConvertSongToJson(s)).ToList()
                }
            });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + "album",
                    new XAttribute("id", album.Id),
                    new XAttribute("name", album.Title),
                    new XAttribute("artist", album.Artist ?? ""),
                    new XAttribute("artistId", album.ArtistId ?? string.Empty),
                    new XAttribute("songCount", album.Songs?.Count ?? album.SongCount ?? 0),
                    new XAttribute("duration", totalDuration),
                    new XAttribute("year", album.Year ?? 0),
                    new XAttribute("coverArt", album.Id),
                    new XAttribute("created", System.DateTime.UtcNow.ToString("o")),
                    new XAttribute("displayArtist", album.Artist ?? ""),
                    (album.Songs?.Select(s => ConvertSongToXml(s, ns, album.Id)) ?? Enumerable.Empty<XElement>())
                )
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }
    
    /// <summary>
    /// Creates a Subsonic response for a playlist represented as an album.
    /// Playlists appear as albums with genre "Playlist".
    /// </summary>
    /// <summary>
    /// Creates a getPlaylist response for an external playlist, its tracks as entries.
    /// </summary>
    public IActionResult CreatePlaylistResponse(string format, ExternalPlaylist playlist, List<Song> tracks)
    {
        var duration = tracks.Sum(s => s.Duration ?? 0);
        var created = (playlist.CreatedDate ?? DateTime.UtcNow).ToUniversalTime().ToString("o");
        var owner = playlist.CuratorName ?? PlaylistCurator.ArtistName(playlist);

        if (format == "json")
        {
            return CreateJsonResponse(new
            {
                status = "ok",
                version = SubsonicVersion,
                playlist = new
                {
                    id = playlist.Id,
                    name = playlist.Name,
                    comment = playlist.Description ?? "",
                    owner,
                    @public = true,
                    songCount = tracks.Count,
                    duration,
                    created,
                    changed = created,
                    coverArt = playlist.Id,
                    entry = tracks.Select(s => ConvertSongToJson(s)).ToList()
                }
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var playlistElement = new XElement(ns + "playlist",
            new XAttribute("id", playlist.Id),
            new XAttribute("name", playlist.Name),
            new XAttribute("owner", owner),
            new XAttribute("public", "true"),
            new XAttribute("songCount", tracks.Count),
            new XAttribute("duration", duration),
            new XAttribute("created", created),
            new XAttribute("changed", created),
            new XAttribute("coverArt", playlist.Id));
        if (!string.IsNullOrEmpty(playlist.Description))
        {
            playlistElement.Add(new XAttribute("comment", playlist.Description));
        }
        foreach (var song in tracks)
        {
            var entry = ConvertSongToXml(song, ns);
            entry.Name = ns + "entry";
            playlistElement.Add(entry);
        }

        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                playlistElement));
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    public IActionResult CreatePlaylistAsAlbumResponse(string format, ExternalPlaylist playlist, List<Song> tracks)
    {
        var totalDuration = tracks.Sum(s => s.Duration ?? 0);
        
        var artistName = PlaylistCurator.ArtistName(playlist);
        var artistId = PlaylistCurator.ArtistId(playlist);
        
        if (format == "json")
        {
            return CreateJsonResponse(new 
            { 
                status = "ok", 
                version = SubsonicVersion,
                album = new
                {
                    id = playlist.Id,
                    name = playlist.Name,
                    artist = artistName,
                    artistId = artistId,
                    coverArt = playlist.Id,
                    songCount = tracks.Count,
                    duration = totalDuration,
                    year = playlist.CreatedDate?.Year ?? 0,
                    genre = "Playlist",
                    isCompilation = false,
                    isExternal = true,
                    displayArtist = artistName,
                    created = playlist.CreatedDate.HasValue ? playlist.CreatedDate.Value.ToUniversalTime().ToString("o") : System.DateTime.UtcNow.ToString("o"),
                    song = tracks.Select(s => {
                        var songJson = ConvertSongToJson(s);
                        songJson["albumId"] = playlist.Id;
                        songJson["parent"] = playlist.Id;
                        return songJson;
                    }).ToList()
                }
            });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var albumElement = new XElement(ns + "album",
            new XAttribute("id", playlist.Id),
            new XAttribute("name", playlist.Name),
            new XAttribute("artist", artistName),
            new XAttribute("artistId", artistId),
            new XAttribute("songCount", tracks.Count),
            new XAttribute("duration", totalDuration),
            new XAttribute("genre", "Playlist"),
            new XAttribute("coverArt", playlist.Id),
            new XAttribute("isExternal", "true"),
            new XAttribute("displayArtist", artistName),
            new XAttribute("created", playlist.CreatedDate.HasValue ? playlist.CreatedDate.Value.ToUniversalTime().ToString("o") : System.DateTime.UtcNow.ToString("o"))
        );
        
        if (playlist.CreatedDate.HasValue)
        {
            albumElement.Add(new XAttribute("year", playlist.CreatedDate.Value.Year));
        }
        
        // Add songs
        foreach (var song in tracks)
        {
            var songXml = ConvertSongToXml(song, ns, playlist.Id);
            songXml.SetAttributeValue("albumId", playlist.Id);
            songXml.SetAttributeValue("parent", playlist.Id);
            albumElement.Add(songXml);
        }
        
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                albumElement
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a Subsonic response containing an artist with albums.
    /// </summary>
    public IActionResult CreateArtistResponse(string format, Artist artist, List<Album> albums,
        IReadOnlyList<object>? ownedAlbums = null)
    {
        ownedAlbums ??= [];
        if (format == "json")
        {
            var artistJson = new Dictionary<string, object?>
            {
                ["id"] = artist.Id,
                ["name"] = artist.Name,
                ["coverArt"] = artist.Id,
                ["albumCount"] = ownedAlbums.Count + albums.Count,
                ["artistImageUrl"] = artist.ImageUrl,
                ["album"] = ownedAlbums.Concat(albums.Select(ConvertAlbumToJson)).ToList()
            };
            if (artist.Starred != null)
            {
                artistJson["starred"] = artist.Starred;
            }

            return CreateJsonResponse(new 
            { 
                status = "ok", 
                version = SubsonicVersion,
                artist = artistJson
            });
        }
        
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + "artist",
                    new XAttribute("id", artist.Id),
                    new XAttribute("name", artist.Name),
                    new XAttribute("coverArt", artist.Id),
                    new XAttribute("albumCount", ownedAlbums.Count + albums.Count),
                    artist.Starred == null ? null : new XAttribute("starred", artist.Starred),
                    ownedAlbums,
                    albums.Select(a => ConvertAlbumToXml(a, ns))
                )
            )
        );
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a response holding a list of songs under the given element (e.g. similarSongs).
    /// </summary>
    public IActionResult CreateSongListResponse(string format, string elementName, List<Song> songs)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = SubsonicVersion,
                [elementName] = new { song = songs.Select(ConvertSongToJson).ToList() }
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        return CreateXmlResponse(new XElement(ns + elementName, songs.Select(s => ConvertSongToXml(s, ns))));
    }

    /// <summary>
    /// Creates an artistInfo (or artistInfo2) response that only lists similar artists.
    /// </summary>
    public IActionResult CreateArtistInfoResponse(string format, string elementName, List<Artist> similarArtists)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = SubsonicVersion,
                [elementName] = new { similarArtist = similarArtists.Select(ConvertArtistToJson).ToList() }
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        return CreateXmlResponse(new XElement(ns + elementName, similarArtists.Select(a => ConvertSimilarArtistToXml(a, ns))));
    }

    /// <summary>
    /// An artist as an artistInfo element lists it among its similar artists.
    /// </summary>
    public XElement ConvertSimilarArtistToXml(Artist artist, XNamespace ns)
    {
        var element = ConvertArtistToXml(artist, ns);
        element.Name = ns + "similarArtist";
        return element;
    }

    private static IActionResult CreateXmlResponse(XElement content)
    {
        var doc = new XDocument(
            new XElement(content.Name.Namespace + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                content));
        return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Creates a JSON Subsonic response with "subsonic-response" key (with hyphen).
    /// </summary>
    public IActionResult CreateJsonResponse(object responseContent)
    {
        var response = new Dictionary<string, object>
        {
            ["subsonic-response"] = responseContent
        };
        return new JsonResult(response);
    }

    /// <summary>
    /// Converts a Song domain model to Subsonic JSON format.
    /// </summary>
    public Dictionary<string, object> ConvertSongToJson(Song song)
    {
        var (suffix, contentType, bitRate) = GetSuffixContentTypeAndBitrate(song);

        long size = 0;
        string? created = null;
        try
        {
            if (!string.IsNullOrEmpty(song.LocalPath) && System.IO.File.Exists(song.LocalPath))
            {
                var fi = new System.IO.FileInfo(song.LocalPath);
                size = fi.Length;
                created = fi.LastWriteTimeUtc.ToString("o");
            }
            else if (!string.IsNullOrEmpty(song.ReleaseDate))
            {
                if (System.DateTime.TryParse(song.ReleaseDate, out var dt))
                {
                    created = dt.ToUniversalTime().ToString("o");
                }
            }
        }
        catch (System.IO.IOException)
        {
            // best effort: ignore file I/O errors when determining size/created
        }
        catch (System.UnauthorizedAccessException)
        {
            // best effort: ignore permission issues when determining size/created
        }

        if (size == 0 && (song.Duration ?? 0) > 0 && bitRate > 0)
        {
            // size (bytes) = bitRate (kbps) * 125 (bytes/sec per kbps) * duration (sec)
            size = (long)bitRate * 125L * (long)(song.Duration ?? 0);
        }

        string songId = $"ext-{song.ExternalProvider}-song-{song.ExternalId}";

        var result = new Dictionary<string, object>
        {
            ["id"] = songId,
            ["parent"] = song.AlbumId ?? "",
            ["isDir"] = false,
            ["title"] = song.Title,
            ["album"] = song.Album ?? "",
            ["artist"] = song.Artist ?? "",
            ["albumId"] = song.AlbumId ?? "",
            ["artistId"] = song.ArtistId ?? "",
            ["artists"] = song.Artists.Select(a => new Dictionary<string, object>
            {
                ["id"] = a.Id,
                ["name"] = a.Name
            }).ToList(),
            ["duration"] = song.Duration ?? 0,
            ["track"] = song.Track ?? 0,
            ["discNumber"] = song.DiscNumber ?? 1,
            ["year"] = song.Year ?? 0,
            ["suffix"] = suffix,
            ["contentType"] = contentType,
            ["bitRate"] = bitRate,
            ["size"] = size,
            ["type"] = "music",
            ["isVideo"] = false,
            ["isExternal"] = !song.IsLocal,
            ["displayArtist"] = song.Artist ?? "",
            ["displayAlbumArtist"] = song.Artist ?? "",
            ["displayComposer"] = ""
        };

        if (!string.IsNullOrWhiteSpace(song.Isrc)) result["isrc"] = new[] { song.Isrc };
        // "clean" means an edited version; a non-explicit flag does not establish one.
        if (song.IsExplicit == true) result["explicitStatus"] = "explicit";

        // Only include coverArt if the song has a cover URL (avoids broken images for songs without covers)
        if (song.IsLocal || !string.IsNullOrEmpty(song.CoverArtUrl))
        {
            result["coverArt"] = songId;
        }

        if (created != null)
        {
            result["created"] = created;
        }

        return result;
    }

    /// <summary>
    /// Converts an Album domain model to Subsonic JSON format.
    /// </summary>
    public object ConvertAlbumToJson(Album album)
    {
        var result = new Dictionary<string, object>
        {
            ["id"] = album.Id,
            ["name"] = album.Title,
            ["artist"] = album.Artist ?? "",
            ["artistId"] = album.ArtistId ?? "",
            ["songCount"] = album.SongCount ?? 0,
            ["duration"] = album.Songs?.Sum(s => s.Duration ?? 0) ?? 0,
            ["created"] = System.DateTime.UtcNow.ToString("o"),
            ["isExternal"] = !album.IsLocal,
            ["displayArtist"] = album.Artist ?? "",
            ["releaseTypes"] = album.ReleaseType != null ? new List<string> { album.ReleaseType } : new List<string>(),
        };

        if (album.Year.HasValue) result["year"] = album.Year.Value;

        // Only include coverArt if the album has a cover URL (avoids broken images)
        if (album.IsLocal || !string.IsNullOrEmpty(album.CoverArtUrl))
        {
            result["coverArt"] = album.Id;
        }

        return result;
    }

    /// <summary>
    /// Converts an Artist domain model to Subsonic JSON format.
    /// </summary>
    public object ConvertArtistToJson(Artist artist)
    {
        var result = new Dictionary<string, object>
        {
            ["id"] = artist.Id,
            ["name"] = artist.Name,
            ["albumCount"] = artist.AlbumCount ?? 0,
            ["isExternal"] = !artist.IsLocal
        };

        // Only include coverArt if the artist has an image URL (avoids broken images)
        if (artist.IsLocal || !string.IsNullOrEmpty(artist.ImageUrl))
        {
            result["coverArt"] = artist.Id;
        }

        return result;
    }

    /// <summary>
    /// Converts a Song domain model to Subsonic XML format.
    /// Includes attributes Amperfy expects: albumId/parent, artistId, size, created, suffix, contentType, bitRate.
    /// </summary>
    public XElement ConvertSongToXml(Song song, XNamespace ns, string? parentAlbumId = null)
    {
        // albumId/parent prefer explicit Song.AlbumId, otherwise fall back to provided parentAlbumId
        var albumId = song.AlbumId ?? parentAlbumId ?? string.Empty;

        long size = 0;
        string? created = null;
        try
        {
            // If we have a local path, try to get file size & last write time
            if (!string.IsNullOrEmpty(song.LocalPath) && System.IO.File.Exists(song.LocalPath))
            {
                var fi = new System.IO.FileInfo(song.LocalPath);
                size = fi.Length;
                created = fi.LastWriteTimeUtc.ToString("o");
            }
            else if (!string.IsNullOrEmpty(song.ReleaseDate))
            {
                if (System.DateTime.TryParse(song.ReleaseDate, out var dt))
                {
                    created = dt.ToUniversalTime().ToString("o");
                }
            }
        }
        catch {
            // Best-effort: ignore filesystem errors
        }

        // Determine suffix, contentType and bit rate (kbps), and estimate size if missing
        var (suffix, contentType, bitRate) = GetSuffixContentTypeAndBitrate(song);
        if (size == 0 && (song.Duration ?? 0) > 0 && bitRate > 0)
        {
            // size (bytes) = bitRate (kbps) * 125 (bytes/sec per kbps) * duration (sec)
            var duration = (long)(song.Duration ?? 0);
            size = (long)bitRate * 125L * duration;
        }

        string songId = $"ext-{song.ExternalProvider}-song-{song.ExternalId}";

        var songElement = new XElement(ns + "song",
            new XAttribute("id", songId),
            new XAttribute("title", song.Title),
            new XAttribute("album", song.Album ?? ""),
            new XAttribute("albumId", albumId),
            new XAttribute("parent", albumId),
            new XAttribute("artist", song.Artist ?? ""),
            new XAttribute("duration", song.Duration ?? 0),
            new XAttribute("track", song.Track ?? 0),
            new XAttribute("discNumber", song.DiscNumber ?? 1),
            new XAttribute("year", song.Year ?? 0),
            new XAttribute("suffix", suffix),
            new XAttribute("contentType", contentType),
            new XAttribute("type", "music"),
            new XAttribute("isVideo", "false"),
            new XAttribute("bitRate", bitRate),
            new XAttribute("size", size),
            new XAttribute("isDir", "false"),
            new XAttribute("isExternal", (!song.IsLocal).ToString().ToLower()),
            new XAttribute("displayArtist", song.Artist ?? ""),
            new XAttribute("displayAlbumArtist", song.Artist ?? ""),
            new XAttribute("displayComposer", "")
        );

        // OpenSubsonic multi-artist support: one <artists> element per performing artist
        foreach (var a in song.Artists)
        {
            songElement.Add(new XElement(ns + "artists",
                new XAttribute("id", a.Id),
                new XAttribute("name", a.Name)));
        }

        // Only include coverArt if the song has a cover URL (avoids broken images for songs without covers)
        if (song.IsLocal || !string.IsNullOrEmpty(song.CoverArtUrl))
        {
            songElement.Add(new XAttribute("coverArt", songId));
        }

        if (!string.IsNullOrEmpty(song.ArtistId))
        {
            songElement.Add(new XAttribute("artistId", song.ArtistId));
        }

        if (!string.IsNullOrEmpty(created))
        {
            songElement.Add(new XAttribute("created", created));
        }

        if (!string.IsNullOrWhiteSpace(song.Isrc)) songElement.Add(new XElement(ns + "isrc", song.Isrc));
        if (song.IsExplicit == true)
            songElement.Add(new XAttribute("explicitStatus", "explicit"));
        return songElement;
    }

    /// <summary>
    /// Converts an Album domain model to Subsonic XML format.
    /// Includes songCount (based on actual track list when available) and total duration.
    /// </summary>
    public XElement ConvertAlbumToXml(Album album, XNamespace ns)
    {
        var totalDuration = album.Songs?.Sum(s => s.Duration ?? 0) ?? 0;
        var element = new XElement(ns + "album",
            new XAttribute("id", album.Id),
            new XAttribute("name", album.Title),
            new XAttribute("artist", album.Artist ?? ""),
            new XAttribute("artistId", album.ArtistId ?? string.Empty),
            new XAttribute("songCount", album.Songs?.Count > 0 ? album.Songs.Count : album.SongCount ?? 0),
            new XAttribute("duration", totalDuration),
            new XAttribute("created", System.DateTime.UtcNow.ToString("o")),
            new XAttribute("isExternal", (!album.IsLocal).ToString().ToLower()),
            new XAttribute("displayArtist", album.Artist ?? "")
        );

        if (album.Year.HasValue) element.Add(new XAttribute("year", album.Year.Value));

        // Only include coverArt if the album has a cover URL (avoids broken images)
        if (album.IsLocal || !string.IsNullOrEmpty(album.CoverArtUrl))
        {
            element.Add(new XAttribute("coverArt", album.Id));
        }

        if (!string.IsNullOrEmpty(album.Genre))
        {
            element.Add(new XAttribute("genre", album.Genre));
        }

        return element;
    }

    /// <summary>
    /// Converts an Artist domain model to Subsonic XML format.
    /// </summary>
    public XElement ConvertArtistToXml(Artist artist, XNamespace ns)
    {
        var element = new XElement(ns + "artist",
            new XAttribute("id", artist.Id),
            new XAttribute("name", artist.Name),
            new XAttribute("albumCount", artist.AlbumCount ?? 0),
            new XAttribute("isExternal", (!artist.IsLocal).ToString().ToLower())
        );

        // Only include coverArt if the artist has an image URL (avoids broken images)
        if (artist.IsLocal || !string.IsNullOrEmpty(artist.ImageUrl))
        {
            element.Add(new XAttribute("coverArt", artist.Id));
        }

        return element;
    }

    /// <summary>
    /// Converts a Subsonic JSON element to a dictionary.
    /// </summary>
    public object ConvertSubsonicJsonElement(JsonElement element, bool isLocal)
    {
        var dict = new Dictionary<string, object>();
        foreach (var prop in element.EnumerateObject())
        {
            dict[prop.Name] = ConvertJsonValue(prop.Value);
        }
        dict["isExternal"] = !isLocal;
        return dict;
    }

    /// <summary>
    /// Converts a Subsonic XML element.
    /// </summary>
    public XElement ConvertSubsonicXmlElement(XElement element, string type)
    {
        var newElement = new XElement(element);
        newElement.SetAttributeValue("isExternal", "false");
        return newElement;
    }

    /// <summary>
    /// Creates an OpenSubsonic transcodeDecision response indicating direct-play is possible.
    /// Format info is derived from the song's local file (if present) or defaults to mp3.
    /// Pass the request scheme ("http"/"https") so the client gets the right protocol.
    /// Passing a null song yields a safe best-effort response (mp3, 128kbps).
    /// </summary>
    public IActionResult CreateTranscodeDecisionResponse(Song? song, string protocol)
    {
        string container = "mp3";
        string codec = "mp3";
        int bitRate = 128;
        if (song != null)
        {
            var (suffix, _, br) = GetSuffixContentTypeAndBitrate(song);
            container = suffix;
            bitRate = br > 0 ? br : 128;
            // A downloaded .m4a is assumed to hold AAC; its extension can't tell FLAC-in-MP4 apart.
            codec = string.IsNullOrEmpty(song.LocalPath) && !song.IsLocal && song.ExpectedFormat is { } expected
                ? expected.Codec
                : suffix == "m4a" ? "aac" : suffix;
        }

        return CreateJsonResponse(new
        {
            status = "ok",
            version = SubsonicVersion,
            openSubsonic = true,
            transcodeDecision = new
            {
                canDirectPlay = true,
                canTranscode = false,
                sourceStream = new
                {
                    protocol,
                    container,
                    codec,
                    audioChannels = 2,
                    audioBitrate = bitRate * 1000
                }
            }
        });
    }

    /// <summary>
    /// Determines the file suffix, MIME content type, and bitrate based on the song's provider and local path.
    /// Supports FLAC, M4A (AAC), and MP3 formats for local files, and provider-specific formats for external files.
    /// </summary>
    private static (string suffix, string contentType, int bitRate) GetSuffixContentTypeAndBitrate(Song song)
    {
        // For cached/downloaded files, determine format from file extension
        if (!string.IsNullOrEmpty(song.LocalPath))
        {
            var extension = Path.GetExtension(song.LocalPath).ToLowerInvariant();
            return extension switch
            {
                ".flac" => ("flac", "audio/flac", 1411),
                ".m4a" => ("m4a", "audio/mp4", 320),
                ".mp3" => ("mp3", "audio/mpeg", 320),
                ".aac" => ("aac", "audio/aac", 256),
                _ => ("mp3", "audio/mpeg", 128)
            };
        }

        // For local library files without path info
        if (song.IsLocal)
        {
            return ("mp3", "audio/mpeg", 128);
        }

        // Not downloaded yet: what the provider is expected to deliver. Clients size their
        // buffers and pick a decoder from this, so a FLAC stream announced as 128 kbps MP3
        // starts choppy.
        if (song.ExpectedFormat is { } expected)
        {
            return (expected.Suffix, expected.ContentType, expected.BitRate);
        }

        // Providers that cannot tell
        return ("mp3", "audio/mpeg", 128);
    }

    private object ConvertJsonValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.TryGetInt32(out var i) ? i : value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Array => value.EnumerateArray().Select(ConvertJsonValue).ToList(),
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonValue(p.Value)),
            JsonValueKind.Null => null!,
            _ => value.ToString()
        };
    }
}
