using Microsoft.AspNetCore.Mvc;
using System.Xml.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Download;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Lyrics;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Controllers;

[ApiController]
[Route("")]
public partial class SubsonicController : ControllerBase
{
    private readonly SubsonicSettings _subsonicSettings;
    private readonly IMusicMetadataService _metadataService;
    private readonly ILocalLibraryService _localLibraryService;
    private readonly IDownloadService _downloadService;
    private readonly SubsonicRequestParser _requestParser;
    private readonly SubsonicResponseBuilder _responseBuilder;
    private readonly SubsonicModelMapper _modelMapper;
    private readonly SubsonicProxyService _proxyService;
    private readonly PlaylistSyncService? _playlistSyncService;
    private readonly ILyricsService? _lyricsService;
    private readonly ExternalCoverArtService _coverArt;
    private readonly ILogger<SubsonicController> _logger;
    private readonly IHostApplicationLifetime _hostApplicationLifetime;

    public SubsonicController(
        IOptions<SubsonicSettings> subsonicSettings,
        IMusicMetadataService metadataService,
        ILocalLibraryService localLibraryService,
        IDownloadService downloadService,
        SubsonicRequestParser requestParser,
        SubsonicResponseBuilder responseBuilder,
        SubsonicModelMapper modelMapper,
        SubsonicProxyService proxyService,
        IHostApplicationLifetime hostApplicationLifetime,
        ILogger<SubsonicController> logger,
        PlaylistSyncService? playlistSyncService = null,
        ILyricsService? lyricsService = null,
        ExternalCoverArtService? coverArt = null)
    {
        _subsonicSettings = subsonicSettings.Value;
        _metadataService = metadataService;
        _localLibraryService = localLibraryService;
        _downloadService = downloadService;
        _requestParser = requestParser;
        _responseBuilder = responseBuilder;
        _modelMapper = modelMapper;
        _proxyService = proxyService;
        _hostApplicationLifetime = hostApplicationLifetime;
        _playlistSyncService = playlistSyncService;
        _lyricsService = lyricsService;
        _logger = logger;
        _coverArt = coverArt ?? new ExternalCoverArtService(metadataService,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCoverArtService>.Instance,
            settings: subsonicSettings);

        if (string.IsNullOrWhiteSpace(_subsonicSettings.Url))
        {
            throw new Exception("Error: Environment variable SUBSONIC_URL is not set.");
        }
    }
    /// <summary>
    /// Simple health check for root path to return HTTP 200. Some clients need this (ex. Amperfy)
    /// </summary>
    [HttpGet]
    [Route("")]
    public IActionResult Index()
    {
        return Ok(new { status = "ok" });
    }
    // Extract all parameters (query + body) and capture credentials for server-to-server calls
    private async Task<Dictionary<string, string>> ExtractAllParameters()
    {
        var parameters = await _requestParser.ExtractAllParametersAsync(Request);
        _localLibraryService.SetSubsonicCredentials(parameters);
        return parameters;
    }

    /// <summary>
    /// Merges local and external search results.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/search3")]
    [Route("rest/search3.view")]
    public async Task<IActionResult> Search3()
    {
        var parameters = await ExtractAllParameters();
        var query = parameters.GetValueOrDefault("query", "");
        var format = parameters.GetValueOrDefault("f", "xml");
        
        var cleanQuery = query.Trim().Trim('"');
        
        if (string.IsNullOrWhiteSpace(cleanQuery))
        {
            try
            {
                var result = await _proxyService.RelayAsync("rest/search3", parameters);
                var contentType = result.ContentType ?? $"application/{format}";
                return File(result.Body, contentType);
            }
            catch
            {
                return _responseBuilder.CreateResponse(format, "searchResult3", new { });
            }
        }

        // Provider searches only return the first page. Each category has its own
        // offset, so a client can still ask for albums while paging through songs.
        int ProviderLimit(string category)
        {
            if (int.TryParse(parameters.GetValueOrDefault(category + "Offset"), out var offset) && offset > 0)
                return 0;
            return int.TryParse(parameters.GetValueOrDefault(category + "Count"), out var count) ? Math.Max(0, count) : 20;
        }

        var songLimit = ProviderLimit("song");
        var albumLimit = ProviderLimit("album");
        var artistLimit = ProviderLimit("artist");

        // A barcode (UPC/EAN) query asks for the one album carrying it, e.g. a client
        // resolving a MusicBrainz release; a text search on the digits would only add noise.
        // When the provider can't resolve it, fall through to the regular search.
        if (albumLimit > 0 && BarcodeHelper.IsBarcode(cleanQuery))
        {
            Album? barcodeAlbum = null;
            try
            {
                barcodeAlbum = await _metadataService.GetAlbumByBarcodeAsync(cleanQuery);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Barcode lookup failed for {Barcode}, falling back to text search", cleanQuery);
            }

            if (barcodeAlbum != null)
            {
                var barcodeSubsonicResult = await _proxyService.RelaySafeAsync("rest/search3", parameters);
                var barcodeResult = new SearchResult();
                barcodeResult.Albums.Add(barcodeAlbum);
                return await MergeSearchResultsAsync(barcodeSubsonicResult, barcodeResult, new List<ExternalPlaylist>(), format, parameters);
            }
        }

        // A pasted playlist link asks for that playlist alone, which a text search may never find.
        // A link the provider does not recognize falls through to the regular search.
        if (albumLimit > 0 && _subsonicSettings.EnableExternalPlaylists
            && Uri.TryCreate(cleanQuery, UriKind.Absolute, out var link)
            && (link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp))
        {
            ExternalPlaylist? linkedPlaylist = null;
            try
            {
                linkedPlaylist = await _metadataService.GetPlaylistByUrlAsync(link);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Playlist link lookup failed for {Link}, falling back to text search", cleanQuery);
            }

            if (linkedPlaylist != null)
            {
                return await MergeSearchResultsAsync((null, null, false), new SearchResult(),
                    new List<ExternalPlaylist> { linkedPlaylist }, format, parameters);
            }
        }

        var subsonicTask = _proxyService.RelaySafeAsync("rest/search3", parameters);
        var externalTask = songLimit > 0 || albumLimit > 0 || artistLimit > 0
            ? _metadataService.SearchAllAsync(cleanQuery, songLimit, albumLimit, artistLimit)
            : Task.FromResult(new SearchResult());

        // Playlists are merged into the album section (search3 has no playlist field),
        // so the limit is capped low to avoid masking real albums.
        Task<List<ExternalPlaylist>> playlistTask = albumLimit > 0 && _subsonicSettings.EnableExternalPlaylists
            ? _metadataService.SearchPlaylistsAsync(cleanQuery, Math.Min(albumLimit, 5))
            : Task.FromResult(new List<ExternalPlaylist>());

        await Task.WhenAll(subsonicTask, externalTask, playlistTask);

        var subsonicResult = await subsonicTask;
        // Combined provider searches may still include categories with a zero limit.
        // Leave the cached response intact for other requests.
        var found = await externalTask;
        var externalResult = new SearchResult
        {
            Songs = songLimit > 0 ? found.Songs : [],
            Albums = albumLimit > 0 ? found.Albums : [],
            Artists = artistLimit > 0 ? found.Artists : []
        };
        // A provider that pads playlist search rather than returning nothing puts
        // unrelated entries in the album section. Keep only what answers the query.
        var playlistResult = PlaylistRelevanceFilter.Apply(cleanQuery, await playlistTask);

        return await MergeSearchResultsAsync(subsonicResult, externalResult, playlistResult, format, parameters);
    }

    /// <summary>
    /// download is what some clients use to save a song for offline play. For an external
    /// song it is served like stream (fetched on the fly, then kept in the library);
    /// anything else (local songs, albums, playlists) goes to the Subsonic server as before.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/download")]
    [Route("rest/download.view")]
    public async Task<IActionResult> Download()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var (isExternal, _, type, _) = _localLibraryService.ParseExternalId(id);

        if (isExternal && type == "song")
        {
            return await Stream();
        }

        return await GenericEndpoint(Request.Path.Value?.TrimStart('/') ?? "rest/download");
    }

    /// <summary>
    /// Downloads on-the-fly if needed.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/stream")]
    [Route("rest/stream.view")]
    public async Task<IActionResult> Stream()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");

        if (string.IsNullOrWhiteSpace(id))
        {
            return BadRequest(new { error = "Missing id parameter" });
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);

        if (!isExternal)
        {
            // A track the library already holds is played by its Subsonic id, which never
            // reaches the download path where quality upgrades happen.
            if (_subsonicSettings.AutoUpgradeQuality)
            {
                await QueueQualityUpgradeAsync(id);
            }

            return await _proxyService.RelayStreamAsync(parameters, HttpContext.RequestAborted);
        }

        // The player asks for the cover as playback starts; have it ready by then
        _coverArt.Prefetch(provider!, externalId!);

        // Serve an already-owned copy from the library instead of re-downloading. A copy
        // below the target quality is still served right away, the upgrade runs in background.
        var ownedSongId = await _localLibraryService.GetLocalIdForExternalSongAsync(provider!, externalId!);
        if (!string.IsNullOrEmpty(ownedSongId))
        {
            if (_subsonicSettings.AutoUpgradeQuality)
            {
                _downloadService.UpgradeQualityInBackground(provider!, externalId!);
            }

            parameters["id"] = ownedSongId;
            return await _proxyService.RelayStreamAsync(parameters, HttpContext.RequestAborted);
        }

        // Otherwise download from the provider and stream (quality upgrade logic applies)
        try
        {
            // The download is deliberately not tied to RequestAborted: a client that gives up
            // (or skips) would otherwise kill the download, drop the partial file, and restart
            // from zero on every retry. Only application shutdown cancels it. For providers that
            // announce the size, the stream returned here starts with the first bytes and
            // follows the download as it grows.
            var (downloadStream, filePath) = await _downloadService.DownloadAndStreamAsync(
                provider!, externalId!, _hostApplicationLifetime.ApplicationStopping);
            return File(downloadStream, GetContentType(filePath), enableRangeProcessing: true);
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = $"Failed to stream: {ex.Message}" });
        }
    }

    /// <summary>
    /// Queues the re-download of a library track below the target quality. Playback is served
    /// from the copy at hand, so the client never waits for the upgrade to finish.
    /// </summary>
    private async Task QueueQualityUpgradeAsync(string localSongId)
    {
        var owned = await _localLibraryService.GetMappingForLocalIdAsync(localSongId);
        if (owned == null)
        {
            return;
        }

        _downloadService.UpgradeQualityInBackground(owned.ExternalProvider, owned.ExternalId);
    }

    /// <summary>
    /// OpenSubsonic extension used by some clients (e.g. Feishin) to decide whether
    /// a track can be played directly or needs transcoding. For external songs we
    /// return a direct-play response so the client proceeds to /rest/stream.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getTranscodeDecision")]
    [Route("rest/getTranscodeDecision.view")]
    public async Task<IActionResult> GetTranscodeDecision()
    {
        var parameters = await ExtractAllParameters();
        var mediaId = parameters.GetValueOrDefault("mediaId", "");
        if (string.IsNullOrWhiteSpace(mediaId))
        {
            mediaId = parameters.GetValueOrDefault("id", "");
        }
        var format = parameters.GetValueOrDefault("f", "xml");

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(mediaId);
        if (!isExternal)
        {
            try
            {
                var result = await _proxyService.RelayRequestAsync("rest/getTranscodeDecision", Request, HttpContext.RequestAborted);
                if (result.StatusCode >= 400)
                {
                    return StatusCode(result.StatusCode);
                }
                var contentType = result.ContentType ?? $"application/{format}";
                return File(result.Body, contentType);
            }
            catch (HttpRequestException ex)
            {
                return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
            }
        }

        var protocol = Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? Request.Scheme;
        var song = await _metadataService.GetSongAsync(provider!, externalId!);
        if (song != null)
        {
            var mapping = await _localLibraryService.GetMappingForExternalSongAsync(provider!, externalId!);
            if (mapping != null)
            {
                song.LocalPath = mapping.LocalPath;
            }
        }

        return _responseBuilder.CreateTranscodeDecisionResponse(song, protocol);
    }

    /// <summary>
    /// Returns external song info if needed.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getSong")]
    [Route("rest/getSong.view")]
    public async Task<IActionResult> GetSong()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);

        if (!isExternal)
        {
            var result = await _proxyService.RelayAsync("rest/getSong", parameters);
            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }

        var localSongId = await _localLibraryService.GetLocalIdForExternalSongAsync(provider!, externalId!);
        if (!string.IsNullOrEmpty(localSongId))
        {
            parameters["id"] = localSongId;
            var localResult = await _proxyService.RelayAsync("rest/getSong", parameters);
            var localContentType = localResult.ContentType ?? $"application/{format}";
            return File(localResult.Body, localContentType);
        }

        var song = await _metadataService.GetSongAsync(provider!, externalId!);

        if (song == null)
        {
            return _responseBuilder.CreateError(format, 70, "Song not found");
        }

        return _responseBuilder.CreateSongResponse(format, song);
    }

    /// <summary>
    /// getAlbumInfo (and its ID3 variant). External ids have no record on the backing Subsonic
    /// server, which answers "not found"; clients that fetch info alongside the item (e.g.
    /// Music Assistant) then treat the album as missing. Info is optional metadata, so answer
    /// external ids with an empty info element.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getAlbumInfo")]
    [Route("rest/getAlbumInfo.view")]
    public Task<IActionResult> GetAlbumInfo() => GetItemInfo("rest/getAlbumInfo", "albumInfo");

    [HttpGet, HttpPost]
    [Route("rest/getAlbumInfo2")]
    [Route("rest/getAlbumInfo2.view")]
    public Task<IActionResult> GetAlbumInfo2() => GetItemInfo("rest/getAlbumInfo2", "albumInfo");

    private async Task<IActionResult> GetItemInfo(string endpoint, string elementName)
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        var (isExternal, _, _, _) = _localLibraryService.ParseExternalId(id);
        if (!isExternal && !PlaylistCurator.IsCuratorId(id))
        {
            var result = await _proxyService.RelayAsync(endpoint, parameters);
            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }

        return _responseBuilder.CreateEmptyElementResponse(format, elementName);
    }

    /// <summary>
    /// OpenSubsonic getLyricsBySongId. Local tracks are answered by the backing Subsonic
    /// server (which reads embedded and external .lrc lyrics). For an external, not-yet-local
    /// track we fetch synced lyrics live (LRCLIB) so the client shows them on the first listen,
    /// before the file has been downloaded and indexed.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getLyricsBySongId")]
    [Route("rest/getLyricsBySongId.view")]
    public async Task<IActionResult> GetLyricsBySongId()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);

        // Local track, or lyrics feature disabled: let the real Subsonic server answer.
        if (!isExternal || _lyricsService is not { Enabled: true })
        {
            try
            {
                var result = await _proxyService.RelayAsync("rest/getLyricsBySongId", parameters);
                var contentType = result.ContentType ?? $"application/{format}";
                return File(result.Body, contentType);
            }
            catch (HttpRequestException ex)
            {
                return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
            }
        }

        var song = await _metadataService.GetSongAsync(provider!, externalId!);
        if (song == null)
        {
            return _responseBuilder.CreateLyricsBySongIdResponse(format, null);
        }

        var lyrics = await _lyricsService.GetLyricsAsync(song, HttpContext.RequestAborted);
        return _responseBuilder.CreateLyricsBySongIdResponse(format, lyrics);
    }

    /// <summary>
    /// Merges local and external albums.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getArtist")]
    [Route("rest/getArtist.view")]
    public async Task<IActionResult> GetArtist()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        if (PlaylistCurator.IsCuratorId(id))
        {
            return _responseBuilder.CreateArtistResponse(format,
                new Artist { Id = id, Name = PlaylistCurator.NameFromId(id) }, new List<Album>());
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);

        if (isExternal)
        {
            var artist = await _metadataService.GetArtistAsync(provider!, externalId!);
            if (artist == null)
            {
                return _responseBuilder.CreateError(format, 70, "Artist not found");
            }

            var albums = await _metadataService.GetArtistAlbumsAsync(provider!, externalId!);
            
            // Fill artist info for each album (external API may not include it in artist/albums endpoint)
            foreach (var album in albums)
            {
                if (string.IsNullOrEmpty(album.Artist))
                {
                    album.Artist = artist.Name;
                }
                if (string.IsNullOrEmpty(album.ArtistId))
                {
                    album.ArtistId = artist.Id;
                }
            }

            // The library can hold albums the provider does not list, and a client that
            // navigated here from an external track would otherwise never see them.
            var (ownedAlbums, starred) = await GetLocalArtistAlbumsAsync(artist.Name, parameters, format);
            artist.Starred = starred;
            if (ownedAlbums.Count > 0)
            {
                var ownedTitles = ownedAlbums
                    .Select(a => StringNormalizer.CreateComparisonKey(a.Title))
                    .ToHashSet();

                albums = albums.Where(a => !ownedTitles.Contains(StringNormalizer.CreateComparisonKey(a.Title))).ToList();
            }

            return _responseBuilder.CreateArtistResponse(format, artist, albums,
                ownedAlbums.Select(a => a.Data).ToList());
        }

        var navidromeResult = await _proxyService.RelaySafeAsync("rest/getArtist", parameters);
        
        if (!navidromeResult.Success || navidromeResult.Body == null)
        {
            return _responseBuilder.CreateError(format, 70, "Artist not found");
        }

        var navidromeContent = Encoding.UTF8.GetString(navidromeResult.Body);
        var isJson = format == "json" || navidromeResult.ContentType?.Contains("json") == true;
        string artistName = "";
        string localArtistId = id; // Keep the local artist ID for merged albums
        var localAlbums = new List<object>();
        object? artistData = null;
        XElement? artistXml = null;

        if (isJson)
        {
            var jsonDoc = JsonDocument.Parse(navidromeContent);
            if (jsonDoc.RootElement.TryGetProperty("subsonic-response", out var response) &&
                response.TryGetProperty("artist", out var artistElement))
            {
                artistName = artistElement.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";
                artistData = _responseBuilder.ConvertSubsonicJsonElement(artistElement, true);
                
                if (artistElement.TryGetProperty("album", out var albums))
                {
                    foreach (var album in albums.EnumerateArray())
                    {
                        localAlbums.Add(_responseBuilder.ConvertSubsonicJsonElement(album, true));
                    }
                }
            }
        }
        else
        {
            artistXml = ParseNavidromeXmlElement(navidromeContent, "artist");
            artistName = artistXml?.Attribute("name")?.Value ?? "";
        }

        if (string.IsNullOrEmpty(artistName) || (isJson ? artistData == null : artistXml == null))
        {
            return File(navidromeResult.Body, navidromeResult.ContentType ?? "application/json");
        }

        var localAlbumNames = new HashSet<string>();
        foreach (var album in localAlbums)
        {
            if (album is Dictionary<string, object> dict && dict.TryGetValue("name", out var nameObj))
            {
                var normalizedName = StringNormalizer.CreateComparisonKey(nameObj?.ToString() ?? "");
                localAlbumNames.Add(normalizedName);
            }
        }
        foreach (var album in ChildElements(artistXml, "album"))
        {
            localAlbumNames.Add(StringNormalizer.CreateComparisonKey(album.Attribute("name")?.Value));
        }

        var candidates = await FindProviderArtistsAsync(artistName);

        var externalAlbums = new List<Album>();
        List<Album>? firstCandidateAlbums = null;

        foreach (var candidate in candidates.Take(5))
        {
            var candidateAlbums = await _metadataService.GetArtistAlbumsAsync(candidate.ExternalProvider!, candidate.ExternalId!);
            firstCandidateAlbums ??= candidateAlbums;

            if (localAlbumNames.Count == 0 ||
                candidateAlbums.Any(a => localAlbumNames.Contains(StringNormalizer.CreateComparisonKey(a.Title))))
            {
                externalAlbums = candidateAlbums;
                break;
            }
        }

        if (externalAlbums.Count == 0 && firstCandidateAlbums != null)
        {
            externalAlbums = firstCandidateAlbums;
        }

        // Fill artist info for each album (external API may not include it in artist/albums endpoint)
        // Use local artist ID and name so albums link back to the local artist
        foreach (var album in externalAlbums)
        {
            if (string.IsNullOrEmpty(album.Artist))
            {
                album.Artist = artistName;
            }
            album.ArtistId = localArtistId;
        }

        var newAlbums = externalAlbums
            .Where(a => !localAlbumNames.Contains(StringNormalizer.CreateComparisonKey(a.Title)))
            .ToList();

        // XML clients get the Navidrome artist element back untouched, external albums
        // appended, so their local albums keep every attribute the server sent.
        if (!isJson)
        {
            var ns = XNamespace.Get("http://subsonic.org/restapi");
            foreach (var externalAlbum in newAlbums)
            {
                artistXml!.Add(_responseBuilder.ConvertAlbumToXml(externalAlbum, ns));
            }
            artistXml!.SetAttributeValue("albumCount", ChildElements(artistXml, "album").Count());

            var doc = new XDocument(
                new XElement(ns + "subsonic-response",
                    new XAttribute("status", "ok"),
                    new XAttribute("version", "1.16.1"),
                    artistXml));

            return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
        }

        var mergedAlbums = localAlbums
            .Concat(newAlbums.Select(a => _responseBuilder.ConvertAlbumToJson(a)))
            .ToList();

        if (artistData is Dictionary<string, object> artistDict)
        {
            artistDict["album"] = mergedAlbums;
            artistDict["albumCount"] = mergedAlbums.Count;
        }

        return _responseBuilder.CreateJsonResponse(new
        {
            status = "ok",
            version = "1.16.1",
            artist = artistData
        });
    }

    /// <summary>
    /// The provider's artists named like a library artist, the one with the most albums first.
    /// </summary>
    private async Task<List<Artist>> FindProviderArtistsAsync(string artistName) =>
        (await _metadataService.SearchArtistsAsync(artistName, 20))
            .Where(a => !string.IsNullOrEmpty(a.ExternalId) && a.Name.Equals(artistName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.AlbumCount ?? 0)
            .ThenByDescending(a => string.Equals(a.Name, artistName, StringComparison.Ordinal))
            .ToList();

    private static readonly string[] CollaborationWords = { "feat", "featuring", "ft", "with", "and", "x" };

    /// <summary>
    /// True when a candidate album is credited to the same artist, allowing the provider to
    /// spell out collaborators the library leaves out, as in "No Etiquette feat. Rayna" or
    /// "Dion &amp; The Belmonts". A homonym like "Gary Grimes" does not extend "Grimes" and
    /// is rejected.
    /// </summary>
    private static bool IsSameArtistOrCollaboration(string? candidateArtist, string artistName)
    {
        var candidateKey = StringNormalizer.CreateComparisonKey(candidateArtist);
        var artistKey = StringNormalizer.CreateComparisonKey(artistName);

        if (candidateKey.Length == 0 || artistKey.Length == 0)
        {
            return false;
        }

        if (candidateKey == artistKey)
        {
            return true;
        }

        if (!ExtendsAtWordBoundary(candidateKey, artistKey))
        {
            return false;
        }

        var suffix = candidateKey[artistKey.Length..].TrimStart();
        if (suffix.StartsWith('&') || suffix.StartsWith(','))
        {
            return true;
        }

        var firstWord = suffix.Split(' ')[0].Trim('.');
        return CollaborationWords.Contains(firstWord);
    }

    /// <summary>
    /// True when an external album is the same release as a library album: same title and,
    /// when both sides know it, same release type, so a single never stands for the album
    /// sharing its name. The artist is checked by the caller.
    /// </summary>
    private static bool IsSameRelease(Album candidate, string albumName, IReadOnlyCollection<string> localReleaseTypes)
    {
        var albumKey = StringNormalizer.CreateComparisonKey(albumName);
        if (albumKey.Length == 0 || StringNormalizer.CreateComparisonKey(candidate.Title) != albumKey)
        {
            return false;
        }

        if (localReleaseTypes.Count == 0 || string.IsNullOrWhiteSpace(candidate.ReleaseType))
        {
            return true;
        }

        // Deezer says "compile" where tags say "compilation"
        static string Normalize(string type) => type.Trim().ToLowerInvariant() is "compile" ? "compilation" : type.Trim().ToLowerInvariant();
        var candidateType = Normalize(candidate.ReleaseType);
        return localReleaseTypes.Any(t => Normalize(t) == candidateType);
    }

    /// <summary>
    /// True when every library track is on the external album under the same name, written
    /// differently at most. A track only found remastered or edited there makes it another version.
    /// </summary>
    private static bool HoldsEveryTrack(Album external, IEnumerable<string?> localTitles)
    {
        var externalTitles = external.Songs.Select(s => TrackMatcher.CreateTrackKey(s.Title)).ToHashSet();
        return localTitles.All(t => externalTitles.Contains(TrackMatcher.CreateTrackKey(t)));
    }

    private static List<string> ReadReleaseTypes(JsonElement album)
    {
        return album.TryGetProperty("releaseTypes", out var types) && types.ValueKind == JsonValueKind.Array
            ? types.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : new List<string>();
    }

    private static bool ExtendsAtWordBoundary(string longer, string shorter)
    {
        return longer.Length > shorter.Length
            && longer.StartsWith(shorter, StringComparison.Ordinal)
            && !char.IsLetterOrDigit(longer[shorter.Length]);
    }

    /// <summary>
    /// Merges the provider catalogue into an artist's top songs.
    /// </summary>
    /// <remarks>
    /// Navidrome answers getTopSongs by intersecting the Last.fm ranking with the
    /// local library, so a sparse library returns one or two titles even when the
    /// provider carries the whole discography. Without this route the call fell
    /// through to the catch-all proxy and external results never reached the client.
    /// </remarks>
    [HttpGet, HttpPost]
    [Route("rest/getTopSongs")]
    [Route("rest/getTopSongs.view")]
    public async Task<IActionResult> GetTopSongs()
    {
        var parameters = await ExtractAllParameters();
        var artistName = parameters.GetValueOrDefault("artist", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(artistName))
        {
            return _responseBuilder.CreateError(format, 10, "Missing artist parameter");
        }

        var count = int.TryParse(parameters.GetValueOrDefault("count", "50"), out var parsedCount) && parsedCount > 0
            ? parsedCount
            : 50;

        var navidromeTask = _proxyService.RelaySafeAsync("rest/getTopSongs", parameters);
        var externalTask = SearchArtistCatalogSafeAsync(artistName, count);

        await Task.WhenAll(navidromeTask, externalTask);

        var navidromeResult = await navidromeTask;
        var externalSongs = await externalTask;

        if (!navidromeResult.Success || navidromeResult.Body == null)
        {
            return _responseBuilder.CreateResponse(format, "topSongs", new { });
        }

        // The merge below only builds JSON, so XML clients keep the untouched
        // relay. Same contract as getArtist.
        var isJson = format == "json" || navidromeResult.ContentType?.Contains("json") == true;
        if (!isJson)
        {
            return File(navidromeResult.Body, navidromeResult.ContentType ?? "application/xml");
        }

        var mergedSongs = new List<object>();
        var seenTitles = new HashSet<string>();

        try
        {
            using var jsonDoc = JsonDocument.Parse(Encoding.UTF8.GetString(navidromeResult.Body));
            if (jsonDoc.RootElement.TryGetProperty("subsonic-response", out var response) &&
                response.TryGetProperty("topSongs", out var topSongs) &&
                topSongs.TryGetProperty("song", out var songs) &&
                songs.ValueKind == JsonValueKind.Array)
            {
                foreach (var song in songs.EnumerateArray())
                {
                    mergedSongs.Add(_responseBuilder.ConvertSubsonicJsonElement(song, true));

                    if (song.TryGetProperty("title", out var title))
                    {
                        seenTitles.Add(StringNormalizer.CreateComparisonKey(title.GetString()));
                    }
                }
            }
        }
        catch (JsonException)
        {
            return File(navidromeResult.Body, navidromeResult.ContentType ?? "application/json");
        }

        foreach (var song in externalSongs)
        {
            if (mergedSongs.Count >= count)
            {
                break;
            }

            if (!IsSameArtistOrCollaboration(song.Artist, artistName))
            {
                continue;
            }

            if (!seenTitles.Add(StringNormalizer.CreateComparisonKey(song.Title)))
            {
                continue;
            }

            mergedSongs.Add(_responseBuilder.ConvertSongToJson(song));
        }

        if (mergedSongs.Count > count)
        {
            mergedSongs = mergedSongs.Take(count).ToList();
        }

        return _responseBuilder.CreateJsonResponse(new
        {
            status = "ok",
            version = "1.16.1",
            topSongs = new { song = mergedSongs }
        });
    }

    /// <summary>
    /// Looks the artist up on the provider. A provider outage must not cost the
    /// user the local songs, so failures degrade to an empty list.
    /// </summary>
    private async Task<List<Song>> SearchArtistCatalogSafeAsync(string artistName, int count)
    {
        try
        {
            // Ask wide: the provider ranks by relevance to the query, which mixes in
            // namesakes, and IsSameArtistOrCollaboration filters those out afterwards.
            return await _metadataService.SearchSongsAsync(artistName, Math.Max(count, 20) * 2);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "getTopSongs: provider lookup failed for {Artist}", artistName);
            return new List<Song>();
        }
    }

    /// <summary>
    /// Enriches local albums with external songs.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getAlbum")]
    [Route("rest/getAlbum.view")]
    public async Task<IActionResult> GetAlbum()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }
        
        // Check if this is an external playlist
        if (PlaylistIdHelper.IsExternalPlaylist(id))
        {
            var (playlist, tracks) = await LoadExternalPlaylistAsync(id);
            return playlist == null
                ? _responseBuilder.CreateError(format, 70, "Playlist not found")
                : _responseBuilder.CreatePlaylistAsAlbumResponse(format, playlist, tracks);
        }

        var (isExternal, albumProvider, _, albumExternalId) = _localLibraryService.ParseExternalId(id);

        if (isExternal)
        {
            var album = await _metadataService.GetAlbumAsync(albumProvider!, albumExternalId!);

            if (album == null)
            {
                return _responseBuilder.CreateError(format, 70, "Album not found");
            }

            return await TryGetSavedAlbumAsync(album, parameters, format)
                ?? _responseBuilder.CreateAlbumResponse(format, album);
        }

        var navidromeResult = await _proxyService.RelaySafeAsync("rest/getAlbum", parameters);
        
        if (!navidromeResult.Success || navidromeResult.Body == null)
        {
            return _responseBuilder.CreateError(format, 70, "Album not found");
        }

        var navidromeContent = Encoding.UTF8.GetString(navidromeResult.Body);
        var isJson = format == "json" || navidromeResult.ContentType?.Contains("json") == true;
        string albumName = "";
        string artistName = "";
        var localReleaseTypes = new List<string>();
        var localSongs = new List<object>();
        object? albumData = null;
        XElement? albumXml = null;

        if (isJson)
        {
            var jsonDoc = JsonDocument.Parse(navidromeContent);
            if (jsonDoc.RootElement.TryGetProperty("subsonic-response", out var response) &&
                response.TryGetProperty("album", out var albumElement))
            {
                albumName = albumElement.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";
                artistName = albumElement.TryGetProperty("artist", out var artist) ? artist.GetString() ?? "" : "";
                localReleaseTypes = ReadReleaseTypes(albumElement);
                albumData = _responseBuilder.ConvertSubsonicJsonElement(albumElement, true);
                
                if (albumElement.TryGetProperty("song", out var songs))
                {
                    foreach (var song in songs.EnumerateArray())
                    {
                        localSongs.Add(_responseBuilder.ConvertSubsonicJsonElement(song, true));
                    }
                }
            }
        }

        else
        {
            albumXml = ParseNavidromeXmlElement(navidromeContent, "album");
            albumName = albumXml?.Attribute("name")?.Value ?? "";
            artistName = albumXml?.Attribute("artist")?.Value ?? "";
            localReleaseTypes = ChildElements(albumXml, "releaseTypes").Select(e => e.Value).ToList();
        }

        if (string.IsNullOrEmpty(albumName) || string.IsNullOrEmpty(artistName) ||
            (isJson ? albumData == null : albumXml == null))
        {
            return File(navidromeResult.Body, navidromeResult.ContentType ?? "application/json");
        }

        var searchQuery = $"{artistName} {albumName}";
        var externalAlbumsSearch = await _metadataService.SearchAlbumsAsync(searchQuery, 5);
        Album? externalAlbum = null;

        // Only a candidate credited to the same artist can be merged, otherwise a homonym
        // such as "Gary Grimes" pours its tracks into an album by "Grimes".
        var sameArtistCandidates = externalAlbumsSearch
            .Where(c => IsSameArtistOrCollaboration(c.Artist, artistName))
            .ToList();

        var match = sameArtistCandidates.FirstOrDefault(c => IsSameRelease(c, albumName, localReleaseTypes));

        if (match != null)
        {
            externalAlbum = await _metadataService.GetAlbumAsync(match.ExternalProvider!, match.ExternalId!);
        }

        var localTitles = localSongs
            .Select(song => song is Dictionary<string, object> dict && dict.TryGetValue("title", out var titleObj) ? titleObj?.ToString() : null)
            .Concat(ChildElements(albumXml, "song").Select(song => song.Attribute("title")?.Value))
            .ToList();

        // Another version of the album, such as a remaster, stays a separate album
        if (externalAlbum != null && !HoldsEveryTrack(externalAlbum, localTitles))
        {
            externalAlbum = null;
        }

        var localSongTitles = localTitles.Select(TrackMatcher.CreateTrackKey).ToHashSet();
        var newSongs = externalAlbum?.Songs
            .Where(s => !localSongTitles.Contains(TrackMatcher.CreateTrackKey(s.Title)))
            .ToList() ?? new List<Song>();

        // XML clients get the Navidrome album element back untouched, missing tracks
        // appended, so their local songs keep every attribute the server sent.
        if (!isJson)
        {
            if (newSongs.Count == 0)
            {
                return File(navidromeResult.Body, navidromeResult.ContentType ?? "application/xml");
            }

            var ns = XNamespace.Get("http://subsonic.org/restapi");
            var albumId = albumXml!.Attribute("id")?.Value;
            var songElements = ChildElements(albumXml, "song").ToList();
            songElements.AddRange(newSongs.Select(s => _responseBuilder.ConvertSongToXml(s, ns, albumId)));

            foreach (var songElement in ChildElements(albumXml, "song").ToList())
            {
                songElement.Remove();
            }

            var orderedSongs = songElements
                .OrderBy(e => XmlAttributeInt(e, "discNumber"))
                .ThenBy(e => XmlAttributeInt(e, "track"))
                .ToList();

            albumXml.Add(orderedSongs);
            albumXml.SetAttributeValue("songCount", orderedSongs.Count);
            albumXml.SetAttributeValue("duration", orderedSongs.Sum(e => XmlAttributeInt(e, "duration")));

            var doc = new XDocument(
                new XElement(ns + "subsonic-response",
                    new XAttribute("status", "ok"),
                    new XAttribute("version", "1.16.1"),
                    albumXml));

            return new ContentResult { Content = doc.ToString(), ContentType = "application/xml; charset=utf-8" };
        }

        if (newSongs.Count > 0 && albumData is Dictionary<string, object> albumDict)
        {
            var mergedSongs = localSongs
                .Concat(newSongs.Select(s => _responseBuilder.ConvertSongToJson(s)))
                .OrderBy(s => s is Dictionary<string, object> dict && dict.TryGetValue("discNumber", out var discNumber)
                    ? Convert.ToInt32(discNumber)
                    : 0)
                .ThenBy(s => s is Dictionary<string, object> dict && dict.TryGetValue("track", out var track)
                    ? Convert.ToInt32(track)
                    : 0)
                .ToList();

            albumDict["song"] = mergedSongs;
            albumDict["songCount"] = mergedSongs.Count;

            var totalDuration = 0;
            foreach (var song in mergedSongs)
            {
                if (song is Dictionary<string, object> dict && dict.TryGetValue("duration", out var dur))
                {
                    totalDuration += Convert.ToInt32(dur);
                }
            }
            albumDict["duration"] = totalDuration;
        }

        return _responseBuilder.CreateJsonResponse(new
        {
            status = "ok",
            version = "1.16.1",
            album = albumData
        });
    }

    /// <summary>
    /// Proxies external covers. Uses type from ID to determine which API to call.
    /// Format: ext-{provider}-{type}-{id} (e.g., ext-deezer-artist-259, ext-deezer-album-96126)
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getCoverArt")]
    [Route("rest/getCoverArt.view")]
    public async Task<IActionResult> GetCoverArt()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");

        if (string.IsNullOrWhiteSpace(id))
        {
            return NotFound();
        }

        // Check if this is a playlist cover art request
        if (PlaylistIdHelper.IsExternalPlaylist(id))
        {
            try
            {
                var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);
                var playlistCover = await _coverArt.GetPlaylistCoverAsync(provider, externalId);
                return playlistCover == null ? NotFound() : CoverResult(playlistCover);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting playlist cover art for {Id}", id);
                return NotFound();
            }
        }

        var (isExternal, coverProvider, type, coverExternalId) = _localLibraryService.ParseExternalId(id);

        if (!isExternal)
        {
            try
            {
                var result = await _proxyService.RelayAsync("rest/getCoverArt", parameters);
                var contentType = result.ContentType ?? "image/jpeg";
                return File(result.Body, contentType);
            }
            catch
            {
                return NotFound();
            }
        }

        // The configured cover size whatever size is asked for
        try
        {
            var cover = await _coverArt.GetAsync(coverProvider!, type ?? "song", coverExternalId!);
            return cover == null ? NotFound() : CoverResult(cover);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting cover art for {Id}", id);
            return NotFound();
        }
    }

    #region Helper Methods

    // A provider cover never changes under its id, so clients may keep it
    private FileContentResult CoverResult(ExternalCoverArtService.CoverImage cover)
    {
        Response.Headers.CacheControl = "public, max-age=86400";
        return File(cover.Data, cover.ContentType);
    }

    /// <summary>
    /// Extracts a named element of a Subsonic XML response, or null when the payload is
    /// not the expected answer.
    /// </summary>
    private XElement? ParseNavidromeXmlElement(string content, string localName)
    {
        try
        {
            var root = XDocument.Parse(content).Root;
            if (root == null || root.Attribute("status")?.Value != "ok")
            {
                return null;
            }

            return root.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
        }
        catch (System.Xml.XmlException ex)
        {
            _logger.LogDebug(ex, "Could not parse the Subsonic {LocalName} XML response", localName);
            return null;
        }
    }

    private static IEnumerable<XElement> ChildElements(XElement? parent, string localName)
        => parent?.Elements().Where(e => e.Name.LocalName == localName) ?? Enumerable.Empty<XElement>();

    private static int XmlAttributeInt(XElement element, string name)
        => int.TryParse(element.Attribute(name)?.Value, out var value) ? value : 0;

    private readonly record struct OwnedAlbum(string Title, object Data);

    /// <summary>
    /// Returns the albums the library owns for an artist, matched by name, and when the user
    /// starred that artist. Empty when the backing Subsonic server knows no artist under that name.
    /// </summary>
    private async Task<(List<OwnedAlbum> Albums, string? Starred)> GetLocalArtistAlbumsAsync(
        string artistName, Dictionary<string, string> parameters, string format)
    {
        var albums = new List<OwnedAlbum>();
        string? starred = null;

        if (string.IsNullOrWhiteSpace(artistName))
        {
            return (albums, starred);
        }

        var localArtistId = await FindLocalArtistIdAsync(artistName, parameters);
        if (string.IsNullOrEmpty(localArtistId))
        {
            return (albums, starred);
        }

        var artistParameters = BuildJsonRelayParameters(parameters);
        artistParameters["id"] = localArtistId;
        // Keep the original album payload. Rebuilding it from the provider model loses
        // library metadata such as release types, play counts and the cover art ID.
        artistParameters["f"] = format == "json" ? "json" : "xml";

        var result = await _proxyService.RelaySafeAsync("rest/getArtist", artistParameters);
        if (!result.Success || result.Body == null)
        {
            return (albums, starred);
        }

        if (format != "json")
        {
            var artist = ParseNavidromeXmlElement(Encoding.UTF8.GetString(result.Body), "artist");
            foreach (var album in ChildElements(artist, "album"))
            {
                if (album.Attribute("id")?.Value is { Length: > 0 } &&
                    album.Attribute("name")?.Value is { Length: > 0 } title)
                {
                    albums.Add(new OwnedAlbum(title, _responseBuilder.ConvertSubsonicXmlElement(album, "album")));
                }
            }
            return (albums, artist?.Attribute("starred")?.Value);
        }

        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(result.Body));
            if (doc.RootElement.TryGetProperty("subsonic-response", out var response) &&
                response.TryGetProperty("artist", out var artistElement) &&
                artistElement.TryGetProperty("starred", out var starredElement))
            {
                starred = starredElement.GetString();
            }

            if (doc.RootElement.TryGetProperty("subsonic-response", out response) &&
                response.TryGetProperty("artist", out artistElement) &&
                artistElement.TryGetProperty("album", out var albumArray) &&
                albumArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var albumElement in albumArray.EnumerateArray())
                {
                    if (albumElement.TryGetProperty("id", out var id) && !string.IsNullOrEmpty(id.GetString()) &&
                        albumElement.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } title)
                    {
                        albums.Add(new OwnedAlbum(title, _responseBuilder.ConvertSubsonicJsonElement(albumElement, true)));
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Could not parse local albums of artist {ArtistName}", artistName);
        }

        return (albums, starred);
    }

    /// <summary>
    /// Looks up a local artist by name, keeping the richest one when the library holds homonyms.
    /// </summary>
    private async Task<string?> FindLocalArtistIdAsync(string artistName, Dictionary<string, string> parameters)
    {
        var searchParameters = BuildJsonRelayParameters(parameters);
        searchParameters["query"] = artistName;
        searchParameters["artistCount"] = "20";
        searchParameters["albumCount"] = "0";
        searchParameters["songCount"] = "0";

        var result = await _proxyService.RelaySafeAsync("rest/search3", searchParameters);
        if (!result.Success || result.Body == null)
        {
            return null;
        }

        var nameKey = StringNormalizer.CreateComparisonKey(artistName);

        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(result.Body));
            if (!doc.RootElement.TryGetProperty("subsonic-response", out var response) ||
                !response.TryGetProperty("searchResult3", out var searchResult) ||
                !searchResult.TryGetProperty("artist", out var artistArray) ||
                artistArray.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? bestId = null;
            var bestAlbumCount = -1;

            foreach (var artistElement in artistArray.EnumerateArray())
            {
                var name = artistElement.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                if (StringNormalizer.CreateComparisonKey(name) != nameKey)
                {
                    continue;
                }

                var id = artistElement.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                var albumCount = artistElement.TryGetProperty("albumCount", out var countElement) &&
                                 countElement.TryGetInt32(out var count)
                    ? count
                    : 0;

                if (albumCount > bestAlbumCount)
                {
                    bestId = id;
                    bestAlbumCount = albumCount;
                }
            }

            return bestId;
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Could not parse local artist search for {ArtistName}", artistName);
            return null;
        }
    }

    /// <summary>
    /// Copies the client credentials for a server-to-server relay, dropping the parameters
    /// of the incoming request and forcing JSON so the answer can be parsed whatever
    /// format the client asked for.
    /// </summary>
    private static Dictionary<string, string> BuildJsonRelayParameters(Dictionary<string, string> parameters)
    {
        var relayParameters = new Dictionary<string, string>(parameters);
        relayParameters.Remove("id");
        relayParameters.Remove("query");
        relayParameters.Remove("artistCount");
        relayParameters.Remove("albumCount");
        relayParameters.Remove("songCount");
        relayParameters["f"] = "json";
        return relayParameters;
    }

    private readonly record struct LibraryAlbum(string Id, string Name, string Artist, List<string> ReleaseTypes);

    /// <summary>
    /// Search lists an album once. An external album that is the same release as a library
    /// album in the results is left out, since opening the library album already adds its
    /// missing tracks. Other versions, editions or a single of the same name stay listed.
    /// </summary>
    private async Task DropExternalCopiesOfLibraryAlbumsAsync(List<object> localAlbums, SearchResult externalResult, Dictionary<string, string> parameters)
    {
        var library = localAlbums.Select(ReadLibraryAlbum).OfType<LibraryAlbum>().ToList();
        var collisions = externalResult.Albums
            .Where(a => !string.IsNullOrEmpty(a.ExternalProvider) && !string.IsNullOrEmpty(a.ExternalId))
            .Select(a => (External: a, Library: library
                .Where(l => IsSameArtistOrCollaboration(a.Artist, l.Artist) && IsSameRelease(a, l.Name, l.ReleaseTypes))
                .Select(l => (LibraryAlbum?)l)
                .FirstOrDefault()))
            .Where(c => c.Library != null)
            .ToList();
        if (collisions.Count == 0)
        {
            return;
        }

        var copies = await Task.WhenAll(collisions.Select(async c =>
        {
            try
            {
                var localTitles = await GetLibraryAlbumTitlesAsync(c.Library!.Value.Id, parameters);
                var external = localTitles == null ? null : await _metadataService.GetAlbumAsync(c.External.ExternalProvider!, c.External.ExternalId!);
                return external != null && HoldsEveryTrack(external, localTitles!) ? c.External : null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not compare album {AlbumId} with the library", c.External.Id);
                return null;
            }
        }));

        var hidden = copies.OfType<Album>().ToHashSet();
        externalResult.Albums = externalResult.Albums.Where(a => !hidden.Contains(a)).ToList();
    }

    /// <summary>
    /// The provider can return one release several times (re-uploads). Two external albums are
    /// listed once when they are the same release, by the same rule as library albums: same
    /// artist, title and release type, and one holds every track of the other. An explicit and
    /// a clean edition are two releases, so a known explicit flag that differs keeps them apart.
    /// The fuller one is kept, the provider's first on a tie. Tracklists are only fetched for
    /// albums that collide.
    /// </summary>
    private async Task DropDuplicateExternalAlbumsAsync(SearchResult externalResult)
    {
        var albums = externalResult.Albums
            .Where(a => !string.IsNullOrEmpty(a.ExternalProvider) && !string.IsNullOrEmpty(a.ExternalId))
            .ToList();
        bool Collide(Album a, Album b) =>
            !(a.IsExplicit.HasValue && b.IsExplicit.HasValue && a.IsExplicit != b.IsExplicit) &&
            IsSameArtistOrCollaboration(a.Artist, b.Artist) &&
            IsSameRelease(a, b.Title, string.IsNullOrWhiteSpace(b.ReleaseType) ? Array.Empty<string>() : new[] { b.ReleaseType });

        var colliding = albums
            .Where(a => albums.Any(b => !ReferenceEquals(a, b) && Collide(a, b)))
            .ToList();
        if (colliding.Count == 0)
        {
            return;
        }

        var fetched = await Task.WhenAll(colliding.Select(async a =>
        {
            try
            {
                return (Album: a, Full: await _metadataService.GetAlbumAsync(a.ExternalProvider!, a.ExternalId!));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not fetch album {AlbumId} to compare it", a.Id);
                return (Album: a, Full: (Album?)null);
            }
        }));
        var tracks = fetched
            .Where(f => f.Full != null && f.Full.Songs.Count > 0)
            .ToDictionary(f => f.Album, f => f.Full!);

        // A copy is hidden only when a kept album holds all of its tracks
        bool Covers(Album kept, Album copy) =>
            tracks.TryGetValue(kept, out var keptFull) && tracks.TryGetValue(copy, out var copyFull) &&
            HoldsEveryTrack(keptFull, copyFull.Songs.Select(s => s.Title));

        var result = new List<Album>();
        foreach (var album in externalResult.Albums)
        {
            if (!tracks.ContainsKey(album))
            {
                result.Add(album);
                continue;
            }

            var keptIndex = result.FindIndex(k => tracks.ContainsKey(k) && Collide(album, k) && (Covers(k, album) || Covers(album, k)));
            if (keptIndex < 0)
            {
                result.Add(album);
            }
            else if (!Covers(result[keptIndex], album))
            {
                result[keptIndex] = album; // this copy holds more: it takes the earlier one's place
            }
        }

        externalResult.Albums = result;
    }

    private static LibraryAlbum? ReadLibraryAlbum(object album)
    {
        if (album is Dictionary<string, object> dict)
        {
            string? Text(string key) => dict.TryGetValue(key, out var value) ? value?.ToString() : null;
            var types = dict.TryGetValue("releaseTypes", out var raw) && raw is IEnumerable<object> list
                ? list.Select(t => t?.ToString()).OfType<string>().ToList()
                : new List<string>();
            var id = Text("id");
            return id == null ? null : new LibraryAlbum(id, Text("name") ?? Text("title") ?? "", Text("artist") ?? "", types);
        }

        if (album is XElement element && element.Attribute("id")?.Value is { } xmlId)
        {
            return new LibraryAlbum(
                xmlId,
                element.Attribute("name")?.Value ?? element.Attribute("title")?.Value ?? "",
                element.Attribute("artist")?.Value ?? "",
                ChildElements(element, "releaseTypes").Select(e => e.Value).ToList());
        }

        return null;
    }

    private async Task<List<string?>?> GetLibraryAlbumTitlesAsync(string albumId, Dictionary<string, string> parameters)
    {
        var relayParameters = BuildJsonRelayParameters(parameters);
        relayParameters["id"] = albumId;
        var result = await _proxyService.RelaySafeAsync("rest/getAlbum", relayParameters);
        if (!result.Success || result.Body == null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(result.Body);
        if (!doc.RootElement.TryGetProperty("subsonic-response", out var response) ||
            !response.TryGetProperty("album", out var album))
        {
            return null;
        }

        return album.TryGetProperty("song", out var songs) && songs.ValueKind == JsonValueKind.Array
            ? songs.EnumerateArray()
                .Select(s => s.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null)
                .ToList()
            : new List<string?>();
    }

    private async Task<IActionResult> MergeSearchResultsAsync(
        (byte[]? Body, string? ContentType, bool Success) subsonicResult,
        SearchResult externalResult,
        List<ExternalPlaylist> playlistResult,
        string format,
        Dictionary<string, string> parameters)
    {
        var (localSongs, localAlbums, localArtists) = subsonicResult.Success && subsonicResult.Body != null
            ? _modelMapper.ParseSearchResponse(subsonicResult.Body, subsonicResult.ContentType)
            : (new List<object>(), new List<object>(), new List<object>());

        await DropExternalCopiesOfLibraryAlbumsAsync(localAlbums, externalResult, parameters);
        await DropDuplicateExternalAlbumsAsync(externalResult);

        var isJson = format == "json" || subsonicResult.ContentType?.Contains("json") == true;
        var (mergedSongs, mergedAlbums, mergedArtists) = _modelMapper.MergeSearchResults(
            localSongs, 
            localAlbums, 
            localArtists, 
            externalResult,
            playlistResult,
            isJson);

        if (isJson)
        {
            return _responseBuilder.CreateJsonResponse(new
            {
                status = "ok",
                version = "1.16.1",
                searchResult3 = new
                {
                    song = mergedSongs,
                    album = mergedAlbums,
                    artist = mergedArtists
                }
            });
        }
        else
        {
            var ns = XNamespace.Get("http://subsonic.org/restapi");
            var searchResult3 = new XElement(ns + "searchResult3");
            
            foreach (var artist in mergedArtists.Cast<XElement>())
            {
                searchResult3.Add(artist);
            }
            foreach (var album in mergedAlbums.Cast<XElement>())
            {
                searchResult3.Add(album);
            }
            foreach (var song in mergedSongs.Cast<XElement>())
            {
                searchResult3.Add(song);
            }

            var doc = new XDocument(
                new XElement(ns + "subsonic-response",
                    new XAttribute("status", "ok"),
                    new XAttribute("version", "1.16.1"),
                    searchResult3
                )
            );

            return Content(doc.ToString(), "application/xml; charset=utf-8");
        }
    }

    private string GetContentType(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension switch
        {
            ".mp3" => "audio/mpeg",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".wav" => "audio/wav",
            ".aac" => "audio/aac",
            _ => "audio/mpeg"
        };
    }

    #endregion

    /// <summary>
    /// Stars (favorites) an item. For external playlists and albums, this triggers a full download.
    /// In Cache mode, starring an external song moves it from cache to permanent storage.
    /// External song IDs are resolved to local Subsonic IDs when possible.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/star")]
    [Route("rest/star.view")]
    public async Task<IActionResult> Star()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");

        var artistNotInLibrary = await ReplaceExternalArtistIdsAsync(parameters);
        if (artistNotInLibrary != null)
        {
            return _responseBuilder.CreateError(format, 70,
                $"Artist '{artistNotInLibrary}' is not in the library, only artists of the library can be starred");
        }

        // Check if this is a playlist
        var playlistId = GetExternalPlaylistIdFromStarParameters(parameters);
        if (!string.IsNullOrEmpty(playlistId) && PlaylistIdHelper.IsExternalPlaylist(playlistId))
        {
            if (_playlistSyncService == null)
            {
                return _responseBuilder.CreateError(format, 0, "Playlist functionality is not enabled");
            }
            
            _logger.LogInformation("Starring external playlist {PlaylistId}, triggering download", playlistId);
            
            // In Cache mode, download directly to permanent storage
            var forcePermanent = _subsonicSettings.StorageMode == StorageMode.Cache;
            
            // Trigger playlist download in background
            _ = Task.Run(async () =>
            {
                try
                {
                    await _playlistSyncService.DownloadFullPlaylistAsync(playlistId, forcePermanent);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to download playlist {PlaylistId}", playlistId);
                }
            });
            
            // Return success response immediately
            return _responseBuilder.CreateResponse(format, "starred", new { });
        }

        var (isExternalAlbum, albumProvider, albumExternalId, rawAlbumId) = GetExternalAlbumFromStarParameters(parameters);
        if (isExternalAlbum)
        {
            _logger.LogInformation("Starring external album {AlbumId}, triggering full download", rawAlbumId);
            // In Cache mode, download directly to permanent storage
            if (_subsonicSettings.StorageMode == StorageMode.Cache)
            {
                _downloadService.DownloadFullAlbumInBackgroundToPermanent(albumProvider!, albumExternalId!);
            }
            else
            {
                _downloadService.DownloadFullAlbumInBackground(albumProvider!, albumExternalId!);
            }

            if (_subsonicSettings.StarMode == StarMode.DownloadAndFavorite)
            {
                StarAlbumOnceLocalInBackground(albumProvider!, albumExternalId!, parameters);
            }
            return _responseBuilder.CreateResponse(format, "starred", new { });
        }

        // Check if this is an external song in Cache mode
        if (_subsonicSettings.StorageMode == StorageMode.Cache && parameters.TryGetValue("id", out var id) && !id.Contains(','))
        {
            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
            if (isExternal && string.Equals(type, "song", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(provider) && !string.IsNullOrEmpty(externalId))
            {
                _logger.LogInformation("Starring external song in Cache mode: {Provider}:{ExternalId}", provider, externalId);
                
                var permanentized = await _downloadService.PermanentizeCachedSongAsync(provider, externalId);
                if (permanentized)
                {
                    _logger.LogInformation("Successfully permanentized cached song {Provider}:{ExternalId}", provider, externalId);
                }

                StarOnceLocalInBackground(provider, externalId, parameters, download: !permanentized);
                return _responseBuilder.CreateResponse(format, "starred", new { });
            }
        }

        // In Permanent mode, resolve external song IDs to local Subsonic IDs
        var starResolution = await ResolveExternalSongIdIfPossible(parameters, "star");
        if (starResolution is { IsExternalSong: true, Resolved: false })
        {
            // Songs not local yet are downloaded, and starred once in the library.
            // DownloadSongToPermanentAsync cascades to the full album in Album download mode.
            var ids = SplitIds(parameters["id"]);
            foreach (var songId in ids)
            {
                var (songProvider, songExternalId) = ParseExternalSongId(songId);
                if (songProvider == null)
                {
                    continue;
                }

                _logger.LogInformation(
                    "Starring external song not yet local: {Provider}:{ExternalId}, triggering download",
                    songProvider, songExternalId);
                StarOnceLocalInBackground(songProvider, songExternalId!, parameters, download: true);
            }

            var libraryIds = ids.Where(songId => ParseExternalSongId(songId).Provider == null).ToList();
            if (libraryIds.Count == 0 && !parameters.ContainsKey("albumId") && !parameters.ContainsKey("artistId"))
            {
                return _responseBuilder.CreateResponse(format, "starred", new { });
            }

            parameters["id"] = string.Join(',', libraryIds);
            if (libraryIds.Count == 0)
            {
                parameters.Remove("id");
            }
        }
        
        // For non-external items or Permanent mode, relay to real Subsonic server
        try
        {
            var result = await _proxyService.RelayAsync("rest/star", parameters);
            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }
        catch (HttpRequestException ex)
        {
            return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads a starred external song if needed and, with StarMode=DownloadAndFavorite, stars it
    /// on the Subsonic server once it is in the library. The client got its answer already, so the
    /// star is sent with its credentials after the download and the scan.
    /// </summary>
    private void StarOnceLocalInBackground(string provider, string externalId, Dictionary<string, string> parameters, bool download)
    {
        var favorite = _subsonicSettings.StarMode == StarMode.DownloadAndFavorite;
        if (!download && !favorite)
        {
            return;
        }

        var starParameters = new Dictionary<string, string>(parameters);
        var stopping = _hostApplicationLifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            try
            {
                if (download)
                {
                    await _downloadService.DownloadSongToPermanentAsync(provider, externalId, stopping);
                    _logger.LogInformation("Successfully downloaded starred song {Provider}:{ExternalId}", provider, externalId);
                }

                if (!favorite)
                {
                    return;
                }

                var localId = await _localLibraryService.WaitForLocalIdAfterScanAsync(provider, externalId, stopping);
                if (string.IsNullOrEmpty(localId))
                {
                    _logger.LogWarning("Starred song {Provider}:{ExternalId} is not in the library after the scan, star not forwarded",
                        provider, externalId);
                    return;
                }

                starParameters["id"] = localId;
                await _proxyService.RelayAsync("rest/star", starParameters);
                _logger.LogInformation("Starred {Provider}:{ExternalId} as local song {LocalId}", provider, externalId, localId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to star song {Provider}:{ExternalId}", provider, externalId);
            }
        });
    }

    /// <summary>
    /// Stars a starred external album on the Subsonic server once it is in the library. Its first
    /// track is downloaded first, so waiting for it joins the album download; the library album
    /// is then found through that track.
    /// </summary>
    private void StarAlbumOnceLocalInBackground(string provider, string albumExternalId, Dictionary<string, string> parameters)
    {
        var starParameters = new Dictionary<string, string>(parameters);
        var stopping = _hostApplicationLifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            try
            {
                var album = await _metadataService.GetAlbumAsync(provider, albumExternalId);
                var firstTrack = album?.Songs.FirstOrDefault(s => !string.IsNullOrEmpty(s.ExternalId));
                if (firstTrack == null)
                {
                    _logger.LogWarning("Starred album {Provider}:{AlbumId} has no track to find it by, star not forwarded", provider, albumExternalId);
                    return;
                }

                await _downloadService.DownloadSongToPermanentAsync(provider, firstTrack.ExternalId!, stopping);
                var songId = await _localLibraryService.WaitForLocalIdAfterScanAsync(provider, firstTrack.ExternalId!, stopping);
                var albumId = songId == null ? null : await GetLibraryAlbumIdAsync(songId, starParameters);
                if (albumId == null)
                {
                    _logger.LogWarning("Starred album {Provider}:{AlbumId} is not in the library after the scan, star not forwarded",
                        provider, albumExternalId);
                    return;
                }

                starParameters.Remove("id");
                starParameters["albumId"] = albumId;
                await _proxyService.RelayAsync("rest/star", starParameters);
                _logger.LogInformation("Starred album {Provider}:{AlbumId} as local album {LocalId}", provider, albumExternalId, albumId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to star album {Provider}:{AlbumId}", provider, albumExternalId);
            }
        });
    }

    /// <summary>
    /// A saved provider link can point at the library copy once every track has been indexed.
    /// Check the mappings locally, then ask the current user's server for one song and its album.
    /// A partial import, stale mapping or different edition leaves the provider page intact.
    /// </summary>
    private async Task<IActionResult?> TryGetSavedAlbumAsync(Album album, Dictionary<string, string> parameters, string format)
    {
        if (album.Songs.Count == 0 || (album.SongCount.HasValue && album.SongCount != album.Songs.Count) ||
            string.IsNullOrWhiteSpace(album.Title) || string.IsNullOrWhiteSpace(album.Artist))
        {
            return null;
        }

        try
        {
            var ids = new List<string>();
            foreach (var track in album.Songs)
            {
                if (string.IsNullOrEmpty(track.ExternalProvider) || string.IsNullOrEmpty(track.ExternalId))
                    return null;

                var mapping = await _localLibraryService.GetMappingForExternalSongAsync(track.ExternalProvider, track.ExternalId);
                if (string.IsNullOrEmpty(mapping?.LocalSubsonicId))
                    return null;

                ids.Add(mapping.LocalSubsonicId);
            }

            if (ids.Distinct().Count() != ids.Count)
                return null;

            var albumId = await GetLibraryAlbumIdAsync(ids[0], parameters);
            if (string.IsNullOrEmpty(albumId))
                return null;

            var lookup = new Dictionary<string, string>(parameters) { ["id"] = albumId };
            var result = await _proxyService.RelaySafeAsync("rest/getAlbum", lookup);
            if (!result.Success || result.Body == null)
                return null;

            bool Matches(string? id, string? name, string? artist, int year, int count,
                List<string> types, IEnumerable<string?> songs) =>
                id == albumId && name != null && name.Equals(album.Title, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(artist, album.Artist, StringComparison.OrdinalIgnoreCase) &&
                (year == 0 || album.Year is null or 0 || year == album.Year) &&
                count == ids.Count && IsSameRelease(album, name, types) && songs.SequenceEqual(ids);

            if (format == "json")
            {
                using var doc = JsonDocument.Parse(result.Body);
                if (!doc.RootElement.TryGetProperty("subsonic-response", out var response) ||
                    !response.TryGetProperty("status", out var status) || status.GetString() != "ok" ||
                    !response.TryGetProperty("album", out var local) ||
                    !local.TryGetProperty("song", out var songs) || songs.ValueKind != JsonValueKind.Array)
                    return null;

                static string? Read(JsonElement element, string key) =>
                    element.TryGetProperty(key, out var value) ? value.GetString() : null;

                if (!Matches(Read(local, "id"), Read(local, "name"), Read(local, "artist"),
                        local.TryGetProperty("year", out var year) ? year.GetInt32() : 0,
                        local.TryGetProperty("songCount", out var count) ? count.GetInt32() : 0,
                        ReadReleaseTypes(local), songs.EnumerateArray().Select(song => Read(song, "id"))))
                    return null;

                return File(result.Body, "application/json");
            }

            var xml = ParseNavidromeXmlElement(Encoding.UTF8.GetString(result.Body), "album");
            if (xml == null || !Matches(xml.Attribute("id")?.Value, xml.Attribute("name")?.Value,
                    xml.Attribute("artist")?.Value, XmlAttributeInt(xml, "year"), XmlAttributeInt(xml, "songCount"),
                    ChildElements(xml, "releaseTypes").Select(t => t.Value).ToList(),
                    ChildElements(xml, "song").Select(song => song.Attribute("id")?.Value)))
                return null;

            return File(result.Body, "application/xml");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not verify the library copy of album {AlbumId}", album.Id);
            return null;
        }
    }

    private async Task<string?> GetLibraryAlbumIdAsync(string songId, Dictionary<string, string> parameters)
    {
        var relayParameters = BuildJsonRelayParameters(parameters);
        relayParameters.Remove("albumId");
        relayParameters["id"] = songId;
        var result = await _proxyService.RelaySafeAsync("rest/getSong", relayParameters);
        if (!result.Success || result.Body == null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(result.Body);
        return doc.RootElement.TryGetProperty("subsonic-response", out var response) &&
               response.TryGetProperty("song", out var song) &&
               song.TryGetProperty("albumId", out var albumId) && albumId.ValueKind == JsonValueKind.String
            ? albumId.GetString()
            : null;
    }

    /// <summary>
    /// Removes favorite from an item. External song IDs are resolved to local Subsonic IDs when possible.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/unstar")]
    [Route("rest/unstar.view")]
    public async Task<IActionResult> Unstar()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");

        var artistNotInLibrary = await ReplaceExternalArtistIdsAsync(parameters);
        if (artistNotInLibrary != null)
        {
            return _responseBuilder.CreateError(format, 70,
                $"Artist '{artistNotInLibrary}' is not in the library, only artists of the library can be unstarred");
        }

        var unstarResolution = await ResolveExternalSongIdIfPossible(parameters, "unstar");
        if (unstarResolution is { IsExternalSong: true, Resolved: false })
        {
            return _responseBuilder.CreateError(format, 70,
                "External song could not be unstarred because it is not available locally.");
        }

        try
        {
            var result = await _proxyService.RelayAsync("rest/unstar", parameters);
            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }
        catch (HttpRequestException ex)
        {
            return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
        }
    }

    /// <summary>
    /// Scrobbles songs. External song IDs are resolved to local Subsonic IDs when possible. A play
    /// of a song that is still downloading is relayed once the library has it.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/scrobble")]
    [Route("rest/scrobble.view")]
    public async Task<IActionResult> Scrobble()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");

        var scrobbleResolution = await ResolveExternalSongIdIfPossible(parameters, "scrobble");
        if (scrobbleResolution is { IsExternalSong: true, Resolved: false })
        {
            // "Now playing" only makes sense right away, and cached songs never reach the library
            var isPlay = !string.Equals(parameters.GetValueOrDefault("submission"), "false", StringComparison.OrdinalIgnoreCase);
            if (!isPlay || _subsonicSettings.StorageMode == StorageMode.Cache || !DeferPendingScrobbles(parameters))
            {
                return _responseBuilder.CreateResponse(format, "scrobble", new { });
            }
        }

        try
        {
            var result = await _proxyService.RelayAsync("rest/scrobble", parameters);
            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }
        catch (HttpRequestException ex)
        {
            return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
        }
    }

    /// <summary>
    /// Updates a playlist. External songs already in the library are added right away; the
    /// others are downloaded and added once the library has them, as the client does not wait.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/updatePlaylist")]
    [Route("rest/updatePlaylist.view")]
    public async Task<IActionResult> UpdatePlaylist()
    {
        var parameters = await ExtractAllParameters();
        var pending = await ReplaceExternalSongIdsAsync(parameters, "songIdToAdd");
        return await RelayPlaylistChangeAsync("rest/updatePlaylist", parameters, pending);
    }

    /// <summary>
    /// Creates a playlist, or replaces its songs. External songs are handled as in updatePlaylist.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/createPlaylist")]
    [Route("rest/createPlaylist.view")]
    public async Task<IActionResult> CreatePlaylist()
    {
        var parameters = await ExtractAllParameters();
        var pending = await ReplaceExternalSongIdsAsync(parameters, "songId");
        return await RelayPlaylistChangeAsync("rest/createPlaylist", parameters, pending);
    }

    /// <summary>
    /// Puts the library id of each external song of a parameter in its place, and takes out the
    /// external songs the library does not have yet. Those are returned, in request order.
    /// </summary>
    private async Task<List<string>> ReplaceExternalSongIdsAsync(Dictionary<string, string> parameters, string key)
    {
        var pending = new List<string>();
        if (!parameters.TryGetValue(key, out var rawIds) || string.IsNullOrWhiteSpace(rawIds))
        {
            return pending;
        }

        var ids = new List<string>();
        foreach (var songId in SplitIds(rawIds))
        {
            var (provider, externalId) = ParseExternalSongId(songId);
            var localId = provider == null ? songId
                : await _localLibraryService.GetLocalIdForExternalSongAsync(provider, externalId!);
            if (string.IsNullOrEmpty(localId))
            {
                pending.Add(songId);
            }
            else
            {
                ids.Add(localId);
            }
        }

        if (ids.Count == 0)
        {
            parameters.Remove(key);
        }
        else
        {
            parameters[key] = string.Join(',', ids);
        }

        return pending;
    }

    private async Task<IActionResult> RelayPlaylistChangeAsync(string endpoint, Dictionary<string, string> parameters, List<string> pending)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        try
        {
            var result = await _proxyService.RelayAsync(endpoint, parameters);
            if (pending.Count > 0)
            {
                var (ok, createdId) = ReadPlaylistChange(result.Body);
                var playlistId = parameters.GetValueOrDefault("playlistId") ?? createdId;
                if (!ok || string.IsNullOrEmpty(playlistId))
                {
                    _logger.LogWarning("The Subsonic server did not take the playlist change, {Count} external songs not added", pending.Count);
                }
                else
                {
                    AddToPlaylistOnceLocalInBackground(playlistId, pending, parameters);
                }
            }

            var contentType = result.ContentType ?? $"application/{format}";
            return File(result.Body, contentType);
        }
        catch (HttpRequestException ex)
        {
            return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether a Subsonic response to a playlist change, JSON or XML, is a success, and the id
    /// of the playlist it returns if any.
    /// </summary>
    private static (bool Ok, string? PlaylistId) ReadPlaylistChange(byte[] body)
    {
        try
        {
            if (body.Length > 0 && body[0] == (byte)'{')
            {
                using var doc = JsonDocument.Parse(body);
                var response = doc.RootElement.GetProperty("subsonic-response");
                var id = response.TryGetProperty("playlist", out var playlist) && playlist.TryGetProperty("id", out var idElement)
                    ? idElement.ToString()
                    : null;
                return (response.GetProperty("status").GetString() == "ok", id);
            }

            var root = XDocument.Parse(Encoding.UTF8.GetString(body)).Root;
            return (root?.Attribute("status")?.Value == "ok",
                root?.Elements().FirstOrDefault(e => e.Name.LocalName == "playlist")?.Attribute("id")?.Value);
        }
        catch (Exception)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Downloads external songs and adds them to a playlist once the library has them, with the
    /// credentials of the user who asked.
    /// </summary>
    private void AddToPlaylistOnceLocalInBackground(string playlistId, List<string> songIds, Dictionary<string, string> parameters)
    {
        var updateParameters = parameters
            .Where(kv => AuthParameters.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        updateParameters["f"] = "json";
        updateParameters["playlistId"] = playlistId;
        var stopping = _hostApplicationLifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            var localIds = new List<string>();
            foreach (var songId in songIds)
            {
                try
                {
                    var localId = await ResolvePlaylistSongIdAsync(songId, stopping);
                    if (!string.IsNullOrEmpty(localId))
                    {
                        localIds.Add(localId);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to download {SongId} for playlist {PlaylistId}", songId, playlistId);
                }
            }

            if (localIds.Count == 0)
            {
                return;
            }

            try
            {
                updateParameters["songIdToAdd"] = string.Join(',', localIds);
                await _proxyService.RelayAsync("rest/updatePlaylist", updateParameters);
                _logger.LogInformation("Added {Count} downloaded songs to playlist {PlaylistId}", localIds.Count, playlistId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to add downloaded songs to playlist {PlaylistId}", playlistId);
            }
        });
    }

    private static readonly HashSet<string> AuthParameters = new(StringComparer.Ordinal)
    {
        "u", "p", "t", "s", "v", "c", "apiKey"
    };

    private string GetExternalPlaylistIdFromStarParameters(Dictionary<string, string> parameters)
    {
        // Clients may send the playlist ID as "id" or "albumId" depending on the client
        // (playlists are presented as albums, so most clients use "albumId")
        var id = parameters.GetValueOrDefault("id", "");
        if (!string.IsNullOrEmpty(id) && PlaylistIdHelper.IsExternalPlaylist(id))
        {
            return id;
        }

        var albumId = parameters.GetValueOrDefault("albumId", "");
        if (!string.IsNullOrEmpty(albumId) && PlaylistIdHelper.IsExternalPlaylist(albumId))
        {
            return albumId;
        }

        return string.Empty;
    }

    /// <summary>
    /// Replaces the external song ids in "id" by their library ids. A client may send several ids
    /// at once; ids that are not in the library yet are kept as they are.
    /// </summary>
    private async Task<(bool IsExternalSong, bool Resolved)> ResolveExternalSongIdIfPossible(Dictionary<string, string> parameters, string endpoint)
    {
        if (!parameters.TryGetValue("id", out var rawIds) || string.IsNullOrWhiteSpace(rawIds))
        {
            return (false, false);
        }

        var ids = SplitIds(rawIds);
        var isExternalSong = false;
        var resolved = true;
        for (var i = 0; i < ids.Count; i++)
        {
            var (provider, externalId) = ParseExternalSongId(ids[i]);
            if (provider == null)
            {
                continue;
            }

            isExternalSong = true;
            var localId = await _localLibraryService.GetLocalIdForExternalSongAsync(provider, externalId!);
            if (string.IsNullOrEmpty(localId))
            {
                _logger.LogInformation("Could not resolve external {Endpoint} ID {ExternalId} to a local ID", endpoint, ids[i]);
                resolved = false;
                continue;
            }

            _logger.LogInformation("Resolved {Endpoint} ID {ExternalId} to local ID {LocalId}", endpoint, ids[i], localId);
            ids[i] = localId;
        }

        parameters["id"] = string.Join(',', ids);
        return (isExternalSong, isExternalSong && resolved);
    }

    private static readonly TimeSpan ScrobbleWaitLimit = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Takes the songs the library does not have yet out of a scrobble, and relays each of them
    /// later with the time it was played at. Returns whether songs are left to relay now.
    /// </summary>
    private bool DeferPendingScrobbles(Dictionary<string, string> parameters)
    {
        var ids = SplitIds(parameters["id"]);
        var times = SplitIds(parameters.GetValueOrDefault("time", ""));
        var hasTimes = times.Count == ids.Count;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

        var readyIds = new List<string>();
        var readyTimes = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            var (provider, externalId) = ParseExternalSongId(ids[i]);
            var time = hasTimes ? times[i] : now;
            if (provider == null)
            {
                readyIds.Add(ids[i]);
                readyTimes.Add(time);
                continue;
            }

            ScrobbleOnceLocalInBackground(provider, externalId!, time, parameters);
        }

        parameters["id"] = string.Join(',', readyIds);
        parameters["time"] = string.Join(',', readyTimes);
        return readyIds.Count > 0;
    }

    private void ScrobbleOnceLocalInBackground(string provider, string externalId, string time, Dictionary<string, string> parameters)
    {
        var scrobbleParameters = new Dictionary<string, string>(parameters) { ["time"] = time };
        var stopping = _hostApplicationLifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            try
            {
                var localId = await _localLibraryService.WaitForLocalIdAsync(provider, externalId, ScrobbleWaitLimit, stopping);
                if (string.IsNullOrEmpty(localId))
                {
                    _logger.LogWarning("Song {Provider}:{ExternalId} did not reach the library in time, scrobble dropped", provider, externalId);
                    return;
                }

                scrobbleParameters["id"] = localId;
                await _proxyService.RelayAsync("rest/scrobble", scrobbleParameters);
                _logger.LogInformation("Scrobbled {Provider}:{ExternalId} as local song {LocalId}", provider, externalId, localId);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to scrobble song {Provider}:{ExternalId}", provider, externalId);
            }
        });
    }

    private static List<string> SplitIds(string rawIds) =>
        rawIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>
    /// The provider and id of an external song id, or nulls for any other id.
    /// </summary>
    private (string? Provider, string? ExternalId) ParseExternalSongId(string id)
    {
        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
        return isExternal && string.Equals(type, "song", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(provider) && !string.IsNullOrEmpty(externalId)
            ? (provider, externalId)
            : (null, null);
    }

    /// <summary>
    /// Puts in place of each external artist of "artistId" the library artist of the same name.
    /// The Subsonic server keeps the favorites, and it only knows its own artists. Returns the
    /// first artist the library does not have, or null when all were found.
    /// </summary>
    private async Task<string?> ReplaceExternalArtistIdsAsync(Dictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("artistId", out var rawIds) || string.IsNullOrWhiteSpace(rawIds))
        {
            return null;
        }

        var ids = SplitIds(rawIds);
        for (var i = 0; i < ids.Count; i++)
        {
            if (PlaylistCurator.IsCuratorId(ids[i]))
            {
                return ids[i];
            }

            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(ids[i]);
            if (!isExternal || !string.Equals(type, "artist", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(externalId))
            {
                continue;
            }

            var artist = await _metadataService.GetArtistAsync(provider, externalId);
            var localId = artist == null ? null : await FindLocalArtistIdAsync(artist.Name, parameters);
            if (localId == null)
            {
                return artist?.Name ?? ids[i];
            }

            ids[i] = localId;
        }

        parameters["artistId"] = string.Join(',', ids);
        return null;
    }

    private (bool IsExternalAlbum, string? Provider, string? ExternalId, string RawAlbumId) GetExternalAlbumFromStarParameters(Dictionary<string, string> parameters)
    {
        var id = parameters.GetValueOrDefault("id", "");
        if (TryParseExternalAlbumId(id, out var provider, out var externalId))
        {
            return (true, provider, externalId, id);
        }

        var albumId = parameters.GetValueOrDefault("albumId", "");
        if (TryParseExternalAlbumId(albumId, out provider, out externalId))
        {
            return (true, provider, externalId, albumId);
        }

        return (false, null, null, string.Empty);
    }

    private bool TryParseExternalAlbumId(string id, out string? provider, out string? externalId)
    {
        provider = null;
        externalId = null;

        if (string.IsNullOrWhiteSpace(id) || PlaylistIdHelper.IsExternalPlaylist(id))
        {
            return false;
        }

        var (isExternal, parsedProvider, type, parsedExternalId) = _localLibraryService.ParseExternalId(id);
        if (!isExternal || !string.Equals(type, "album", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrEmpty(parsedProvider) || string.IsNullOrEmpty(parsedExternalId))
        {
            return false;
        }

        provider = parsedProvider;
        externalId = parsedExternalId;
        return true;
    }

    private async Task<string?> ResolvePlaylistSongIdAsync(string songId, CancellationToken cancellationToken)
    {
        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(songId);

        if (!isExternal || !string.Equals(type, "song", StringComparison.OrdinalIgnoreCase))
        {
            return songId;
        }

        if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(externalId))
        {
            return null;
        }

        // Song already has a local Subsonic ID.
        var localId = await _localLibraryService.GetLocalIdForExternalSongAsync(provider, externalId);
        if (!string.IsNullOrEmpty(localId))
        {
            return localId;
        }

        _logger.LogInformation("Song {SongId} is not available locally yet. Downloading before playlist update.", songId);
        if (!await _downloadService.PermanentizeCachedSongAsync(provider, externalId, cancellationToken))
        {
           await _downloadService.DownloadSongToPermanentAsync(provider, externalId, cancellationToken);
        }

        localId = await _localLibraryService.WaitForLocalIdAfterScanAsync(provider, externalId, cancellationToken);
        if (!string.IsNullOrEmpty(localId))
        {
            return localId;
        }

        _logger.LogWarning(
            "Could not resolve local Subsonic ID for external song {Provider}:{ExternalId} after download and scan",
            provider,
            externalId);

        return null;
    }

    /// <summary>
    /// Extension added to getOpenSubsonicExtensions so clients can tell they talk to the
    /// server through octo-fiesta, where external (ext-) items may trigger provider downloads.
    /// </summary>
    public const string ProxyExtensionName = "octoFiesta";
    public const int ProxyExtensionVersion = 1;

    // Generic endpoint to handle all subsonic API calls
    /// <summary>
    /// External playlists are shown as albums, but a client may also open one as a playlist.
    /// Any other playlist is the Subsonic server's.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getPlaylist")]
    [Route("rest/getPlaylist.view")]
    public async Task<IActionResult> GetPlaylist()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        if (!PlaylistIdHelper.IsExternalPlaylist(id))
        {
            return await GenericEndpoint(Request.Path.Value!.TrimStart('/'));
        }

        var format = parameters.GetValueOrDefault("f", "xml");
        var (playlist, tracks) = await LoadExternalPlaylistAsync(id);
        return playlist == null
            ? _responseBuilder.CreateError(format, 70, "Playlist not found")
            : _responseBuilder.CreatePlaylistResponse(format, playlist, tracks);
    }

    private async Task<(ExternalPlaylist? Playlist, List<Song> Tracks)> LoadExternalPlaylistAsync(string id)
    {
        try
        {
            var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);
            var playlist = await _metadataService.GetPlaylistAsync(provider, externalId);
            if (playlist == null)
            {
                return (null, new List<Song>());
            }

            var tracks = await _metadataService.GetPlaylistTracksAsync(provider, externalId);

            // Add all tracks to playlist cache so when they're played, we know they belong to this playlist
            if (_playlistSyncService != null)
            {
                foreach (var track in tracks)
                {
                    if (!string.IsNullOrEmpty(track.ExternalId))
                    {
                        _playlistSyncService.AddTrackToPlaylistCache($"ext-{provider}-{track.ExternalId}", id);
                    }
                }

                _logger.LogDebug("Added {TrackCount} tracks to playlist cache for {PlaylistId}", tracks.Count, id);
            }

            return (playlist, tracks);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting playlist {Id}", id);
            return (null, new List<Song>());
        }
    }

    [HttpGet, HttpPost]
    [Route("{**endpoint}")]
    public async Task<IActionResult> GenericEndpoint(string endpoint)
    {
        // Capture credentials from any request (including catch-all)
        var parameters = await ExtractAllParameters();
        
        try
        {
            var result = await _proxyService.RelayRequestAsync(endpoint, Request, HttpContext.RequestAborted);
            
            if (result.StatusCode >= 400)
            {
                if (result.StatusCode == StatusCodes.Status416RangeNotSatisfiable &&
                    result.Headers.TryGetValue("Content-Range", out var range))
                {
                    Response.Headers.ContentRange = range;
                }
                return StatusCode(result.StatusCode);
            }

            foreach (var header in result.Headers)
            {
                Response.Headers[header.Key] = header.Value;
            }

            // The upstream server already applied the range. Do not send the slice as a whole file.
            if (result.StatusCode == StatusCodes.Status206PartialContent)
            {
                Response.StatusCode = result.StatusCode;
                return File(result.Body, result.ContentType ?? "application/octet-stream");
            }

            var contentType = result.ContentType ?? "application/xml; charset=utf-8";
            // Navidrome supports playbackReport, but external IDs have no Navidrome record
            // until a download is indexed. Do not advertise an extension the proxy cannot
            // honor for every song; clients still use the standard scrobble endpoint.
            if (endpoint.Equals("rest/getOpenSubsonicExtensions", StringComparison.OrdinalIgnoreCase) ||
                endpoint.Equals("rest/getOpenSubsonicExtensions.view", StringComparison.OrdinalIgnoreCase))
            {
                var isJsonp = contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("jsonp", StringComparison.OrdinalIgnoreCase);
                if (isJsonp || contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    var body = Encoding.UTF8.GetString(result.Body);
                    var jsonStart = 0;
                    var jsonEnd = body.Length;
                    if (isJsonp)
                    {
                        jsonStart = body.IndexOf('(') + 1;
                        jsonEnd = body.LastIndexOf(')');
                        if (jsonStart == 0 || jsonEnd <= jsonStart)
                        {
                            return File(result.Body, contentType);
                        }
                    }

                    var response = JsonNode.Parse(body[jsonStart..jsonEnd])!;
                    if (response["subsonic-response"] is JsonObject subsonicResponse)
                    {
                        if (subsonicResponse["openSubsonicExtensions"] is not JsonArray extensions)
                        {
                            extensions = new JsonArray();
                            subsonicResponse["openSubsonicExtensions"] = extensions;
                        }

                        for (var i = extensions.Count - 1; i >= 0; i--)
                        {
                            var name = extensions[i]?["name"]?.GetValue<string>();
                            if (name == "playbackReport" || name == ProxyExtensionName)
                            {
                                extensions.RemoveAt(i);
                            }
                        }

                        extensions.Add(new JsonObject
                        {
                            ["name"] = ProxyExtensionName,
                            ["versions"] = new JsonArray(ProxyExtensionVersion)
                        });
                    }
                    var filteredBody = body[..jsonStart] + response.ToJsonString() + body[jsonEnd..];
                    return File(Encoding.UTF8.GetBytes(filteredBody), contentType);
                }

                var xml = XDocument.Parse(Encoding.UTF8.GetString(result.Body));
                xml.Root?.Elements().Where(e => e.Name.LocalName == "openSubsonicExtensions" &&
                    (string?)e.Attribute("name") is "playbackReport" or ProxyExtensionName).Remove();
                if (xml.Root != null)
                {
                    var ns = xml.Root.Name.Namespace;
                    xml.Root.Add(new XElement(ns + "openSubsonicExtensions",
                        new XAttribute("name", ProxyExtensionName),
                        new XElement(ns + "versions", ProxyExtensionVersion)));
                }
                return File(Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting)), contentType);
            }

            return File(result.Body, contentType);
        }
        catch (HttpRequestException ex)
        {
            var format = parameters.GetValueOrDefault("f", "xml");
            return _responseBuilder.CreateError(format, 0, $"Error connecting to Subsonic server: {ex.Message}");
        }
    }
}
