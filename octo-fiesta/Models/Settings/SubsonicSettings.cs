namespace octo_fiesta.Models.Settings;

/// <summary>
/// Download mode for tracks
/// </summary>
public enum DownloadMode
{
    /// <summary>
    /// Download only the requested track (default behavior)
    /// </summary>
    Track,
    
    /// <summary>
    /// When a track is played, download the entire album in background
    /// The requested track is downloaded first, then remaining tracks are queued
    /// </summary>
    Album
}

/// <summary>
/// What starring an external song or album does
/// </summary>
public enum StarMode
{
    /// <summary>
    /// Download it to the library (default behavior)
    /// </summary>
    Download,

    /// <summary>
    /// Download it, then add it to the Subsonic server's favorites once it is in the library
    /// </summary>
    DownloadAndFavorite
}

/// <summary>
/// Explicit content filter mode
/// </summary>
public enum ExplicitFilter
{
    /// <summary>
    /// Show all tracks (no filtering)
    /// </summary>
    All,
    
    /// <summary>
    /// Exclude clean/edited versions (explicit_content_lyrics == 3)
    /// Shows original explicit content and naturally clean content
    /// </summary>
    ExplicitOnly,
    
    /// <summary>
    /// Only show clean content (explicit_content_lyrics == 0 or 3)
    /// Excludes tracks with explicit_content_lyrics == 1
    /// </summary>
    CleanOnly,

    /// <summary>Rank explicit Qobuz search results first, retaining fallback results.</summary>
    PreferExplicit
}

/// <summary>
/// Which provider image is served as the cover of external albums and songs
/// </summary>
public enum CoverArtSize
{
    /// <summary>
    /// The provider's display-size image (500-640 px): light and quick to load
    /// </summary>
    Display,

    /// <summary>
    /// The largest image the provider has (1000 px and up; a Qobuz original can weigh several MB)
    /// </summary>
    Large
}

/// <summary>
/// Where the similar songs of an instant mix or a radio come from
/// </summary>
public enum SimilarSongsMode
{
    /// <summary>
    /// The library's songs and the provider's radio, one after the other (default behavior)
    /// </summary>
    Mixed,

    /// <summary>
    /// The provider's radio alone, in its own order. The library's songs are only used when the
    /// provider has no radio
    /// </summary>
    Provider,

    /// <summary>
    /// The library's songs alone, as the Subsonic server gives them
    /// </summary>
    Library
}

/// <summary>
/// Storage mode for downloaded tracks
/// </summary>
public enum StorageMode
{
    /// <summary>
    /// Files are permanently stored in the library and registered in the database
    /// </summary>
    Permanent,
    
    /// <summary>
    /// Files are stored in a temporary cache and automatically cleaned up
    /// Not registered in the database, no Navidrome scan triggered
    /// </summary>
    Cache
}

/// <summary>
/// Music service provider
/// </summary>
public enum MusicService
{
    /// <summary>
    /// Deezer music service
    /// </summary>
    Deezer,
    
    /// <summary>
    /// Qobuz music service
    /// </summary>
    Qobuz,
    
    /// <summary>
    /// Yandex music service
    /// </summary>
    Yandex,

    /// <summary>
    /// Tidal music service, using your own account through Tidal's official API
    /// </summary>
    Tidal,

    /// <summary>
    /// Apple Music, through an alacarte instance
    /// </summary>
    AppleMusic,

    /// <summary>
    /// YouTube Music, without an account
    /// </summary>
    YouTubeMusic
}

public class SubsonicSettings
{
    public string? Url { get; set; }

    /// <summary>
    /// Admin username for server-to-server actions that require admin privileges.
    /// Environment variable: SUBSONIC_ADMIN_USERNAME
    /// Both admin username and password has to be set to use it.
    /// If not set the user credentials will be used to perform server-to-server actions
    /// (this may cause problems if the user has no admin permissions on the navidrome server)
    /// </summary>
    public string? AdminUsername { get; set; }

    /// <summary>
    /// Admin password for server-to-server actions that require admin privileges.
    /// Environment variable: SUBSONIC_ADMIN_PASSWORD
    /// Both admin username and password has to be set to use it.
    /// If not set the user credentials will be used to perform server-to-server actions
    /// (this may cause problems if the user has no admin permissions on the navidrome server)
    /// </summary>
    public string? AdminPassword { get; set; }
    
    /// <summary>
    /// Explicit content filter mode (default: All)
    /// Environment variable: EXPLICIT_FILTER
    /// Values: "All", "ExplicitOnly", "CleanOnly", "PreferExplicit"
    /// PreferExplicit ranks Qobuz search results; other providers retain their default order.
    /// </summary>
    public ExplicitFilter ExplicitFilter { get; set; } = ExplicitFilter.All;
    
    /// <summary>
    /// Download mode for tracks (default: Track)
    /// Environment variable: DOWNLOAD_MODE
    /// Values: "Track" (download only played track), "Album" (download full album when playing a track)
    /// </summary>
    public DownloadMode DownloadMode { get; set; } = DownloadMode.Track;

    /// <summary>
    /// What starring an external song or album does (default: Download)
    /// Environment variable: STAR_MODE
    /// Values: "Download" (download it), "DownloadAndFavorite" (download it, then star it on the
    /// Subsonic server once it is in the library)
    /// </summary>
    public StarMode StarMode { get; set; } = StarMode.Download;
    
    /// <summary>
    /// Defines how many downloads can concurrently run (default: 1, max: 5).
    /// With StreamWhileDownloading, the track being played does not wait for a slot.
    /// Environment variable: MAX_CONCURRENT_DOWNLOADS
    /// </summary>
    public int MaxConcurrentDownloads { get; set; } = 1;

    public const int MaxConcurrentDownloadsLimit = 5;

    /// <summary>
    /// Seconds to wait between two background downloads, such as the rest of an album, a quality
    /// upgrade, a starred album or a playlist (default: 0, no pause). The track being played
    /// never waits for it.
    /// Environment variable: BACKGROUND_DOWNLOAD_PAUSE
    /// </summary>
    public int BackgroundDownloadPause { get; set; }

    /// <summary>
    /// Most background downloads started in an hour (default: 0, no limit). The track being
    /// played is not counted and never waits for it.
    /// Environment variable: BACKGROUND_DOWNLOADS_PER_HOUR
    /// </summary>
    public int BackgroundDownloadsPerHour { get; set; }

    /// <summary>
    /// Size of the covers served for external albums and songs (default: Display)
    /// Environment variable: COVER_ART_SIZE
    /// Values: "Display" (500-640 px), "Large" (the provider's largest image)
    /// Downloads always embed the largest image, whatever this says.
    /// </summary>
    public CoverArtSize CoverArtSize { get; set; } = CoverArtSize.Display;
    
    /// <summary>
    /// Music service to use (default: YouTubeMusic)
    /// Environment variable: MUSIC_SERVICE
    /// Values: "Deezer", "Qobuz", "Tidal", "Yandex", "AppleMusic", "YouTubeMusic"
    /// </summary>
    public MusicService MusicService { get; set; } = MusicService.YouTubeMusic;
    
    /// <summary>
    /// Storage mode for downloaded files (default: Permanent)
    /// Environment variable: STORAGE_MODE
    /// Values: "Permanent" (files saved to library), "Cache" (temporary files, auto-cleanup)
    /// </summary>
    public StorageMode StorageMode { get; set; } = StorageMode.Permanent;
    
    /// <summary>
    /// Cache duration in hours for Cache storage mode (default: 1)
    /// Environment variable: CACHE_DURATION_HOURS
    /// Files older than this duration will be automatically deleted
    /// Only applies when StorageMode is Cache
    /// </summary>
    public int CacheDurationHours { get; set; } = 1;
    
    /// <summary>
    /// Enable external playlist search and streaming (default: true)
    /// Environment variable: ENABLE_EXTERNAL_PLAYLISTS
    /// When enabled, users can search for playlists from the configured music provider
    /// Playlists appear as "albums" in search results with genre "Playlist"
    /// </summary>
    public bool EnableExternalPlaylists { get; set; } = true;
    
    /// <summary>
    /// Directory name for storing playlist .m3u files (default: "playlists")
    /// Environment variable: PLAYLISTS_DIRECTORY
    /// Relative to the music library root directory
    /// Playlist files will be stored in {MusicDirectory}/{PlaylistsDirectory}/
    /// </summary>
    public string PlaylistsDirectory { get; set; } = "playlists";
    
    /// <summary>
    /// Automatically re-download tracks when higher quality is available (default: false)
    /// Environment variable: AUTO_UPGRADE_QUALITY
    /// When enabled, if an existing track is MP3 and FLAC quality is now available,
    /// the track will be re-downloaded in FLAC
    /// </summary>
    public bool AutoUpgradeQuality { get; set; } = false;

    /// <summary>
    /// Play a track that is not downloaded yet while it downloads (default: false)
    /// Environment variable: STREAM_WHILE_DOWNLOADING
    /// Works with providers that announce the file size: Deezer, Qobuz, Yandex, and Tidal at LOSSLESS.
    /// The track being played then skips the MaxConcurrentDownloads queue, so skipping through
    /// tracks downloads them side by side. The file sent during the download, and for a while
    /// after it so seeking stays consistent, has no tags. A seek past what is downloaded waits
    /// for that part to arrive.
    /// </summary>
    public bool StreamWhileDownloading { get; set; } = false;

    /// <summary>
    /// Seconds of audio downloaded before playback of a track that is not downloaded yet
    /// starts (default: 3). Playback follows the download from then on; this head start
    /// keeps the beginning from stuttering while the provider connection gets up to speed.
    /// Only used with StreamWhileDownloading.
    /// Environment variable: STREAM_PREBUFFER_SECONDS. 0 starts as soon as the format is known.
    /// </summary>
    public double StreamPrebufferSeconds { get; set; } = 3;

    /// <summary>
    /// Milliseconds search3 waits for the provider before answering with local results only.
    /// The provider search keeps running and is not merged. 0 waits as long as the provider takes.
    /// Environment variable: EXTERNAL_SEARCH_TIMEOUT_MS (default: 0)
    /// </summary>
    public int ExternalSearchTimeoutMs { get; set; } = 0;

    /// <summary>
    /// A search3 whose songCount, albumCount and artistCount are all given and at most this value
    /// is treated as a typing suggestion and answered from the library only, so partial queries
    /// never reach the provider. 0 sends every search to the provider.
    /// Environment variable: SUGGESTION_MAX_COUNT (default: 0)
    /// </summary>
    public int SuggestionMaxCount { get; set; } = 0;

    /// <summary>
    /// Most provider results per category merged into search3, added on the first page only
    /// (songOffset 0) so later pages never repeat them. 0 asks the provider for as many as the client.
    /// Environment variable: EXTERNAL_SEARCH_MAX_RESULTS (default: 0)
    /// </summary>
    public int ExternalSearchMaxResults { get; set; } = 0;
    
    /// <summary>
    /// Template for organizing downloaded files into folders (default: {artist}/{album}/{track} - {title})
    /// Environment variable: FOLDER_TEMPLATE
    /// Available placeholders: {artistLetter}, {artist}, {album}, {title}, {track}, {disc}, {year}, {genre}, {quality}
    /// Slashes (/) separate folder levels; the last segment becomes the file name.
    /// </summary>
    public string FolderTemplate { get; set; } = "{artist}/{album}/{track} - {title}";

    /// <summary>
    /// Disable triggering a Subsonic library scan after a download completes (default: false)
    /// Environment variable: DISABLE_LIBRARY_SCAN
    /// Useful when the Subsonic server picks up new files on its own or through an external
    /// automation, avoiding costly full library scans (e.g. Plex via Plexsonic).
    /// </summary>
    public bool DisableLibraryScan { get; set; } = false;

    /// <summary>
    /// Reverse proxies allowed to give the client address through X-Forwarded-For,
    /// as IP addresses or CIDR ranges separated by commas (default: none)
    /// Environment variable: TRUSTED_PROXIES
    /// </summary>
    public string? TrustedProxies { get; set; }

    /// <summary>
    /// Only Subsonic admins see and download music from the streaming provider, other users
    /// get their library as if octo-fiesta were not there (default: false)
    /// Environment variable: EXTERNAL_ADMINS_ONLY
    /// </summary>
    public bool ExternalAdminsOnly { get; set; } = false;

    /// <summary>
    /// Use a recording the library already holds on another album instead of downloading it
    /// again (default: true). Disabled, every album is downloaded in full, duplicates included.
    /// Environment variable: REUSE_LIBRARY_TRACKS
    /// </summary>
    public bool ReuseLibraryTracks { get; set; } = true;

    /// <summary>
    /// Minutes the provider's answers (searches, songs, albums, artists, playlists) are kept in
    /// memory before being asked again (default: 10). 0 asks the provider every time.
    /// Environment variable: METADATA_CACHE_MINUTES
    /// </summary>
    public int MetadataCacheMinutes { get; set; } = 10;

    /// <summary>
    /// Look up each downloaded track on MusicBrainz and write its recording and release ids
    /// in the tags (default: false). A track its provider gives no ISRC for gets the one of the
    /// recording found by its title, artist and duration. MusicBrainz allows one request per
    /// second, so each track takes about a second longer to be written.
    /// Environment variable: MUSICBRAINZ_LOOKUP
    /// </summary>
    public bool MusicBrainzLookup { get; set; } = false;

    /// <summary>
    /// Where the similar songs clients ask for when they start an instant mix or a radio come
    /// from (default: Mixed). Each song played from the provider's radio is downloaded.
    /// Environment variable: SIMILAR_SONGS_MODE
    /// Values: "Mixed", "Provider", "Library"
    /// </summary>
    public SimilarSongsMode SimilarSongsMode { get; set; } = SimilarSongsMode.Mixed;

    /// <summary>
    /// Add the provider's similar artists to the similar artists of an artist page (default: true)
    /// Environment variable: EXTERNAL_SIMILAR_ARTISTS
    /// </summary>
    public bool ExternalSimilarArtists { get; set; } = true;
}