using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// Metadata service backed by the YouTube Music catalog, read without an account.
/// </summary>
public class YouTubeMusicMetadataService : IMusicMetadataService
{
    public const string ProviderName = YouTubeMusicParser.ProviderName;

    // The filters of YouTube Music's search page, one per kind of item
    private const string SongsFilter = "EgWKAQIIAWoKEAoQCRADEAQQBQ%3D%3D";
    private const string AlbumsFilter = "EgWKAQIYAWoKEAoQCRADEAQQBQ%3D%3D";
    private const string ArtistsFilter = "EgWKAQIgAWoKEAoQCRADEAQQBQ%3D%3D";
    private const string PlaylistsFilter = "EgeKAQQoAEABagoQChAJEAMQBBAF";

    // A playlist holds a hundred tracks per page
    private const int MaxPlaylistPages = 50;

    private readonly YouTubeMusicClient _client;
    private readonly SubsonicSettings _subsonicSettings;

    public YouTubeMusicMetadataService(YouTubeMusicClient client, IOptions<SubsonicSettings> subsonicSettings)
    {
        _client = client;
        _subsonicSettings = subsonicSettings.Value;
    }

    public async Task<List<Song>> SearchSongsAsync(string query, int limit = 20)
        => SearchItems(await _client.SearchAsync(query, SongsFilter), YouTubeMusicParser.ParseListSong)
            .Where(ShouldIncludeSong).Take(limit).ToList();

    public async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20)
        => SearchItems(await _client.SearchAsync(query, AlbumsFilter), YouTubeMusicParser.ParseSearchAlbum).Take(limit).ToList();

    public async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20)
        => SearchItems(await _client.SearchAsync(query, ArtistsFilter), YouTubeMusicParser.ParseSearchArtist).Take(limit).ToList();

    public async Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20)
    {
        var songs = songLimit > 0 ? SearchSongsAsync(query, songLimit) : Task.FromResult(new List<Song>());
        var albums = albumLimit > 0 ? SearchAlbumsAsync(query, albumLimit) : Task.FromResult(new List<Album>());
        var artists = artistLimit > 0 ? SearchArtistsAsync(query, artistLimit) : Task.FromResult(new List<Artist>());
        await Task.WhenAll(songs, albums, artists);

        return new SearchResult { Songs = await songs, Albums = await albums, Artists = await artists };
    }

    /// <summary>
    /// A song, completed with its place on its album when YouTube Music links one.
    /// </summary>
    public async Task<Song?> GetSongAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var songs = YouTubeMusicParser.ParsePanelSongs(await _client.NextAsync(externalId, null));
        var song = songs.FirstOrDefault(s => s.ExternalId == externalId);
        if (song == null) return null;

        var album = song.AlbumId == null ? null : await GetAlbumAsync(ProviderName, song.AlbumId[$"ext-{ProviderName}-album-".Length..]);
        var track = album?.Songs.FirstOrDefault(s => s.ExternalId == externalId)
                    ?? album?.Songs.FirstOrDefault(s => StringNormalizer.CreateComparisonKey(s.Title) == StringNormalizer.CreateComparisonKey(song.Title));
        if (album != null && track != null)
        {
            song.Track = track.Track;
            song.TotalTracks = track.TotalTracks;
            song.AlbumArtist = album.Artist;
            song.ReleaseType = album.ReleaseType;
            song.Year ??= album.Year;
            song.CoverArtUrl = album.CoverArtUrl;
            song.CoverArtUrlLarge = album.CoverArtUrlLarge;
        }
        return song;
    }

    public async Task<Album?> GetAlbumAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        var album = YouTubeMusicParser.ParseAlbumPage(await _client.BrowseAsync(externalId), externalId);
        if (album != null)
        {
            album.Songs = album.Songs.Where(ShouldIncludeSong).ToList();
        }
        return album;
    }

    public async Task<Artist?> GetArtistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        return (await GetArtistPageAsync(externalId))?.Artist;
    }

    /// <summary>
    /// The artist's albums, singles and EPs, each shelf read in full when the artist has more
    /// than it shows.
    /// </summary>
    public async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return [];

        var page = await GetArtistPageAsync(externalId);
        if (page == null) return [];

        var shelves = await Task.WhenAll(page.Releases.Select(async shelf =>
        {
            if (shelf.MoreBrowseId == null) return shelf.Albums;

            var discography = YouTubeMusicParser.ParseDiscography(
                await _client.BrowseAsync(shelf.MoreBrowseId, shelf.MoreParams), page.Artist);
            return discography.Count > 0 ? discography : shelf.Albums;
        }));

        return shelves.SelectMany(s => s).DistinctBy(a => a.ExternalId).ToList();
    }

    public async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20)
        => SearchItems(await _client.SearchAsync(query, PlaylistsFilter), YouTubeMusicParser.ParseSearchPlaylist).Take(limit).ToList();

    public async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return null;

        return YouTubeMusicParser.ParsePlaylistPage(await _client.BrowseAsync($"VL{externalId}"), externalId).Playlist;
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
    {
        if (externalProvider != ProviderName) return [];

        var (playlist, songs, continuation) = YouTubeMusicParser.ParsePlaylistPage(await _client.BrowseAsync($"VL{externalId}"), externalId);
        if (playlist == null) return [];

        for (var page = 1; continuation != null && page < MaxPlaylistPages; page++)
        {
            var (more, next) = YouTubeMusicParser.ParsePlaylistContinuation(await _client.ContinueAsync(continuation));
            songs.AddRange(more);
            continuation = more.Count > 0 ? next : null;
        }

        songs = songs.Where(ShouldIncludeSong).ToList();

        // Playlist order, not the track's position on its own album
        for (var i = 0; i < songs.Count; i++)
        {
            songs[i].Track = i + 1;
        }
        return songs;
    }

    /// <summary>
    /// A playlist from its music.youtube.com or youtube.com link, which names it in its "list" parameter.
    /// </summary>
    public async Task<ExternalPlaylist?> GetPlaylistByUrlAsync(Uri link)
    {
        var host = link.Host.ToLowerInvariant();
        if (host is not ("music.youtube.com" or "www.youtube.com" or "youtube.com" or "m.youtube.com"))
        {
            return null;
        }

        var list = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query).GetValueOrDefault("list").ToString();
        return string.IsNullOrEmpty(list) ? null : await GetPlaylistAsync(ProviderName, list);
    }

    public async Task<List<Artist>> GetSimilarArtistsAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != ProviderName) return [];

        return (await GetArtistPageAsync(externalId))?.SimilarArtists.Take(limit).ToList() ?? [];
    }

    /// <summary>
    /// The radio YouTube Music plays after a song, which it opens with the song itself.
    /// </summary>
    public async Task<List<Song>> GetSongRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != ProviderName) return [];

        return YouTubeMusicParser.ParsePanelSongs(await _client.NextAsync(externalId, $"RDAMVM{externalId}"))
            .Where(ShouldIncludeSong).Take(limit).ToList();
    }

    public async Task<List<Song>> GetArtistRadioAsync(string externalProvider, string externalId, int limit)
    {
        if (externalProvider != ProviderName) return [];

        var radio = (await GetArtistPageAsync(externalId))?.RadioPlaylistId;
        return radio == null
            ? []
            : YouTubeMusicParser.ParsePanelSongs(await _client.NextAsync(null, radio)).Where(ShouldIncludeSong).Take(limit).ToList();
    }

    private async Task<YouTubeMusicParser.ArtistPage?> GetArtistPageAsync(string browseId)
        => YouTubeMusicParser.ParseArtistPage(await _client.BrowseAsync(browseId), browseId);

    private static IEnumerable<T> SearchItems<T>(JsonNode? results, Func<JsonNode?, T?> parse) where T : class
        => YouTubeMusicParser.Find(results, "musicResponsiveListItemRenderer").Select(parse).OfType<T>();

    private bool ShouldIncludeSong(Song song) => _subsonicSettings.ExplicitFilter switch
    {
        ExplicitFilter.CleanOnly => song.ExplicitContentLyrics != 1,
        _ => true
    };
}
