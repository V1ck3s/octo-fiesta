namespace octo_fiesta.Models.AppleMusic;

// Shapes of alacarte's integration API (/api/integration/v1), read with the web JSON
// defaults. Artwork comes as ready URLs, 600px and 1400px wide.

public record AppleMusicSong(
    string Id,
    string Title,
    string Artist,
    string? ArtistId,
    string Album,
    string? AlbumId,
    string? AlbumArtist,
    int? Track,
    int? Disc,
    long? DurationMs,
    string? Isrc,
    int? Year,
    string? ReleaseDate,
    string? Genre,
    string? Composer,
    bool Explicit,
    string? ArtworkUrl,
    string? ArtworkUrlLarge);

public record AppleMusicAlbum(
    string Id,
    string Title,
    string Artist,
    string? ArtistId,
    int? Year,
    int? TrackCount,
    string? Genre,
    string? ReleaseType,
    string? Upc,
    string? Label,
    string? Copyright,
    string? ArtworkUrl,
    string? ArtworkUrlLarge,
    List<AppleMusicSong>? Tracks);

public record AppleMusicArtist(
    string Id,
    string Name,
    string? ArtworkUrl,
    List<AppleMusicAlbum>? Albums);

public record AppleMusicPlaylist(
    string Id,
    string Name,
    string? Curator,
    string? Description,
    int? TrackCount,
    string? ArtworkUrl,
    List<AppleMusicSong>? Tracks);

public record AppleMusicSearch(
    List<AppleMusicSong>? Songs,
    List<AppleMusicAlbum>? Albums,
    List<AppleMusicArtist>? Artists,
    List<AppleMusicPlaylist>? Playlists);

/// <param name="Status">"existing" when alacarte already had the file, "downloaded" otherwise</param>
/// <param name="Path">The file, relative to alacarte's music folder</param>
public record AlacarteEnsureResult(string Status, string Path);
