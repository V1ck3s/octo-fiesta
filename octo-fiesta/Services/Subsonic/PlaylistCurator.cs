using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Subsonic;

/// <summary>
/// A playlist is shown as an album whose artist is its curator, "🎵 {Source} {Curator}".
/// That artist has no page of its own, so opening it shows its name and nothing else.
/// </summary>
public static class PlaylistCurator
{
    private const string IdPrefix = "curator-";

    public static string ArtistName(ExternalPlaylist playlist)
    {
        var name = SourceLabel(playlist.Provider);
        return string.IsNullOrEmpty(playlist.CuratorName) ? name : $"{name} {playlist.CuratorName}";
    }

    public static string ArtistId(ExternalPlaylist playlist) =>
        $"{IdPrefix}{playlist.Provider.ToLowerInvariant()}-{playlist.CuratorName?.ToLowerInvariant().Replace(" ", "-") ?? "unknown"}";

    public static bool IsCuratorId(string id) => id.StartsWith(IdPrefix, StringComparison.Ordinal);

    /// <summary>The name a curator id stands for, as far as it tells: "curator-tidal-..." is "🎵 Tidal".</summary>
    public static string NameFromId(string id) => SourceLabel(id[IdPrefix.Length..].Split('-')[0]);

    private static string SourceLabel(string source) => source switch
    {
        "" => "🎵",
        "applemusic" => "🎵 Apple Music",
        "youtubemusic" => "🎵 YouTube Music",
        "netease" => "🎵 NetEase",
        _ => $"🎵 {char.ToUpper(source[0])}{source[1..]}"
    };
}
