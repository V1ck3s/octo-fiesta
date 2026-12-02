namespace octo_fiesta.Models.Settings;

/// <summary>
/// Commands run after a download lands in permanent storage, bound from the "PostDownload"
/// section (environment variables PostDownload__*). Typical use: importing into beets.
/// </summary>
/// <remarks>
/// A command is split into arguments like a shell would (quotes and backslashes), but it
/// is not run through a shell. Placeholders such as {path} are replaced inside each
/// argument, so values with spaces or quotes are passed through intact. The same values
/// are exposed as OCTO_FIESTA_* environment variables, for scripts and <c>sh -c</c>.
/// Commands run one at a time, in the order the downloads completed.
/// </remarks>
public class PostDownloadSettings
{
    /// <summary>
    /// Command run after each track is downloaded (default: none).
    /// Placeholders: {path}, {dir}, {artist}, {albumArtist}, {album}, {title}, {track}, {disc},
    /// {year}, {provider}, {id}, {albumId}.
    /// Environment variable: PostDownload__TrackCommand
    /// </summary>
    public string? TrackCommand { get; set; }

    /// <summary>
    /// Command run once an album download completes (default: none): starring an album, or
    /// playing a track with DownloadMode=Album.
    /// Placeholders: {dir} (the album folder), {paths} (every track file of the album, one
    /// argument each, only as a whole argument), {artist}, {album}, {year}, {provider}, {albumId}.
    /// Environment variable: PostDownload__AlbumCommand
    /// </summary>
    public string? AlbumCommand { get; set; }

    /// <summary>
    /// Time a command may run before it is killed, in seconds (default: 600).
    /// Environment variable: PostDownload__TimeoutSeconds
    /// </summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Trigger another library scan after a command succeeds (default: false). The download
    /// itself already triggers one; enable this when the command moves or retags files and
    /// nothing else tells the Subsonic server. DisableLibraryScan still wins.
    /// Environment variable: PostDownload__RescanLibrary
    /// </summary>
    public bool RescanLibrary { get; set; }
}
