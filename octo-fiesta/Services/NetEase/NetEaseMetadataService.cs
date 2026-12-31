using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.NetEase;

/// <summary>
/// Metadata service backed by the NetEase Cloud Music catalog, read without an account.
/// </summary>
public class NetEaseMetadataService : IMusicMetadataService
{
    private const int SongType = 1;
    private const int AlbumType = 10;
    private const int ArtistType = 100;
    private const int PlaylistType = 1000;

    // An artist's page lists fifty albums at a time
    private const int ArtistAlbumPageSize = 50;
    private const int MaxArtistAlbumPages = 40;
    private const int MaxPlaylistTracks = 1000;

    private readonly NetEaseClient _client;
    private readonly ILogger<NetEaseMetadataService> _logger;

    public NetEaseMetadataService(NetEaseClient client, ILogger<NetEaseMetadataService> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
    {
        var json = await _client.SearchAsync(query, SongType, limit);
        return NetEaseParser.ParseSongs(json?["result"]?["songs"]).Take(limit).ToList();
    }

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
    {
        var json = await _client.SearchAsync(query, AlbumType, limit);
        return NetEaseParser.ParseAlbums(json?["result"]?["albums"]).Take(limit).ToList();
    }

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
    {
        var json = await _client.SearchAsync(query, ArtistType, limit);
        return NetEaseParser.ParseArtists(json?["result"]?["artists"]).Take(limit).ToList();
    }

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var songs = songLimit > 0 ? SearchSongsAsync(query, songLimit) : Task.FromResult(new List<Song>());
        var albums = albumLimit > 0 ? SearchAlbumsAsync(query, albumLimit) : Task.FromResult(new List<Album>());
        var artists = artistLimit > 0 ? SearchArtistsAsync(query, artistLimit) : Task.FromResult(new List<Artist>());
        await Task.WhenAll(songs, albums, artists);

        return new SearchResult { Songs = await songs, Albums = await albums, Artists = await artists };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return null;

        var json = await _client.SongDetailAsync(externalId);
        return NetEaseParser.ParseSongs(json?["songs"]).FirstOrDefault();
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return null;

        var json = await _client.AlbumAsync(externalId);
        return NetEaseParser.ParseAlbum(json?["album"], json?["songs"]);
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return null;

        var json = await _client.ArtistAsync(externalId);
        return NetEaseParser.ParseArtist(json?["artist"]);
    }

    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return [];

        var albums = new List<Album>();
        for (var page = 0; page < MaxArtistAlbumPages; page++)
        {
            var json = await _client.ArtistAlbumsAsync(externalId, ArtistAlbumPageSize, albums.Count);
            var hotAlbums = json?["hotAlbums"] as JsonArray;
            if (hotAlbums == null || hotAlbums.Count == 0) break;

            albums.AddRange(NetEaseParser.ParseAlbums(hotAlbums));
            if (!NetEaseParser.Bool(json?["more"]) || hotAlbums.Count < ArtistAlbumPageSize) break;
        }

        return albums.DistinctBy(a => a.ExternalId).ToList();
    }

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
    {
        var json = await _client.SearchAsync(query, PlaylistType, limit);
        return NetEaseParser.ParsePlaylists(json?["result"]?["playlists"]).Take(limit).ToList();
    }

    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return null;

        var json = await _client.PlaylistAsync(externalId);
        return NetEaseParser.ParsePlaylist(json?["playlist"]);
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (externalProvider != NetEaseParser.ProviderName) return [];

        var json = await _client.PlaylistAsync(externalId);
        var playlist = json?["playlist"];
        if (playlist == null) return [];

        var tracks = playlist["tracks"] as JsonArray;
        var trackCount = NetEaseParser.Int(playlist["trackCount"]) ?? 0;
        if (trackCount > MaxPlaylistTracks)
        {
            _logger.LogWarning("NetEase playlist {PlaylistId} holds {Count} tracks, keeping the first {Max}",
                externalId, trackCount, MaxPlaylistTracks);
        }

        if (tracks == null || tracks.Count < trackCount)
        {
            // The detail page lists fewer tracks than the playlist holds once it is long
            var full = await _client.PlaylistTracksAsync(externalId, Math.Min(trackCount, MaxPlaylistTracks));
            if (full?["songs"] is JsonArray songs && songs.Count > 0)
            {
                tracks = songs;
            }
        }

        var playlistId = PlaylistIdHelper.CreatePlaylistId(NetEaseParser.ProviderName, externalId);
        var playlistName = NetEaseParser.Str(playlist["name"]) ?? string.Empty;
        var list = NetEaseParser.ParseSongs(tracks);

        // Playlist order, not the track's position on its own album
        for (var i = 0; i < list.Count; i++)
        {
            list[i].Track = i + 1;
            list[i].Album = playlistName;
            list[i].AlbumId = playlistId;
        }
        return list;
    }

    /// <summary>
    /// A playlist from a music.163.com link, whose id sits in the query or after the #/.
    /// </summary>
    public async Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link)
    {
        if (!link.Host.EndsWith("music.163.com", StringComparison.OrdinalIgnoreCase)) return null;

        var match = Regex.Match(link.OriginalString, @"playlist[^?]*\?[^#]*\bid=(\d+)", RegexOptions.IgnoreCase);
        return match.Success ? await GetPlaylistAsync(NetEaseParser.ProviderName, match.Groups[1].Value) : null;
    }
}
