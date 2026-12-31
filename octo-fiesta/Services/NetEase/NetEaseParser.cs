using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.NetEase;

/// <summary>
/// Maps the NetEase Cloud Music API's answers to octo-fiesta's models. Search results and song
/// details name the same fields differently, so the reader accepts both spellings.
/// </summary>
internal static class NetEaseParser
{
    public const string ProviderName = "netease";
    public const string AlbumPrefix = $"ext-{ProviderName}-album-";
    public const string ArtistPrefix = $"ext-{ProviderName}-artist-";

    private const int CoverSize = 600;
    private const int LargeCoverSize = 1200;

    public static List<Song> ParseSongs(JsonNode? items)
        => (items as JsonArray ?? new JsonArray()).Select(ParseSong).OfType<Song>().ToList();

    public static Song? ParseSong(JsonNode? item)
    {
        var id = Str(item?["id"]);
        var title = Str(item?["name"]);
        if (id == null || title == null) return null;

        var artists = ParseArtists(item?["ar"] ?? item?["artists"]);
        var album = item?["al"] ?? item?["album"];
        var albumId = Str(album?["id"]);
        var duration = Long(item?["dt"] ?? item?["duration"]);
        var releaseMs = Long(album?["publishTime"]) ?? Long(item?["publishTime"]);

        return new Song
        {
            Title = title,
            Artist = artists.FirstOrDefault()?.Name ?? string.Empty,
            ArtistId = artists.FirstOrDefault()?.Id,
            Artists = artists,
            Album = Str(album?["name"]) ?? string.Empty,
            AlbumId = albumId == null ? null : AlbumPrefix + albumId,
            Duration = duration == null ? null : (int)(duration.Value / 1000),
            Track = Int(item?["no"]),
            DiscNumber = Int(item?["cd"]),
            TotalTracks = Int(album?["size"]),
            Year = Year(releaseMs),
            ReleaseDate = ReleaseDate(releaseMs),
            CoverArtUrl = Cover(Str(album?["picUrl"]), CoverSize),
            CoverArtUrlLarge = Cover(Str(album?["picUrl"]), LargeCoverSize),
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = id,
            ExpectedFormat = NetEaseDownloadService.ExpectedFormat
        };
    }

    public static List<Artist> ParseArtists(JsonNode? items)
        => (items as JsonArray ?? new JsonArray()).Select(ParseArtist).OfType<Artist>().ToList();

    public static Artist? ParseArtist(JsonNode? item)
    {
        var id = Str(item?["id"]);
        var name = Str(item?["name"]);
        if (id == null || name == null) return null;

        var image = Str(item?["picUrl"]);
        if (string.IsNullOrWhiteSpace(image)) image = Str(item?["img1v1Url"]);

        return new Artist
        {
            Id = ArtistPrefix + id,
            Name = name,
            ImageUrl = Cover(image, CoverSize),
            AlbumCount = Int(item?["albumSize"]),
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = id
        };
    }

    public static List<Album> ParseAlbums(JsonNode? items)
        => (items as JsonArray ?? new JsonArray()).Select(a => ParseAlbum(a)).OfType<Album>().ToList();

    public static Album? ParseAlbum(JsonNode? item, JsonNode? songsNode = null)
    {
        var id = Str(item?["id"]);
        var title = Str(item?["name"]);
        if (id == null || title == null) return null;

        var artists = ParseArtists(item?["artists"] ?? item?["ar"]);
        var artist = artists.FirstOrDefault();
        var releaseMs = Long(item?["publishTime"]);
        var cover = Str(item?["picUrl"]);
        var album = new Album
        {
            Id = AlbumPrefix + id,
            Title = title,
            Artist = artist?.Name ?? string.Empty,
            ArtistId = artist?.Id,
            Year = Year(releaseMs),
            SongCount = Int(item?["size"]),
            ReleaseType = ReleaseType(Str(item?["type"])),
            CoverArtUrl = Cover(cover, CoverSize),
            CoverArtUrlLarge = Cover(cover, LargeCoverSize),
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = id
        };

        foreach (var song in ParseSongs(songsNode))
        {
            song.Album = album.Title;
            song.AlbumId = album.Id;
            song.AlbumArtist = album.Artist;
            song.ReleaseType = album.ReleaseType;
            song.TotalTracks = album.SongCount;
            song.Year ??= album.Year;
            song.CoverArtUrl ??= album.CoverArtUrl;
            song.CoverArtUrlLarge ??= album.CoverArtUrlLarge;
            album.Songs.Add(song);
        }

        return album;
    }

    public static List<ExternalPlaylist> ParsePlaylists(JsonNode? items)
        => (items as JsonArray ?? new JsonArray()).Select(ParsePlaylist).OfType<ExternalPlaylist>().ToList();

    public static ExternalPlaylist? ParsePlaylist(JsonNode? item)
    {
        var id = Str(item?["id"]);
        var name = Str(item?["name"]);
        if (id == null || name == null) return null;

        var created = Long(item?["createTime"]);
        return new ExternalPlaylist
        {
            Id = PlaylistIdHelper.CreatePlaylistId(ProviderName, id),
            Name = name,
            Description = Str(item?["description"]),
            CuratorName = Str(item?["creator"]?["nickname"]),
            Provider = ProviderName,
            ExternalId = id,
            TrackCount = Int(item?["trackCount"]) ?? 0,
            CoverUrl = Cover(Str(item?["coverImgUrl"]), CoverSize),
            CreatedDate = created == null ? null : DateTimeOffset.FromUnixTimeMilliseconds(created.Value).UtcDateTime
        };
    }

    /// <summary>
    /// NetEase's covers take a square size in their query string, and its URLs also come as http.
    /// </summary>
    public static string? Cover(string? url, int size)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
        return url.Contains('?') ? url : $"{url}?param={size}y{size}";
    }

    public static string? Str(JsonNode? node) => node?.GetValueKind() switch
    {
        null => null,
        JsonValueKind.String => node!.GetValue<string>(),
        JsonValueKind.Number => node!.ToJsonString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    public static long? Long(JsonNode? node) =>
        long.TryParse(Str(node), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    public static int? Int(JsonNode? node) =>
        int.TryParse(Str(node), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    public static bool Bool(JsonNode? node) => node?.GetValueKind() == JsonValueKind.True;

    private static int? Year(long? milliseconds) =>
        milliseconds == null ? null : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value).UtcDateTime.Year;

    private static string? ReleaseDate(long? milliseconds) =>
        milliseconds == null
            ? null
            : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? ReleaseType(string? type) => type switch
    {
        "专辑" => "album",
        "EP" => "ep",
        "单曲" => "single",
        _ => null
    };
}
