using Microsoft.Extensions.Options;
using octo_fiesta.Models.Bridge;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Bridge;

/// <summary>
/// Metadata service backed by a bridge (docs/bridge-provider.md).
/// </summary>
public class BridgeMetadataService : IMusicMetadataService
{
    public const string ProviderName = "bridge";

    private readonly BridgeClient _client;
    private readonly SubsonicSettings _subsonicSettings;

    public BridgeMetadataService(BridgeClient client, IOptions<SubsonicSettings> subsonicSettings)
    {
        _client = client;
        _subsonicSettings = subsonicSettings.Value;
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
        => (await SearchAllAsync(query, limit, 0, 0)).Songs;

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
        => (await SearchAllAsync(query, 0, limit, 0)).Albums;

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
        => (await SearchAllAsync(query, 0, 0, limit)).Artists;

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var found = await _client.SearchAsync(query, songLimit, albumLimit, artistLimit, 0);
        var format = found?.Songs is { Count: > 0 } ? await _client.GetExpectedFormatAsync() : null;
        return new SearchResult
        {
            Songs = MapSongs(found?.Songs, format),
            Albums = found?.Albums?.Select(a => MapAlbum(a)).ToList() ?? [],
            Artists = found?.Artists?.Select(MapArtist).ToList() ?? []
        };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var song = await _client.GetSongAsync(externalId);
        return song is null ? null : MapSong(song, await _client.GetExpectedFormatAsync());
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var album = await _client.GetAlbumAsync(externalId);
        if (album is null) return null;

        var format = await _client.GetExpectedFormatAsync();
        var mapped = MapAlbum(album);
        mapped.Songs = (album.Songs ?? []).Select(s => MapSong(s, format, album)).Where(ShouldIncludeSong).ToList();
        mapped.SongCount ??= mapped.Songs.Count;
        if (album.Songs is { Count: > 0 })
        {
            mapped.IsExplicit = album.Songs.Any(s => s.Explicit == true);
        }
        return mapped;
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var artist = await _client.GetArtistAsync(externalId);
        if (artist is null) return null;

        var mapped = MapArtist(artist);
        mapped.AlbumCount = artist.Albums?.Count;
        return mapped;
    }

    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return [];

        var artist = await _client.GetArtistAsync(externalId);
        return artist?.Albums?.Select(a => MapAlbum(a, artist)).ToList() ?? [];
    }

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
        => (await _client.SearchAsync(query, 0, 0, 0, limit))?.Playlists?.Select(MapPlaylist).ToList() ?? [];

    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var playlist = await _client.GetPlaylistAsync(externalId);
        return playlist is null ? null : MapPlaylist(playlist);
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return [];

        var songs = MapSongs((await _client.GetPlaylistAsync(externalId))?.Songs, await _client.GetExpectedFormatAsync());

        // Playlist order, not the track's position on its own album
        for (var i = 0; i < songs.Count; i++)
        {
            songs[i].Track = i + 1;
        }
        return songs;
    }

    public async Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != ProviderName) return [];

        return (await _client.GetSimilarArtistsAsync(externalId, limit)).Select(MapArtist).Take(limit).ToList();
    }

    public async Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != ProviderName) return [];

        return MapSongs(await _client.GetSongRadioAsync(externalId, limit), await _client.GetExpectedFormatAsync()).Take(limit).ToList();
    }

    private List<Song> MapSongs(List<BridgeSong>? songs, AudioFormat? format)
        => songs?.Select(s => MapSong(s, format)).Where(ShouldIncludeSong).ToList() ?? [];

    private bool ShouldIncludeSong(Song song) => _subsonicSettings.ExplicitFilter switch
    {
        ExplicitFilter.CleanOnly => song.ExplicitContentLyrics != 1,
        _ => true
    };

    internal static Song MapSong(BridgeSong song, AudioFormat? format, BridgeAlbum? album = null)
    {
        var artists = (song.Artists ?? []).Where(a => !string.IsNullOrEmpty(a.Name)).Select(MapArtistRef).ToList();
        var albumId = album?.Id ?? song.Album?.Id;
        var albumArtists = album?.Artists?.Where(a => !string.IsNullOrEmpty(a.Name)).Select(a => a.Name).ToList();
        return new Song
        {
            Title = song.Title,
            Artist = artists.FirstOrDefault()?.Name ?? "",
            ArtistId = artists.FirstOrDefault(a => a.ExternalId != null)?.Id,
            Artists = artists,
            Album = album?.Title ?? song.Album?.Title ?? "",
            AlbumId = string.IsNullOrEmpty(albumId) ? null : BuildId("album", albumId),
            AlbumArtist = albumArtists is { Count: > 0 } ? string.Join(", ", albumArtists) : null,
            Duration = song.Duration,
            Track = song.Track,
            DiscNumber = song.Disc,
            TotalTracks = album?.Songs?.Count ?? album?.SongCount,
            Year = song.Year ?? album?.Year,
            ReleaseType = ReleaseType(album?.Type),
            Isrc = string.IsNullOrWhiteSpace(song.Isrc) ? null : song.Isrc,
            CoverArtUrl = song.Cover ?? album?.Cover,
            CoverArtUrlLarge = song.Cover ?? album?.Cover,
            IsExplicit = song.Explicit,
            ExplicitContentLyrics = song.Explicit switch { true => 1, false => 0, null => null },
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = song.Id,
            ExpectedFormat = format
        };
    }

    /// <summary>
    /// An album, credited to <paramref name="owner"/> when it names no artist of its own (an artist's
    /// albums often do not).
    /// </summary>
    internal static Album MapAlbum(BridgeAlbum album, BridgeArtist? owner = null)
    {
        var artists = album.Artists is { Count: > 0 } named ? named : owner is null ? [] : [new BridgeArtistRef { Id = owner.Id, Name = owner.Name }];
        var first = artists.FirstOrDefault(a => !string.IsNullOrEmpty(a.Id));
        return new Album
        {
            Id = BuildId("album", album.Id),
            Title = album.Title,
            Artist = string.Join(", ", artists.Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n))),
            ArtistId = first is null ? null : BuildId("artist", first.Id),
            Year = album.Year,
            SongCount = album.SongCount ?? album.Songs?.Count,
            ReleaseType = ReleaseType(album.Type),
            CoverArtUrl = album.Cover,
            CoverArtUrlLarge = album.Cover,
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = album.Id
        };
    }

    internal static Artist MapArtist(BridgeArtist artist) => new()
    {
        Id = BuildId("artist", artist.Id),
        Name = artist.Name,
        ImageUrl = artist.Picture,
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = artist.Id
    };

    private static Artist MapArtistRef(BridgeArtistRef artist) => new()
    {
        Id = string.IsNullOrEmpty(artist.Id) ? "" : BuildId("artist", artist.Id),
        Name = artist.Name,
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = string.IsNullOrEmpty(artist.Id) ? null : artist.Id
    };

    internal static ExternalPlaylist MapPlaylist(BridgePlaylist playlist) => new()
    {
        Id = PlaylistIdHelper.CreatePlaylistId(ProviderName, playlist.Id),
        Name = playlist.Title,
        CuratorName = playlist.Owner,
        Provider = ProviderName,
        ExternalId = playlist.Id,
        TrackCount = playlist.SongCount ?? playlist.Songs?.Count ?? 0,
        Duration = playlist.Songs?.Sum(s => s.Duration ?? 0) ?? 0,
        CoverUrl = playlist.Cover
    };

    /// <summary>The release types octo-fiesta knows; another one is left out.</summary>
    private static string? ReleaseType(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "album" or "single" or "ep" or "compilation" => type.Trim().ToLowerInvariant(),
        _ => null
    };

    private static string BuildId(string type, string id) => $"ext-{ProviderName}-{type}-{id}";
}
