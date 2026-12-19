using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.AppleMusic;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>
/// Metadata service backed by the Apple Music catalog, read through alacarte.
/// </summary>
public class AppleMusicMetadataService : IMusicMetadataService
{
    public const string ProviderName = "applemusic";

    // music.apple.com/fr/playlist/some-name/pl.u-abc123, the name part being optional
    private static readonly Regex PlaylistPath = new(@"^/[a-z]{2}/playlist/(?:[^/]+/)?(pl\.[\w.-]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly AlacarteClient _client;
    private readonly SubsonicSettings _subsonicSettings;

    public AppleMusicMetadataService(AlacarteClient client, IOptions<SubsonicSettings> subsonicSettings)
    {
        _client = client;
        _subsonicSettings = subsonicSettings.Value;
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
        => MapSongs((await _client.SearchAsync(query, limit, 0, 0, 0))?.Songs);

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
        => (await _client.SearchAsync(query, 0, limit, 0, 0))?.Albums?.Select(MapAlbum).ToList() ?? [];

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
        => (await _client.SearchAsync(query, 0, 0, limit, 0))?.Artists?.Select(MapArtist).ToList() ?? [];

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var result = await _client.SearchAsync(query, songLimit, albumLimit, artistLimit, 0);
        return new SearchResult
        {
            Songs = MapSongs(result?.Songs),
            Albums = result?.Albums?.Select(MapAlbum).ToList() ?? [],
            Artists = result?.Artists?.Select(MapArtist).ToList() ?? []
        };
    }

    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var song = await _client.GetSongAsync(externalId);
        return song is null ? null : MapSong(song);
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var album = await _client.GetAlbumAsync(externalId);
        if (album is null) return null;

        var mapped = MapAlbum(album);
        mapped.Songs = (album.Tracks ?? []).Select(t => MapSong(t, album)).Where(ShouldIncludeSong).ToList();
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
        return artist?.Albums?.Select(MapAlbum).ToList() ?? [];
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

        var songs = MapSongs((await _client.GetPlaylistAsync(externalId))?.Tracks);

        // Playlist order, not the track's position on its own album
        for (var i = 0; i < songs.Count; i++)
        {
            songs[i].Track = i + 1;
        }
        return songs;
    }

    public async Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link)
    {
        if (!link.Host.Equals("music.apple.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = PlaylistPath.Match(link.AbsolutePath);
        return match.Success ? await GetPlaylistAsync(ProviderName, match.Groups[1].Value) : null;
    }

    private List<Song> MapSongs(List<AppleMusicSong>? songs)
        => songs?.Select(s => MapSong(s)).Where(ShouldIncludeSong).ToList() ?? [];

    private bool ShouldIncludeSong(Song song) => _subsonicSettings.ExplicitFilter switch
    {
        ExplicitFilter.CleanOnly => song.ExplicitContentLyrics != 1,
        _ => true
    };

    private Song MapSong(AppleMusicSong song, AppleMusicAlbum? album = null)
    {
        var artistId = song.ArtistId ?? album?.ArtistId;
        var artist = new Artist
        {
            Id = artistId is null ? "" : BuildId("artist", artistId),
            Name = song.Artist,
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = artistId
        };

        return new Song
        {
            Title = song.Title,
            Artist = song.Artist,
            ArtistId = artistId is null ? null : artist.Id,
            Artists = string.IsNullOrEmpty(song.Artist) ? [] : [artist],
            Album = album?.Title ?? song.Album,
            AlbumId = (album?.Id ?? song.AlbumId) is { } albumId ? BuildId("album", albumId) : null,
            AlbumArtist = song.AlbumArtist ?? album?.Artist,
            Duration = song.DurationMs is { } ms ? (int)Math.Round(ms / 1000.0) : null,
            Track = song.Track,
            DiscNumber = song.Disc,
            TotalTracks = album?.TrackCount,
            Year = song.Year ?? album?.Year,
            ReleaseDate = song.ReleaseDate,
            ReleaseType = album?.ReleaseType,
            Genre = song.Genre ?? album?.Genre,
            Composer = song.Composer,
            Isrc = song.Isrc,
            Barcode = album?.Upc,
            Label = album?.Label,
            Copyright = album?.Copyright,
            CoverArtUrl = song.ArtworkUrl ?? album?.ArtworkUrl,
            CoverArtUrlLarge = song.ArtworkUrlLarge ?? album?.ArtworkUrlLarge,
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = song.Id,
            ExplicitContentLyrics = song.Explicit ? 1 : 0,
            ExpectedFormat = _client.ExpectedFormat
        };
    }

    private static Album MapAlbum(AppleMusicAlbum album) => new()
    {
        Id = BuildId("album", album.Id),
        Title = album.Title,
        Artist = album.Artist,
        ArtistId = album.ArtistId is null ? null : BuildId("artist", album.ArtistId),
        Year = album.Year,
        SongCount = album.TrackCount,
        ReleaseType = album.ReleaseType,
        Genre = album.Genre,
        CoverArtUrl = album.ArtworkUrl,
        CoverArtUrlLarge = album.ArtworkUrlLarge,
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = album.Id
    };

    private static Artist MapArtist(AppleMusicArtist artist) => new()
    {
        Id = BuildId("artist", artist.Id),
        Name = artist.Name,
        ImageUrl = artist.ArtworkUrl,
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = artist.Id
    };

    private static ExternalPlaylist MapPlaylist(AppleMusicPlaylist playlist) => new()
    {
        Id = PlaylistIdHelper.CreatePlaylistId(ProviderName, playlist.Id),
        Name = playlist.Name,
        Description = playlist.Description,
        CuratorName = playlist.Curator,
        Provider = ProviderName,
        ExternalId = playlist.Id,
        TrackCount = playlist.TrackCount ?? playlist.Tracks?.Count ?? 0,
        Duration = (int)((playlist.Tracks?.Sum(t => t.DurationMs ?? 0) ?? 0) / 1000),
        CoverUrl = playlist.ArtworkUrl
    };

    private static string BuildId(string type, string id) => $"ext-{ProviderName}-{type}-{id}";
}
