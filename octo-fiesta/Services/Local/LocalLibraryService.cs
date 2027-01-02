using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Local;

/// <summary>
/// Local library service implementation
/// Uses a simple JSON file to store mappings (can be replaced with a database)
/// </summary>
public class LocalLibraryService : ILocalLibraryService
{
    // Provider names are plain words. Their IDs are letters, digits, '_' and '-', optionally
    // joined by single '.' or ':' (Apple Music playlists, Yandex "track:album").
    private static readonly Regex ProviderPattern = new(@"^[A-Za-z0-9]+\z", RegexOptions.Compiled);
    private static readonly Regex ExternalIdPattern = new(@"^[A-Za-z0-9_-]+([.:][A-Za-z0-9_-]+)*\z", RegexOptions.Compiled);

    private readonly string _mappingFilePath;
    private readonly string _downloadDirectory;
    private readonly IReadOnlyList<string> _libraryRoots;
    private readonly HttpClient _httpClient;
    private readonly IMusicMetadataService _metadataService;
    private readonly SubsonicSettings _subsonicSettings;
    private readonly ILogger<LocalLibraryService> _logger;
    private Dictionary<string, LocalSongMapping>? _mappings;

    private readonly ConcurrentDictionary<string, byte> _localIdsWithoutMapping = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    
    // Debounce to avoid triggering too many scans
    private DateTime _lastScanTrigger = DateTime.MinValue;
    internal TimeSpan ScanDebounceInterval { get; set; } = TimeSpan.FromSeconds(30);

    private readonly object _trailingScanGate = new();
    private bool _trailingScanPending;
    
    // Primary subsonic auth parameters/credentials from config for server-to-server calls
    private SubsonicCredentials? _subsonicAdminCredentials;

    // Whether the configured admin has admin rights (null = not checked yet)
    private bool? _adminIsAdmin;

    // Secondary subsonic auth parameters/credentials for server-to-server calls
    private SubsonicCredentials? _subsonicUserCredentials;
    
    // Whether the captured user has admin rights (null = not checked yet)
    private bool? _userIsAdmin;

    public LocalLibraryService(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        IMusicMetadataService metadataService,
        IOptions<SubsonicSettings> subsonicSettings,
        ILogger<LocalLibraryService> logger)
    {
        // Shared path, so a per-provider override does not split the mapping registry in two.
        _downloadDirectory = DownloadPathResolver.GetSharedPath(configuration);
        _libraryRoots = DownloadPathResolver.GetAllRoots(configuration);
        _mappingFilePath = DownloadPathResolver.GetMappingsPath(configuration);
        _httpClient = httpClientFactory.CreateClient();
        _metadataService = metadataService;
        _subsonicSettings = subsonicSettings.Value;
        _logger = logger;
        var adminCredentialsParameters = new Dictionary<string, string>
        {
            ["u"] = _subsonicSettings.AdminUsername ?? "",
            ["p"] = _subsonicSettings.AdminPassword ?? "",
            ["v"] = "1.16.1",
            ["c"] = "octo-fiesta"
        };
        _subsonicAdminCredentials = SubsonicCredentials.TryFromDictionary(adminCredentialsParameters);
        
        if (!Directory.Exists(_downloadDirectory))
        {
            Directory.CreateDirectory(_downloadDirectory);
        }

        var mappingsDirectory = Path.GetDirectoryName(_mappingFilePath);
        if (!string.IsNullOrWhiteSpace(mappingsDirectory) && !Directory.Exists(mappingsDirectory))
        {
            Directory.CreateDirectory(mappingsDirectory);
        }
    }

    public async Task<string?> GetLocalPathForExternalSongAsync(string externalProvider, string externalId)
    {
        var mappings = await LoadMappingsAsync();
        var key = $"{externalProvider}:{externalId}";

        if (mappings.TryGetValue(key, out var mapping) && File.Exists(mapping.LocalPath))
        {
            return mapping.LocalPath;
        }

        return null;
    }

    /// <summary>
    /// Resolves the on-disk path of an owned copy of an external song for the download path:
    /// our own download mapping first, then a live library search (a different release, or a
    /// file an external tool moved into the managed library). This hits the network (search3),
    /// so it is intentionally separate from <see cref="GetLocalPathForExternalSongAsync"/>,
    /// which many per-track callers (playlist sync, album skip-loop) invoke.
    /// </summary>
    public async Task<string?> GetOwnedLibraryPathAsync(string externalProvider, string externalId)
    {
        var mapped = await GetLocalPathForExternalSongAsync(externalProvider, externalId);
        if (mapped != null)
        {
            return mapped;
        }

        foreach (var songElement in await FindLibraryMatchesAsync(externalProvider, externalId))
        {
            var path = ResolveMatchedSongFilePath(songElement);
            if (path != null)
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// Searches the live Subsonic library for an external song and returns the song elements
    /// that match by title+artist or title+album, in Subsonic's result order. Shared by the
    /// id resolver (<see cref="GetLocalIdForExternalSongAsync"/>) and the download-path file
    /// resolver (<see cref="GetOwnedLibraryPathAsync"/>). Returns an empty list on any failure.
    /// Elements are cloned so they remain valid after the backing JsonDocument is disposed.
    /// </summary>
    private async Task<List<JsonElement>> FindLibraryMatchesAsync(string externalProvider, string externalId)
    {
        var matches = new List<JsonElement>();
        try
        {
            // Prefer our own mapping's tags (no extra network); otherwise ask the provider.
            var mappings = await LoadMappingsAsync();
            mappings.TryGetValue($"{externalProvider}:{externalId}", out var mapping);

            TrackInfo external;
            if (mapping != null)
            {
                external = new TrackInfo(mapping.Title, mapping.Artist, Isrc: mapping.Isrc);
            }
            else if (!_subsonicSettings.ReuseLibraryTracks)
            {
                // A track octo-fiesta did not download is never taken from another album
                return matches;
            }
            else
            {
                var externalSong = await _metadataService.GetSongAsync(externalProvider, externalId);
                if (externalSong == null)
                {
                    return matches;
                }

                external = new TrackInfo(externalSong.Title, externalSong.Artist, externalSong.Duration, externalSong.Isrc, IsExplicit: externalSong.IsExplicit);
            }

            // Edition labels ("Album Version", "Explicit") and featured artists are left out of
            // the query: Subsonic servers match every term, and library tags often lack them.
            var queryText = string.Join(" ", new[] { TrackMatcher.PrimaryArtist(external.Artist), TrackMatcher.CleanTitle(external.Title) });
            if (string.IsNullOrWhiteSpace(queryText))
            {
                return matches;
            }

            var authQuery = BuildAuthQuery(_subsonicUserCredentials);
            var searchUrl = $"{_subsonicSettings.Url}/rest/search3?f=json&songCount=20&albumCount=0&artistCount=0&query={Uri.EscapeDataString(queryText)}{authQuery}";

            var response = await _httpClient.GetAsync(searchUrl);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Library search for {Provider}:{ExternalId} returned {StatusCode}",
                    externalProvider, externalId, response.StatusCode);
                return matches;
            }

            var content = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(content);

            if (!doc.RootElement.TryGetProperty("subsonic-response", out var subsonicResponse) ||
                !subsonicResponse.TryGetProperty("searchResult3", out var searchResult) ||
                !searchResult.TryGetProperty("song", out var songNode))
            {
                return matches;
            }

            foreach (var songElement in EnumerateSongs(songNode))
            {
                // Require both title and artist. Matching on title+album alone let a different
                // recording from a compilation (same title, different artist) pass as "owned",
                // and that wrong file then got persisted into the M3U and the library.
                if (TrackMatcher.IsMatch(external, ReadTrackInfo(songElement)))
                {
                    matches.Add(songElement.Clone());
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Library search failed for {Provider}:{ExternalId}", externalProvider, externalId);
        }

        return matches;
    }

    /// <summary>
    /// Translates a Subsonic search hit's (tag-derived) path into the real on-disk path inside
    /// one of our download directories, or null if the file isn't there (e.g. a stale "ghost"
    /// entry).
    /// Navidrome's reported path can diverge from the file Octo actually wrote: tags may contain
    /// characters Octo sanitizes on disk (e.g. ':' -> '_'), and the name can carry a synthetic
    /// disc prefix ("01-05 - X") the real file lacks ("05 - X"). Rebuild segment by segment with
    /// Octo's own sanitizer, trying the file name both as-is and with a leading "&lt;disc&gt;-" stripped.
    /// </summary>
    private string? ResolveMatchedSongFilePath(JsonElement songElement)
    {
        if (!songElement.TryGetProperty("path", out var pathEl))
        {
            return null;
        }

        var relativePath = pathEl.GetString();
        if (string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var parts = relativePath.Split('/');
        if (parts.Length == 0)
        {
            return null;
        }

        var rawName = parts[^1];
        var extension = Path.GetExtension(rawName);
        var stem = Path.GetFileNameWithoutExtension(rawName);
        var discStripped = System.Text.RegularExpressions.Regex.Replace(stem, @"^\d+-", "");
        var candidateStems = stem == discStripped ? new[] { stem } : new[] { stem, discStripped };

        foreach (var root in _libraryRoots)
        {
            var directory = root;
            for (var p = 0; p < parts.Length - 1; p++)
            {
                directory = Path.Combine(directory, PathHelper.SanitizeFolderName(parts[p]));
            }

            foreach (var candidateStem in candidateStems)
            {
                var candidatePath = Path.Combine(directory, PathHelper.SanitizeFileName(candidateStem) + extension);
                if (File.Exists(candidatePath))
                {
                    return candidatePath;
                }
            }
        }

        return null;
    }

    public async Task RegisterDownloadedSongAsync(Song song, string localPath, string? downloadedQuality = null)
    {
        if (song.ExternalProvider == null || song.ExternalId == null) return;
        
        // Load mappings first (this acquires the lock internally if needed)
        var mappings = await LoadMappingsAsync();
        
        await _lock.WaitAsync();
        try
        {
            var key = $"{song.ExternalProvider}:{song.ExternalId}";
            
            mappings[key] = new LocalSongMapping
            {
                ExternalProvider = song.ExternalProvider,
                ExternalId = song.ExternalId,
                LocalPath = localPath,
                Title = song.Title,
                Artist = song.Artist,
                Album = song.Album,
                Isrc = string.IsNullOrWhiteSpace(song.Isrc) ? null : song.Isrc,
                DownloadedAt = DateTime.UtcNow,
                DownloadedQuality = downloadedQuality
            };
            
            await SaveMappingsAsync(mappings);
        }
        finally
        {
            _lock.Release();
        }
    }
    
    public async Task MarkUpgradeUnavailableAsync(string externalProvider, string externalId, string targetQuality)
    {
        var mappings = await LoadMappingsAsync();

        await _lock.WaitAsync();
        try
        {
            if (mappings.TryGetValue($"{externalProvider}:{externalId}", out var mapping))
            {
                mapping.UpgradeUnavailableFor = targetQuality;
                await SaveMappingsAsync(mappings);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<LocalSongMapping?> GetMappingForExternalSongAsync(string externalProvider, string externalId)
    {
        var mappings = await LoadMappingsAsync();
        var key = $"{externalProvider}:{externalId}";
        
        if (mappings.TryGetValue(key, out var mapping) && File.Exists(mapping.LocalPath))
        {
            return mapping;
        }
        
        return null;
    }

    public async Task<string?> GetLocalIdForExternalSongAsync(string externalProvider, string externalId)
    {
        var mappings = await LoadMappingsAsync();
        var key = $"{externalProvider}:{externalId}";

        mappings.TryGetValue(key, out var mapping);
        if (mapping != null && !File.Exists(mapping.LocalPath))
        {
            mapping = null;
        }

        // A retag gives the track a new id in Navidrome, so the cached one is checked first
        if (!string.IsNullOrEmpty(mapping?.LocalSubsonicId))
        {
            var (lookup, _) = await GetLibrarySongAsync(mapping.LocalSubsonicId);
            if (lookup != LibrarySongLookup.Missing)
            {
                return mapping.LocalSubsonicId;
            }

            _logger.LogInformation("Local song {LocalId} for {Provider}:{ExternalId} is gone from the library, looking it up again",
                mapping.LocalSubsonicId, externalProvider, externalId);
        }

        string? matchedId = null;
        foreach (var songElement in await FindLibraryMatchesAsync(externalProvider, externalId))
        {
            var candidateId = songElement.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
            if (!string.IsNullOrEmpty(candidateId))
            {
                matchedId = candidateId;
                break;
            }
        }

        if (string.IsNullOrEmpty(matchedId))
        {
            return null;
        }

        // Cache the resolved id on our mapping so we don't search again next time.
        if (mapping != null)
        {
            await _lock.WaitAsync();
            try
            {
                if (mappings.TryGetValue(key, out var mappingToUpdate))
                {
                    mappingToUpdate.LocalSubsonicId = matchedId;
                    await SaveMappingsAsync(mappings);
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        _logger.LogInformation("Resolved local Subsonic ID {LocalId} for external song {Provider}:{ExternalId}",
            matchedId, externalProvider, externalId);
        return matchedId;
    }

    public async Task<LocalSongMapping?> GetMappingForLocalIdAsync(string localSubsonicId)
    {
        if (string.IsNullOrEmpty(localSubsonicId) || _localIdsWithoutMapping.ContainsKey(localSubsonicId))
        {
            return null;
        }

        var mappings = await LoadMappingsAsync();

        var resolved = mappings.Values.FirstOrDefault(m =>
            string.Equals(m.LocalSubsonicId, localSubsonicId, StringComparison.Ordinal));
        if (resolved != null)
        {
            return File.Exists(resolved.LocalPath) ? resolved : null;
        }

        var (lookup, song) = await GetLibrarySongAsync(localSubsonicId);
        if (lookup != LibrarySongLookup.Found)
        {
            return null;
        }

        // The file a retag leaves in place still gives the mapping away by its path. A file
        // moved by a tagger is found by its ISRC, then by its title and artist, among mappings
        // whose file is gone. Mappings made by earlier versions carry no LocalSubsonicId and
        // are matched the same way.
        var path = ResolveMatchedSongFilePath(song);
        var match = path == null ? null : mappings.Values.FirstOrDefault(m =>
            string.Equals(Path.GetFullPath(m.LocalPath), Path.GetFullPath(path), StringComparison.Ordinal));
        if (match == null)
        {
            var library = ReadTrackInfo(song);
            var candidates = mappings.Values
                .Where(m => string.IsNullOrEmpty(m.LocalSubsonicId) || (path != null && !File.Exists(m.LocalPath)))
                .ToList();
            match = candidates.FirstOrDefault(m => !string.IsNullOrEmpty(m.Isrc) &&
                library.Isrcs.Any(i => string.Equals(i, m.Isrc, StringComparison.OrdinalIgnoreCase)));

            var titleKey = StringNormalizer.CreateComparisonKey(library.Title);
            var artistKey = StringNormalizer.CreateComparisonKey(library.Artist);
            match ??= string.IsNullOrEmpty(titleKey) || string.IsNullOrEmpty(artistKey) ? null : candidates
                .FirstOrDefault(m =>
                    StringNormalizer.CreateComparisonKey(m.Title) == titleKey &&
                    StringNormalizer.CreateComparisonKey(m.Artist) == artistKey);
        }

        if (match == null)
        {
            _localIdsWithoutMapping.TryAdd(localSubsonicId, 0);
            return null;
        }

        await _lock.WaitAsync();
        try
        {
            if (mappings.TryGetValue($"{match.ExternalProvider}:{match.ExternalId}", out var mappingToUpdate))
            {
                mappingToUpdate.LocalSubsonicId = localSubsonicId;
                if (path != null)
                {
                    mappingToUpdate.LocalPath = path;
                }
                await SaveMappingsAsync(mappings);
            }
        }
        finally
        {
            _lock.Release();
        }

        _logger.LogInformation("Local song {LocalId} belongs to {Provider}:{ExternalId} downloaded in {Quality}",
            localSubsonicId, match.ExternalProvider, match.ExternalId, match.DownloadedQuality ?? "unknown");

        return File.Exists(match.LocalPath) ? match : null;
    }

    private enum LibrarySongLookup { Found, Missing, Unknown }

    /// <summary>
    /// Reads a song of the Subsonic library. Missing means the server answered that it does not
    /// know the id; Unknown means it could not be asked.
    /// </summary>
    private async Task<(LibrarySongLookup Lookup, JsonElement Song)> GetLibrarySongAsync(string localSubsonicId)
    {
        try
        {
            var authQuery = BuildAuthQuery(_subsonicUserCredentials);
            var url = $"{_subsonicSettings.Url}/rest/getSong?f=json&id={Uri.EscapeDataString(localSubsonicId)}{authQuery}";

            var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                return (LibrarySongLookup.Unknown, default);
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("subsonic-response", out var subsonicResponse))
            {
                return (LibrarySongLookup.Unknown, default);
            }

            if (subsonicResponse.TryGetProperty("song", out var song))
            {
                return (LibrarySongLookup.Found, song.Clone());
            }

            var notFound = subsonicResponse.TryGetProperty("error", out var error)
                && error.TryGetProperty("code", out var code) && code.TryGetInt32(out var value) && value == 70;
            return (notFound ? LibrarySongLookup.Missing : LibrarySongLookup.Unknown, default);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read library song {LocalId}", localSubsonicId);
            return (LibrarySongLookup.Unknown, default);
        }
    }

    internal TimeSpan LocalIdPollInterval { get; init; } = TimeSpan.FromSeconds(15);

    public async Task<string?> WaitForLocalIdAsync(string externalProvider, string externalId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var localId = await GetLocalIdForExternalSongAsync(externalProvider, externalId);
            if (!string.IsNullOrEmpty(localId) || DateTime.UtcNow >= deadline)
            {
                return localId;
            }

            await Task.Delay(LocalIdPollInterval, cancellationToken);
        }
    }

    public async Task<string?> WaitForLocalIdAfterScanAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        var localId = await GetLocalIdForExternalSongAsync(externalProvider, externalId);
        if (!string.IsNullOrEmpty(localId))
        {
            return localId;
        }

        var now = DateTime.UtcNow;
        var debounceRemaining = ScanDebounceInterval - (now - _lastScanTrigger);

        var scanTriggered = await TriggerLibraryScanAsync();
        if (!scanTriggered)
        {
            return await GetLocalIdForExternalSongAsync(externalProvider, externalId);
        }

        if (debounceRemaining > TimeSpan.Zero)
        {
            var scanStatus = await GetScanStatusAsync();
            if (scanStatus?.Scanning != true)
            {
                _logger.LogInformation(
                    "Library scan was debounced for {Provider}:{ExternalId}; waiting {DelaySeconds}s before retrying",
                    externalProvider,
                    externalId,
                    Math.Ceiling(debounceRemaining.TotalSeconds));

                await Task.Delay(debounceRemaining, cancellationToken);
                scanTriggered = await TriggerLibraryScanAsync();
                if (!scanTriggered)
                {
                    return await GetLocalIdForExternalSongAsync(externalProvider, externalId);
                }
            }
        }

        await WaitForScanToFinishAsync(cancellationToken);
        return await GetLocalIdForExternalSongAsync(externalProvider, externalId);
    }

    /// <summary>
    /// Reads the tags of a Subsonic song element, including the OpenSubsonic "artists" and
    /// "isrc" arrays when the server provides them.
    /// </summary>
    internal static TrackInfo ReadTrackInfo(JsonElement song)
    {
        string? GetString(string name) =>
            song.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        int? duration = song.TryGetProperty("duration", out var durationEl) && durationEl.ValueKind == JsonValueKind.Number &&
                        durationEl.TryGetInt32(out var seconds)
            ? seconds
            : null;

        var artists = new List<string>();
        if (song.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in artistsEl.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var nameEl) &&
                    nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nameEl.GetString()))
                {
                    artists.Add(nameEl.GetString()!);
                }
            }
        }

        var isrcs = new List<string>();
        if (song.TryGetProperty("isrc", out var isrcEl))
        {
            if (isrcEl.ValueKind == JsonValueKind.Array)
            {
                isrcs.AddRange(isrcEl.EnumerateArray()
                    .Where(i => i.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(i.GetString()))
                    .Select(i => i.GetString()!));
            }
            else if (isrcEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(isrcEl.GetString()))
            {
                isrcs.Add(isrcEl.GetString()!);
            }
        }

        bool? isExplicit = GetString("explicitStatus") switch
        {
            "explicit" => true,
            "clean" => false,
            _ => null
        };

        return new TrackInfo(GetString("title"), GetString("artist"), duration, ArtistNames: artists, IsrcList: isrcs, IsExplicit: isExplicit);
    }

    private static IEnumerable<JsonElement> EnumerateSongs(JsonElement songNode)
    {
        if (songNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var song in songNode.EnumerateArray())
            {
                yield return song;
            }
        }
        else if (songNode.ValueKind == JsonValueKind.Object)
        {
            yield return songNode;
        }
    }

    public (bool isExternal, string? provider, string? externalId) ParseSongId(string songId)
    {
        var (isExternal, provider, _, externalId) = ParseExternalId(songId);
        return (isExternal, provider, externalId);
    }

    public (bool isExternal, string? provider, string? type, string? externalId) ParseExternalId(string id)
    {
        if (!id.StartsWith("ext-"))
        {
            return (false, null, null, null);
        }
        
        var parts = id.Split('-');
        
        // Known types for the new format
        var knownTypes = new HashSet<string> { "song", "album", "artist", "playlist" };
        
        // New format: ext-{provider}-{type}-{id} (e.g., ext-deezer-artist-259)
        // Only use new format if parts[2] is a known type
        if (parts.Length >= 4 && knownTypes.Contains(parts[2]))
        {
            var provider = parts[1];
            var type = parts[2];
            var externalId = string.Join("-", parts.Skip(3)); // Handle IDs with dashes
            return IsValidExternalId(provider, externalId)
                ? (true, provider, type, externalId)
                : (false, null, null, null);
        }
        
        // Legacy format: ext-{provider}-{id} (assumes "song" type for backward compatibility)
        // This handles both 3-part IDs and 4+ part IDs where parts[2] is NOT a known type
        if (parts.Length >= 3)
        {
            var provider = parts[1];
            var externalId = string.Join("-", parts.Skip(2)); // Everything after provider is the ID
            return IsValidExternalId(provider, externalId)
                ? (true, provider, "song", externalId)
                : (false, null, null, null);
        }
        
        return (false, null, null, null);
    }

    private static bool IsValidExternalId(string provider, string externalId) =>
        ProviderPattern.IsMatch(provider) && ExternalIdPattern.IsMatch(externalId);

    private async Task<Dictionary<string, LocalSongMapping>> LoadMappingsAsync()
    {
        // Fast path: return cached mappings if available
        if (_mappings != null) return _mappings;
        
        // Slow path: acquire lock to load from file (prevents race condition)
        await _lock.WaitAsync();
        try
        {
            // Double-check after acquiring lock
            if (_mappings != null) return _mappings;
            
            if (File.Exists(_mappingFilePath))
            {
                var json = await File.ReadAllTextAsync(_mappingFilePath);
                _mappings = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, LocalSongMapping>>(json) 
                            ?? new Dictionary<string, LocalSongMapping>();
                if (MoveSquidWTFMappings(_mappings))
                {
                    await SaveMappingsAsync(_mappings);
                }
            }
            else
            {
                _mappings = new Dictionary<string, LocalSongMapping>();
            }
            
            return _mappings;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Tracks downloaded through the former SquidWTF provider kept their Tidal id, so they are
    /// filed under Tidal, where they are looked for now. A quality only its Qobuz source
    /// stored leaves the track where it is, since a Qobuz id would name another Tidal track.
    /// </summary>
    private static bool MoveSquidWTFMappings(Dictionary<string, LocalSongMapping> mappings)
    {
        string[] qobuzQualities = ["FLAC", "FLAC_24_96", "FLAC_24_192", "MP3_320"];
        var moved = false;
        foreach (var (key, mapping) in mappings.Where(m => m.Value.ExternalProvider == "squidwtf").ToList())
        {
            var tidalKey = $"tidal:{mapping.ExternalId}";
            if (mapping.DownloadedQuality is null || qobuzQualities.Contains(mapping.DownloadedQuality) || mappings.ContainsKey(tidalKey))
            {
                continue;
            }

            mappings.Remove(key);
            mapping.ExternalProvider = "tidal";
            mappings[tidalKey] = mapping;
            moved = true;
        }

        return moved;
    }

    private async Task SaveMappingsAsync(Dictionary<string, LocalSongMapping> mappings)
    {
        _mappings = mappings;
        var json = System.Text.Json.JsonSerializer.Serialize(mappings, new System.Text.Json.JsonSerializerOptions 
        { 
            WriteIndented = true 
        });
        await File.WriteAllTextAsync(_mappingFilePath, json);
    }

    /// <summary>
    /// Whether the user has admin rights, or null when the server could not tell, so that it is
    /// asked again next time.
    /// </summary>
    private async Task<bool?> CheckUserIsAdminAsync(SubsonicCredentials? subsonicCredentials)
    {
        try
        {
            var authQuery = BuildAuthQuery(subsonicCredentials);
            if (string.IsNullOrEmpty(authQuery))
            {
                return false;
            }
            
            var url = $"{_subsonicSettings.Url}/rest/getUser?f=json&username={Uri.EscapeDataString(subsonicCredentials!.Username)}{authQuery}";
            var response = await _httpClient.GetAsync(url);
            
            if (!response.IsSuccessStatusCode) return null;
            
            var content = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(content);
            
            if (doc.RootElement.TryGetProperty("subsonic-response", out var subsonicResponse) &&
                subsonicResponse.TryGetProperty("user", out var user) &&
                user.TryGetProperty("adminRole", out var adminRole))
            {
                var isAdmin = adminRole.GetBoolean();
                if (!isAdmin)
                {
                    _logger.LogDebug("Subsonic user '{User}' has no admin rights", subsonicCredentials.Username);
                }
                return isAdmin;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check user admin rights");
        }
        
        return null;
    }

    public async Task<List<(string PlaylistId, string PlaylistName)>> FindPlaylistsContainingSongAsync(string songId)
    {
        var result = new List<(string PlaylistId, string PlaylistName)>();

        if (string.IsNullOrEmpty(songId))
            return result;

        var authQuery = BuildAuthQuery(_subsonicUserCredentials);
        if (string.IsNullOrEmpty(authQuery))
        {
            _logger.LogWarning("Cannot search playlists: Subsonic credentials not set");
            return result;
        }

        try
        {
            var playlistsUrl = $"{_subsonicSettings.Url}/rest/getPlaylists?f=json{authQuery}";
            var response = await _httpClient.GetAsync(playlistsUrl);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to get playlists: {StatusCode}", response.StatusCode);
                return result;
            }

            var content = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(content);

            if (!doc.RootElement.TryGetProperty("subsonic-response", out var subResp) ||
                !subResp.TryGetProperty("playlists", out var playlists) ||
                !playlists.TryGetProperty("playlist", out var playlistNode))
                return result;

            foreach (var playlist in EnumerateJsonElements(playlistNode))
            {
                var playlistId = playlist.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                var playlistName = playlist.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (string.IsNullOrEmpty(playlistId)) continue;

                var detailUrl = $"{_subsonicSettings.Url}/rest/getPlaylist?f=json&id={Uri.EscapeDataString(playlistId)}{authQuery}";
                var detailResponse = await _httpClient.GetAsync(detailUrl);
                if (!detailResponse.IsSuccessStatusCode) continue;

                var detailContent = await detailResponse.Content.ReadAsStringAsync();
                using var detailDoc = JsonDocument.Parse(detailContent);

                if (!detailDoc.RootElement.TryGetProperty("subsonic-response", out var subResp2) ||
                    !subResp2.TryGetProperty("playlist", out var playlistDetail) ||
                    !playlistDetail.TryGetProperty("entry", out var entries))
                    continue;

                foreach (var entry in EnumerateJsonElements(entries))
                {
                    var entrySongId = entry.TryGetProperty("id", out var songIdEl) ? songIdEl.ToString() : null;
                    if (entrySongId == songId)
                    {
                        result.Add((playlistId, playlistName ?? ""));
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to search playlists for song {SongId}", songId);
        }

        return result;
    }

    public async Task MigratePlaylistEntriesAsync(string oldSongId, string newSongId, List<(string PlaylistId, string PlaylistName)> affectedPlaylists)
    {
        if (oldSongId == newSongId || affectedPlaylists.Count == 0)
            return;

        var authQuery = BuildAuthQuery(_subsonicUserCredentials);
        if (string.IsNullOrEmpty(authQuery))
        {
            _logger.LogWarning("Cannot migrate playlists: Subsonic credentials not set");
            return;
        }

        foreach (var (playlistId, playlistName) in affectedPlaylists)
        {
            try
            {
                // Re-fetch current playlist state
                var detailUrl = $"{_subsonicSettings.Url}/rest/getPlaylist?f=json&id={Uri.EscapeDataString(playlistId)}{authQuery}";
                var detailResponse = await _httpClient.GetAsync(detailUrl);
                if (!detailResponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Failed to fetch playlist {PlaylistId} for migration: {StatusCode}", playlistId, detailResponse.StatusCode);
                    continue;
                }

                var detailContent = await detailResponse.Content.ReadAsStringAsync();
                using var detailDoc = JsonDocument.Parse(detailContent);

                if (!detailDoc.RootElement.TryGetProperty("subsonic-response", out var subResp) ||
                    !subResp.TryGetProperty("playlist", out var playlistDetail) ||
                    !playlistDetail.TryGetProperty("entry", out var entries))
                    continue;

                var songIds = new List<string>();
                foreach (var entry in EnumerateJsonElements(entries))
                {
                    var id = entry.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                    if (!string.IsNullOrEmpty(id))
                        songIds.Add(id);
                }

                if (songIds.Count == 0 || !songIds.Contains(oldSongId))
                    continue;

                // Build updated list with replacement
                var updatedSongIds = songIds.Select(id => id == oldSongId ? newSongId : id).ToList();

                // Build updatePlaylist URL: remove all entries + re-add in order
                var url = $"{_subsonicSettings.Url}/rest/updatePlaylist?f=json&playlistId={Uri.EscapeDataString(playlistId)}";
                for (var i = 0; i < songIds.Count; i++)
                    url += $"&songIndexToRemove={i}";
                foreach (var id in updatedSongIds)
                    url += $"&songIdToAdd={Uri.EscapeDataString(id)}";
                url += authQuery;

                var updateResponse = await _httpClient.GetAsync(url);
                if (updateResponse.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Migrated playlist '{PlaylistName}' ({PlaylistId}): replaced song {OldId} with {NewId}",
                        playlistName, playlistId, oldSongId, newSongId);
                }
                else
                {
                    _logger.LogWarning("Failed to update playlist '{PlaylistName}' ({PlaylistId}): {StatusCode}",
                        playlistName, playlistId, updateResponse.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error migrating playlist '{PlaylistName}' ({PlaylistId})", playlistName, playlistId);
            }
        }
    }

    /// <summary>
    /// Enumerates JSON elements that can be either a single object or an array
    /// </summary>
    private static IEnumerable<JsonElement> EnumerateJsonElements(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in node.EnumerateArray())
                yield return element;
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            yield return node;
        }
    }

    private string BuildAuthQuery(SubsonicCredentials? credentials)
    {
        if (credentials == null)
        {
            return string.Empty;
        }
        var parts = new List<string>
        {
            $"u={Uri.EscapeDataString(credentials.Username)}",
            $"v={Uri.EscapeDataString(credentials.ApiVersion)}",
            $"c={Uri.EscapeDataString(credentials.ClientName)}"
        };

        if (!string.IsNullOrWhiteSpace(credentials.Token) && !string.IsNullOrWhiteSpace(credentials.Salt))
        {
            parts.Add($"t={Uri.EscapeDataString(credentials.Token)}");
            parts.Add($"s={Uri.EscapeDataString(credentials.Salt)}");
        }
        else if (!string.IsNullOrWhiteSpace(credentials.Password))
        {
            parts.Add($"p={Uri.EscapeDataString(credentials.Password)}");
        }
        
        return "&" + string.Join("&", parts);
    }

    public string GetDownloadDirectory() => _downloadDirectory;

    public void SetSubsonicCredentials(Dictionary<string, string> parameters)
    {
        // A user without admin rights cannot scan the library, so the next user to come by
        // takes their place, until an admin does.
        var captured = _subsonicUserCredentials;
        if (captured != null && _userIsAdmin != false) return;

        var credentials = SubsonicCredentials.TryFromDictionary(parameters);
        if (captured != null && (credentials == null || credentials.Username == captured.Username)) return;

        if (credentials != null)
        {
            _subsonicUserCredentials = credentials;
            _userIsAdmin = null;
            _logger.LogInformation("Subsonic credentials captured for user '{User}'", credentials.Username);
        }
        else
        {
            _logger.LogWarning("Failed to capture subsonic credentials from request parameters. Invalid or empty parameters");
        }
    }

    public async Task<bool> TriggerLibraryScanAsync()
    {
        if (_subsonicSettings.DisableLibraryScan)
        {
            _logger.LogDebug("Library scan disabled (DisableLibraryScan=true) - skipping scan trigger");
            return false;
        }

        var requestCredentials = await ResolveAdminCapableCredentialsAsync();
        
        if (requestCredentials == null)
        {
            _logger.LogWarning("Can not trigger library scan due to no available admin credentials");
            return false;
        }
        
        // Debounce: avoid triggering too many successive scans
        var debounceRemaining = ScanDebounceInterval - (DateTime.UtcNow - _lastScanTrigger);
        if (debounceRemaining > TimeSpan.Zero)
        {
            _logger.LogDebug("Scan debounced - trailing scan in {Delay}s",
                Math.Ceiling(debounceRemaining.TotalSeconds));
            ScheduleTrailingScan(debounceRemaining);
            return true;
        }

        // A startScan issued while a scan is already running is ignored by the server
        var runningScan = await GetScanStatusAsync();
        if (runningScan?.Scanning == true)
        {
            _logger.LogDebug("A library scan is already running, waiting for it to finish before scanning again");
            await WaitForScanToFinishAsync(CancellationToken.None);
        }

        _lastScanTrigger = DateTime.UtcNow;

        try
        {
            var authQuery = BuildAuthQuery(requestCredentials);
            var url = $"{_subsonicSettings.Url}/rest/startScan?f=json{authQuery}";
            
            _logger.LogInformation("Triggering Subsonic library scan...");
            
            var response = await _httpClient.GetAsync(url);
            
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                _logger.LogInformation("Subsonic scan triggered successfully: {Response}", content);
                return true;
            }
            else
            {
                _logger.LogWarning("Failed to trigger Subsonic scan: {StatusCode}", response.StatusCode);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error triggering Subsonic library scan");
            return false;
        }
    }

    /// <summary>
    /// Arms a single scan for when the debounce window expires, so the last change of a
    /// batch is scanned instead of being dropped with the request that was debounced.
    /// </summary>
    private void ScheduleTrailingScan(TimeSpan delay)
    {
        lock (_trailingScanGate)
        {
            if (_trailingScanPending)
            {
                return;
            }

            _trailingScanPending = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay);

                lock (_trailingScanGate)
                {
                    _trailingScanPending = false;
                }

                await TriggerLibraryScanAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to run trailing library scan");
            }
        });
    }

    public async Task<ScanStatus?> GetScanStatusAsync()
    {
        try
        {
            // Note: This endpoint works without authentication on most Subsonic/Navidrome servers
            // when called from localhost.
            // current behavior: tries to find admin credentials otherwise tries with not admin credentials
            var requestCredentials = await ResolveAdminCapableCredentialsAsync();

            if (requestCredentials == null) requestCredentials = _subsonicUserCredentials;

            var authQuery = BuildAuthQuery(requestCredentials);
            var url = $"{_subsonicSettings.Url}/rest/getScanStatus?f=json{authQuery}";
            
            var response = await _httpClient.GetAsync(url);
            
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(content);
                
                if (doc.RootElement.TryGetProperty("subsonic-response", out var subsonicResponse) &&
                    subsonicResponse.TryGetProperty("scanStatus", out var scanStatus))
                {
                    return new ScanStatus
                    {
                        Scanning = scanStatus.TryGetProperty("scanning", out var scanning) && scanning.GetBoolean(),
                        Count = scanStatus.TryGetProperty("count", out var count) ? count.GetInt32() : null
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting Subsonic scan status");
        }
        
        return null;
    }

    private async Task WaitForScanToFinishAsync(CancellationToken cancellationToken)
    {
        const int pollDelayMilliseconds = 1000;
        const int maxWaitMilliseconds = 120000;

        var startedWaitingAt = DateTime.UtcNow;
        var observedRunningScan = false;

        while (DateTime.UtcNow - startedWaitingAt < TimeSpan.FromMilliseconds(maxWaitMilliseconds))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var scanStatus = await GetScanStatusAsync();
            if (scanStatus?.Scanning == true)
            {
                observedRunningScan = true;
            }
            else if (observedRunningScan)
            {
                return;
            }
            else if (scanStatus?.Scanning == false)
            {
                return;
            }

            await Task.Delay(pollDelayMilliseconds, cancellationToken);
        }

        _logger.LogWarning("Timed out while waiting for library scan to finish");
    }

    private async Task<SubsonicCredentials?> ResolveAdminCapableCredentialsAsync()
    {
        if (_adminIsAdmin == null)
        {
            _adminIsAdmin = await CheckUserIsAdminAsync(_subsonicAdminCredentials);
        }

        if (_userIsAdmin == null)
        {
            _userIsAdmin = await CheckUserIsAdminAsync(_subsonicUserCredentials);
        }

        if (_subsonicAdminCredentials != null && _adminIsAdmin == true)
        {
            return _subsonicAdminCredentials;
        }
        else if (_subsonicUserCredentials != null && _userIsAdmin == true)
        {
            return _subsonicUserCredentials;
        }
        else
        {
            return null;
        }
    }
}

/// <summary>
/// Represents the mapping between an external song and its local file
/// </summary>
public class LocalSongMapping
{
    public string ExternalProvider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public string? LocalSubsonicId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string? Isrc { get; set; }
    public DateTime DownloadedAt { get; set; }
    
    /// <summary>
    /// Quality of the downloaded file (e.g., "FLAC", "MP3_320", "MP3_128")
    /// Null for legacy downloads before quality tracking was added
    /// </summary>
    public string? DownloadedQuality { get; set; }

    /// <summary>
    /// Target quality the provider had nothing better than this file for. No upgrade is tried
    /// again until the target changes; a new download of the track clears it
    /// </summary>
    public string? UpgradeUnavailableFor { get; set; }
}
