using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Controllers;

/// <summary>
/// Similar artists and similar songs, which Navidrome only finds in the library.
/// </summary>
public partial class SubsonicController
{
    // Navidrome's own cap
    private const int MaxSimilarSongs = 500;

    [HttpGet, HttpPost]
    [Route("rest/getArtistInfo")]
    [Route("rest/getArtistInfo.view")]
    public Task<IActionResult> GetArtistInfo() => GetArtistInfo("rest/getArtistInfo", "artistInfo");

    [HttpGet, HttpPost]
    [Route("rest/getArtistInfo2")]
    [Route("rest/getArtistInfo2.view")]
    public Task<IActionResult> GetArtistInfo2() => GetArtistInfo("rest/getArtistInfo2", "artistInfo2");

    /// <summary>
    /// Adds the provider's similar artists after those of the library. Navidrome lists artists
    /// missing from the library under the id -1 when asked to, and those the provider also
    /// gives are replaced by the provider's, which can be opened.
    /// </summary>
    private async Task<IActionResult> GetArtistInfo(string endpoint, string elementName)
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");
        var count = ReadCount(parameters, 20, int.MaxValue);

        if (PlaylistCurator.IsCuratorId(id))
        {
            return _responseBuilder.CreateEmptyElementResponse(format, elementName);
        }

        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
        if (isExternal)
        {
            var similar = _subsonicSettings.ExternalSimilarArtists && type == "artist"
                ? await GetSimilarArtistsSafeAsync(provider!, externalId!, count)
                : new List<Artist>();
            return _responseBuilder.CreateArtistInfoResponse(format, elementName, similar);
        }

        if (!_subsonicSettings.ExternalSimilarArtists)
        {
            var relayed = await _proxyService.RelayAsync(endpoint, parameters);
            return File(relayed.Body, relayed.ContentType ?? $"application/{format}");
        }

        var navidromeTask = _proxyService.RelaySafeAsync(endpoint, parameters);
        var artistTask = GetLibraryElementAsync("rest/getArtist", "artist", parameters);
        await Task.WhenAll(navidromeTask, artistTask);

        var navidromeResult = await navidromeTask;
        if (!navidromeResult.Success || navidromeResult.Body == null)
        {
            return _responseBuilder.CreateEmptyElementResponse(format, elementName);
        }

        var artistName = await artistTask is { } artist && artist.TryGetProperty("name", out var name) ? name.GetString() : null;
        var candidate = string.IsNullOrEmpty(artistName) ? null : (await FindProviderArtistsAsync(artistName)).FirstOrDefault();
        if (candidate == null)
        {
            return File(navidromeResult.Body, navidromeResult.ContentType ?? $"application/{format}");
        }

        var external = await GetSimilarArtistsSafeAsync(candidate.ExternalProvider!, candidate.ExternalId!, count);
        var isJson = format == "json" || navidromeResult.ContentType?.Contains("json") == true;
        var merged = isJson
            ? MergeSimilarArtistsJson(navidromeResult.Body, elementName, artistName!, external, count)
            : MergeSimilarArtistsXml(navidromeResult.Body, elementName, artistName!, external, count);

        return merged ?? File(navidromeResult.Body, navidromeResult.ContentType ?? $"application/{format}");
    }

    private IActionResult? MergeSimilarArtistsJson(byte[] body, string elementName, string artistName, List<Artist> external, int count)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root?["subsonic-response"]?[elementName] is not JsonObject info)
        {
            return null;
        }

        var local = info["similarArtist"] is JsonArray array
            ? array.Where(a => a is JsonObject).Select(a => (Node: a!, Name: (string?)a!["name"], Present: (string?)a!["id"] != "-1")).ToList()
            : [];
        var merged = MergeSimilarArtists(local, artistName, external, count,
            a => JsonSerializer.SerializeToNode(_responseBuilder.ConvertArtistToJson(a))!);

        info["similarArtist"] = new JsonArray(merged.Select(n => n.DeepClone()).ToArray());
        return Content(root.ToJsonString(), "application/json; charset=utf-8");
    }

    private IActionResult? MergeSimilarArtistsXml(byte[] body, string elementName, string artistName, List<Artist> external, int count)
    {
        var info = ParseNavidromeXmlElement(Encoding.UTF8.GetString(body), elementName);
        if (info == null)
        {
            return null;
        }

        var local = ChildElements(info, "similarArtist")
            .Select(a => (Node: a, Name: a.Attribute("name")?.Value, Present: a.Attribute("id")?.Value != "-1"))
            .ToList();
        var merged = MergeSimilarArtists(local, artistName, external, count,
            a => _responseBuilder.ConvertSimilarArtistToXml(a, info.Name.Namespace));

        foreach (var (node, _, _) in local)
        {
            node.Remove();
        }
        info.Add(merged);

        return new ContentResult { Content = info.Document!.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// Library artists first, then the provider's that are neither the artist itself nor one
    /// of them, then the artists Navidrome knows only by name that the provider did not give.
    /// </summary>
    private static List<TNode> MergeSimilarArtists<TNode>(
        List<(TNode Node, string? Name, bool Present)> local, string artistName, List<Artist> external, int count,
        Func<Artist, TNode> convert)
    {
        var seen = local.Where(e => e.Present).Select(e => StringNormalizer.CreateComparisonKey(e.Name)).ToHashSet();
        seen.Add(StringNormalizer.CreateComparisonKey(artistName));

        var added = external.Where(a => seen.Add(StringNormalizer.CreateComparisonKey(a.Name))).ToList();

        return local.Where(e => e.Present).Select(e => e.Node)
            .Concat(added.Select(convert))
            .Concat(local.Where(e => !e.Present && seen.Add(StringNormalizer.CreateComparisonKey(e.Name))).Select(e => e.Node))
            .Take(count)
            .ToList();
    }

    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs")]
    [Route("rest/getSimilarSongs.view")]
    public Task<IActionResult> GetSimilarSongs() => GetSimilarSongs("rest/getSimilarSongs", "similarSongs");

    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs2")]
    [Route("rest/getSimilarSongs2.view")]
    public Task<IActionResult> GetSimilarSongs2() => GetSimilarSongs("rest/getSimilarSongs2", "similarSongs2");

    /// <summary>
    /// Clients ask for similar songs to start an instant mix or a radio, from a song or an
    /// artist, and Navidrome takes either id on both endpoints. The provider's own radio started
    /// from the same song or artist is mixed with the library's songs, one after the other, or
    /// replaces them with SimilarSongsMode=Provider.
    /// </summary>
    /// <remarks>
    /// Clients play the song a radio starts from first and remove it from the answer
    /// themselves, by its id. The provider's copy has another id, so it is left out, or the
    /// song would play twice.
    /// </remarks>
    private async Task<IActionResult> GetSimilarSongs(string endpoint, string elementName)
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");
        var count = ReadCount(parameters, 50, MaxSimilarSongs);

        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
        if (isExternal)
        {
            var radio = _subsonicSettings.SimilarSongsMode != SimilarSongsMode.Library
                ? await GetExternalSeedRadioAsync(provider!, type, externalId!, count)
                : new List<Song>();
            return _responseBuilder.CreateSongListResponse(format, elementName, radio);
        }

        if (_subsonicSettings.SimilarSongsMode == SimilarSongsMode.Provider)
        {
            var radio = await GetLibrarySeedRadioAsync(id, parameters, count);
            if (radio.Count > 0)
            {
                return _responseBuilder.CreateSongListResponse(format, elementName, radio);
            }
        }

        if (_subsonicSettings.SimilarSongsMode != SimilarSongsMode.Mixed)
        {
            var relayed = await _proxyService.RelayAsync(endpoint, parameters);
            return File(relayed.Body, relayed.ContentType ?? $"application/{format}");
        }

        var navidromeTask = _proxyService.RelaySafeAsync(endpoint, parameters);
        var radioTask = GetLibrarySeedRadioAsync(id, parameters, count);
        await Task.WhenAll(navidromeTask, radioTask);

        var navidromeResult = await navidromeTask;
        var external = await radioTask;
        if (!navidromeResult.Success || navidromeResult.Body == null)
        {
            return _responseBuilder.CreateSongListResponse(format, elementName, external);
        }

        var isJson = format == "json" || navidromeResult.ContentType?.Contains("json") == true;
        var merged = isJson
            ? MergeSimilarSongsJson(navidromeResult.Body, elementName, external, count)
            : MergeSimilarSongsXml(navidromeResult.Body, elementName, external, count);

        return merged ?? File(navidromeResult.Body, navidromeResult.ContentType ?? $"application/{format}");
    }

    private IActionResult? MergeSimilarSongsJson(byte[] body, string elementName, List<Song> external, int count)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root?["subsonic-response"] is not JsonObject response || response["status"]?.GetValue<string>() != "ok")
        {
            return null;
        }

        var info = response[elementName] as JsonObject ?? new JsonObject();
        response[elementName] = info;

        var local = info["song"] is JsonArray array
            ? array.Where(s => s is JsonObject)
                .Select(s => (Node: s!, Track: LocalLibraryService.ReadTrackInfo(JsonSerializer.Deserialize<JsonElement>(s!.ToJsonString()))))
                .ToList()
            : [];
        var merged = InterleaveSimilarSongs(local.Select(e => e.Node).ToList(), local.Select(e => e.Track).ToList(), external, count,
            s => JsonSerializer.SerializeToNode(_responseBuilder.ConvertSongToJson(s))!);

        info["song"] = new JsonArray(merged.Select(n => n.DeepClone()).ToArray());
        return Content(root.ToJsonString(), "application/json; charset=utf-8");
    }

    private IActionResult? MergeSimilarSongsXml(byte[] body, string elementName, List<Song> external, int count)
    {
        var content = Encoding.UTF8.GetString(body);
        XElement? root;
        try
        {
            root = XDocument.Parse(content).Root;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        if (root == null || root.Attribute("status")?.Value != "ok")
        {
            return null;
        }

        var ns = root.Name.Namespace;
        var info = ChildElements(root, elementName).FirstOrDefault();
        if (info == null)
        {
            info = new XElement(ns + elementName);
            root.Add(info);
        }

        var local = ChildElements(info, "song").ToList();
        var tracks = local.Select(s => new TrackInfo(
            s.Attribute("title")?.Value,
            s.Attribute("artist")?.Value,
            int.TryParse(s.Attribute("duration")?.Value, out var duration) ? duration : null)).ToList();
        var merged = InterleaveSimilarSongs(local, tracks, external, count, s => _responseBuilder.ConvertSongToXml(s, ns));

        foreach (var song in local)
        {
            song.Remove();
        }
        info.Add(merged);

        return new ContentResult { Content = root.Document!.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>
    /// The library's songs and the provider's one after the other, the provider's that the
    /// library already holds left out, until there are enough.
    /// </summary>
    private static List<TNode> InterleaveSimilarSongs<TNode>(
        List<TNode> local, List<TrackInfo> localTracks, List<Song> external, int count, Func<Song, TNode> convert)
    {
        var added = external
            .Where(s => !localTracks.Any(t => TrackMatcher.IsMatch(ToTrackInfo(s), t)))
            .Select(convert)
            .ToList();

        var merged = new List<TNode>();
        for (var i = 0; merged.Count < count && (i < local.Count || i < added.Count); i++)
        {
            if (i < local.Count) merged.Add(local[i]);
            if (i < added.Count && merged.Count < count) merged.Add(added[i]);
        }

        return merged;
    }

    /// <summary>
    /// The provider's radio for a song, an artist or an album's artist of the provider.
    /// </summary>
    private async Task<List<Song>> GetExternalSeedRadioAsync(string provider, string? type, string externalId, int count)
    {
        try
        {
            switch (type)
            {
                case "song":
                    var seed = await _metadataService.GetSongAsync(provider, externalId);
                    return WithoutSeed(await _metadataService.GetSongRadioAsync(provider, externalId, count + 1),
                        externalId, seed == null ? null : ToTrackInfo(seed), count);
                case "artist":
                    return Distinct(await _metadataService.GetArtistRadioAsync(provider, externalId, count), count);
                case "album":
                    var album = await _metadataService.GetAlbumAsync(provider, externalId);
                    var (_, artistProvider, _, artistId) = _localLibraryService.ParseExternalId(album?.ArtistId ?? "");
                    return artistId == null
                        ? new List<Song>()
                        : Distinct(await _metadataService.GetArtistRadioAsync(artistProvider!, artistId, count), count);
                default:
                    return new List<Song>();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider radio failed for {Provider} {Type} {Id}", provider, type, externalId);
            return new List<Song>();
        }
    }

    /// <summary>
    /// The provider's radio for a library song, found by the download it came from or by its
    /// tags, or for a library artist or album's artist, found by name.
    /// </summary>
    private async Task<List<Song>> GetLibrarySeedRadioAsync(string id, Dictionary<string, string> parameters, int count)
    {
        try
        {
            var mapping = await _localLibraryService.GetMappingForLocalIdAsync(id);
            if (mapping != null)
            {
                var radio = await _metadataService.GetSongRadioAsync(mapping.ExternalProvider, mapping.ExternalId, count + 1);
                if (radio.Count > 0)
                {
                    return WithoutSeed(radio, mapping.ExternalId, new TrackInfo(mapping.Title, mapping.Artist, Isrc: mapping.Isrc), count);
                }
            }

            if (await GetLibraryElementAsync("rest/getSong", "song", parameters) is { } song)
            {
                var track = LocalLibraryService.ReadTrackInfo(song);
                var match = await FindProviderSongAsync(track);
                return match == null
                    ? new List<Song>()
                    : WithoutSeed(await _metadataService.GetSongRadioAsync(match.ExternalProvider!, match.ExternalId!, count + 1),
                        match.ExternalId!, track, count);
            }

            var artistName = await GetLibraryElementAsync("rest/getArtist", "artist", parameters) is { } artist
                             && artist.TryGetProperty("name", out var name)
                ? name.GetString()
                : await GetLibraryElementAsync("rest/getAlbum", "album", parameters) is { } album
                  && album.TryGetProperty("artist", out var albumArtist)
                    ? albumArtist.GetString()
                    : null;

            var candidate = string.IsNullOrEmpty(artistName) ? null : (await FindProviderArtistsAsync(artistName)).FirstOrDefault();
            return candidate == null
                ? new List<Song>()
                : Distinct(await _metadataService.GetArtistRadioAsync(candidate.ExternalProvider!, candidate.ExternalId!, count), count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider radio failed for library item {Id}", id);
            return new List<Song>();
        }
    }

    /// <summary>
    /// The provider's recording of a library song, matched by ISRC or by title and artist.
    /// </summary>
    private async Task<Song?> FindProviderSongAsync(TrackInfo track)
    {
        var query = $"{TrackMatcher.PrimaryArtist(track.Artist)} {TrackMatcher.CleanTitle(track.Title)}".Trim();
        if (query.Length == 0)
        {
            return null;
        }

        var candidates = await _metadataService.SearchSongsAsync(query, 10);
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c.ExternalId) && TrackMatcher.IsMatch(ToTrackInfo(c), track));
    }

    /// <summary>
    /// A radio without the song it starts from, which some providers open it with, nor the
    /// same recording twice.
    /// </summary>
    private static List<Song> WithoutSeed(List<Song> radio, string seedId, TrackInfo? seed, int count) =>
        Distinct(radio.Where(s => s.ExternalId != seedId && (seed == null || !TrackMatcher.IsMatch(ToTrackInfo(s), seed))).ToList(), count);

    private static List<Song> Distinct(List<Song> songs, int count)
    {
        var kept = new List<Song>();
        foreach (var song in songs)
        {
            if (kept.Count >= count) break;
            if (!kept.Any(k => TrackMatcher.IsMatch(ToTrackInfo(song), ToTrackInfo(k))))
            {
                kept.Add(song);
            }
        }

        return kept;
    }

    private static TrackInfo ToTrackInfo(Song song) =>
        new(song.Title, song.Artist, song.Duration, song.Isrc, song.Artists.Select(a => a.Name).ToList());

    /// <summary>
    /// The element the backing Subsonic server answers an id with, asked in JSON whatever the
    /// client asked, or null when it has no such item.
    /// </summary>
    private async Task<JsonElement?> GetLibraryElementAsync(string endpoint, string elementName, Dictionary<string, string> parameters)
    {
        var json = new Dictionary<string, string>(parameters) { ["f"] = "json" };
        var result = await _proxyService.RelaySafeAsync(endpoint, json);
        if (!result.Success || result.Body == null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.Body);
            return doc.RootElement.TryGetProperty("subsonic-response", out var response)
                   && response.TryGetProperty("status", out var status) && status.GetString() == "ok"
                   && response.TryGetProperty(elementName, out var element)
                ? element.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<List<Artist>> GetSimilarArtistsSafeAsync(string provider, string externalId, int count)
    {
        try
        {
            return await _metadataService.GetSimilarArtistsAsync(provider, externalId, count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider similar artists failed for {Provider} {Id}", provider, externalId);
            return new List<Artist>();
        }
    }

    private static int ReadCount(Dictionary<string, string> parameters, int fallback, int max) =>
        Math.Min(int.TryParse(parameters.GetValueOrDefault("count"), out var count) && count > 0 ? count : fallback, max);
}
