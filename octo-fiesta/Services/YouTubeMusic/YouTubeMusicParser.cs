using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// Reads the pages YouTube Music's web player is built from. Each item is described by the texts
/// it shows, split in runs, some of them linking to an artist, an album or a song.
/// </summary>
internal static partial class YouTubeMusicParser
{
    public const string ProviderName = "youtubemusic";

    private const string Separator = " • ";
    private const string ArtistPageType = "MUSIC_PAGE_TYPE_ARTIST";
    private const string AlbumPageType = "MUSIC_PAGE_TYPE_ALBUM";

    /// <summary>
    /// Covers are served at any size by changing the end of their address.
    /// </summary>
    public const int CoverSize = 544;
    public const int LargeCoverSize = 1200;

    [GeneratedRegex(@"^(?:(\d+):)?(\d+):(\d{2})$")]
    private static partial Regex DurationText();

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex YearText();

    [GeneratedRegex(@"=(?:[whsp\d-]|l\d+|rj|c)+$")]
    private static partial Regex ImageSize();

    private record Run(string Text, string? BrowseId, string? PageType, string? VideoId);

    #region Songs

    /// <summary>
    /// A song listed in search results, a playlist or an artist's top songs.
    /// </summary>
    public static Song? ParseListSong(JsonNode? item)
    {
        if (IsGreyedOut(item)) return null;

        var columns = FlexColumns(item);
        var titleRun = columns.ElementAtOrDefault(0)?.FirstOrDefault();
        var videoId = titleRun?.VideoId ?? (string?)item?["playlistItemData"]?["videoId"] ?? PlayVideoId(item);
        if (titleRun == null || videoId == null) return null;

        // Search results put artists, album and duration in one column, playlists in their own
        var details = columns.Skip(1).SelectMany(c => c.Count > 0 ? c.Prepend(new Run(Separator, null, null, null)) : c).ToList();
        var groups = SplitGroups(details);

        var artists = groups.FirstOrDefault(g => g.Any(r => r.PageType == ArtistPageType))
                      ?? groups.FirstOrDefault(g => !IsLabelGroup(g) && g.All(r => r.PageType != AlbumPageType && !IsDuration(r.Text) && !IsPlays(r.Text)));
        var album = details.FirstOrDefault(r => r.PageType == AlbumPageType);
        var duration = FixedColumnText(item) ?? details.Select(r => r.Text).LastOrDefault(IsDuration);

        return BuildSong(videoId, titleRun.Text, ToArtists(artists), album?.Text, album?.BrowseId,
            ParseDuration(duration), HasExplicitBadge(item), Thumbnail(item?["thumbnail"]));
    }

    /// <summary>
    /// A song of the queue the player builds, which carries its artists, album and year.
    /// </summary>
    public static Song? ParsePanelSong(JsonNode? panel)
    {
        var videoId = (string?)panel?["videoId"];
        if (videoId == null) return null;

        var byline = Runs(panel?["longBylineText"]);
        var groups = SplitGroups(byline);
        var album = byline.FirstOrDefault(r => r.PageType == AlbumPageType);
        var song = BuildSong(videoId, Text(panel?["title"]) ?? "",
            ToArtists(groups.FirstOrDefault()), album?.Text, album?.BrowseId,
            ParseDuration(Text(panel?["lengthText"])), HasExplicitBadge(panel), Thumbnail(panel?["thumbnail"]));
        song.Year = groups.Select(g => g.FirstOrDefault()?.Text).Where(t => t != null && YearText().IsMatch(t))
            .Select(t => (int?)int.Parse(t!, CultureInfo.InvariantCulture)).LastOrDefault();
        return song;
    }

    /// <summary>
    /// The songs of the queue the player builds, in its order.
    /// </summary>
    public static List<Song> ParsePanelSongs(JsonNode? next)
        => Find(next, "playlistPanelVideoRenderer").Select(ParsePanelSong).OfType<Song>().ToList();

    private static Song BuildSong(string videoId, string title, List<Artist> artists, string? album, string? albumId,
        int? duration, bool isExplicit, string? thumbnail)
    {
        return new Song
        {
            Title = title,
            Artist = artists.FirstOrDefault()?.Name ?? "",
            ArtistId = artists.FirstOrDefault(a => a.ExternalId != null)?.Id,
            Artists = artists,
            Album = album ?? "",
            AlbumId = albumId == null ? null : BuildId("album", albumId),
            Duration = duration,
            CoverArtUrl = Resize(thumbnail, CoverSize),
            CoverArtUrlLarge = Resize(thumbnail, LargeCoverSize),
            IsExplicit = isExplicit,
            ExplicitContentLyrics = isExplicit ? 1 : 0,
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = videoId,
            ExpectedFormat = YouTubeMusicDownloadService.ExpectedFormat
        };
    }

    #endregion

    #region Albums

    /// <summary>
    /// An album found by a search, whose details read "Album • Artist • 2001".
    /// </summary>
    public static Album? ParseSearchAlbum(JsonNode? item)
    {
        var browseId = (string?)item?["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
        var columns = FlexColumns(item);
        var title = columns.ElementAtOrDefault(0)?.FirstOrDefault()?.Text;
        if (browseId == null || title == null) return null;

        var groups = SplitGroups(columns.ElementAtOrDefault(1) ?? []);
        var artists = groups.FirstOrDefault(g => g.Any(r => r.PageType == ArtistPageType))
                      ?? groups.Skip(1).FirstOrDefault(g => !YearText().IsMatch(g[0].Text));
        return BuildAlbum(browseId, title, ToArtists(artists), groups.FirstOrDefault()?.FirstOrDefault()?.Text,
            ReadYear(groups), Thumbnail(item?["thumbnail"]), HasExplicitBadge(item));
    }

    /// <summary>
    /// An album shown as a tile on an artist's page, whose details read "Album • 2013".
    /// </summary>
    public static Album? ParseTileAlbum(JsonNode? item, Artist? artist)
    {
        var browseId = (string?)item?["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
        var title = Text(item?["title"]);
        if (browseId == null || !browseId.StartsWith("MPRE", StringComparison.Ordinal) || title == null) return null;

        var groups = SplitGroups(Runs(item?["subtitle"]));
        var artists = ToArtists(groups.FirstOrDefault(g => g.Any(r => r.PageType == ArtistPageType)));
        if (artists.Count == 0 && artist != null)
        {
            artists = [artist];
        }
        return BuildAlbum(browseId, title, artists, groups.FirstOrDefault()?.FirstOrDefault()?.Text, ReadYear(groups),
            Thumbnail(item?["thumbnailRenderer"]), HasExplicitBadge(item, "subtitleBadges"));
    }

    /// <summary>
    /// An album's page, with its tracks in order.
    /// </summary>
    public static Album? ParseAlbumPage(JsonNode? page, string browseId)
    {
        var header = Find(page, "musicResponsiveHeaderRenderer").FirstOrDefault();
        var title = Text(header?["title"]);
        if (header == null || title == null) return null;

        var groups = SplitGroups(Runs(header["subtitle"]));
        var artists = ToArtists(Runs(header["straplineTextOne"]));
        var album = BuildAlbum(browseId, title, artists, groups.FirstOrDefault()?.FirstOrDefault()?.Text, ReadYear(groups),
            Thumbnail(header["thumbnail"]), false);

        var tracks = Find(page, "musicShelfRenderer").FirstOrDefault()?["contents"]?.AsArray()
            .Select(t => t?["musicResponsiveListItemRenderer"]).Where(t => t != null && !IsGreyedOut(t)).ToList() ?? [];
        album.SongCount = tracks.Count;
        album.Songs = tracks.Select((t, i) => ParseAlbumTrack(t, album, artists, i + 1)).OfType<Song>().ToList();
        album.IsExplicit = album.Songs.Any(s => s.IsExplicit == true);
        return album;
    }

    private static Song? ParseAlbumTrack(JsonNode? item, Album album, List<Artist> albumArtists, int position)
    {
        var columns = FlexColumns(item);
        var titleRun = columns.ElementAtOrDefault(0)?.FirstOrDefault();
        var videoId = AudioTrackId(item) ?? titleRun?.VideoId ?? (string?)item?["playlistItemData"]?["videoId"];
        if (titleRun == null || videoId == null) return null;

        // Only tracks credited to other artists than the album's list them
        var trackArtists = ToArtists(SplitGroups(columns.ElementAtOrDefault(1) ?? []).FirstOrDefault(g => !IsPlays(g[0].Text)));
        var song = BuildSong(videoId, titleRun.Text, trackArtists.Count > 0 ? trackArtists : albumArtists.ToList(),
            album.Title, album.ExternalId, ParseDuration(FixedColumnText(item)), HasExplicitBadge(item), null);

        song.Track = int.TryParse(Text(item?["index"]), out var index) ? index : position;
        song.TotalTracks = album.SongCount;
        song.AlbumArtist = album.Artist;
        song.Year = album.Year;
        song.ReleaseType = album.ReleaseType;
        song.CoverArtUrl = album.CoverArtUrl;
        song.CoverArtUrlLarge = album.CoverArtUrlLarge;
        return song;
    }

    /// <summary>
    /// The audio recording of an album track. Without an account, albums list the official music
    /// video where there is one, but the track's credits link to the recording itself.
    /// </summary>
    private static string? AudioTrackId(JsonNode? item)
    {
        var credits = Find(item?["menu"], "browseId").Select(n => (string?)n).FirstOrDefault(id => id?.StartsWith("MPTC") == true);
        return credits?[4..];
    }

    private static Album BuildAlbum(string browseId, string title, List<Artist> artists, string? type, int? year,
        string? thumbnail, bool isExplicit) => new()
    {
        Id = BuildId("album", browseId),
        Title = title,
        Artist = string.Join(", ", artists.Select(a => a.Name)),
        ArtistId = artists.FirstOrDefault(a => a.ExternalId != null)?.Id,
        Year = year,
        ReleaseType = type is "Album" or "Single" or "EP" ? type.ToLowerInvariant() : null,
        CoverArtUrl = Resize(thumbnail, CoverSize),
        CoverArtUrlLarge = Resize(thumbnail, LargeCoverSize),
        IsExplicit = isExplicit,
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = browseId
    };

    #endregion

    #region Artists

    /// <summary>
    /// An artist found by a search.
    /// </summary>
    public static Artist? ParseSearchArtist(JsonNode? item)
    {
        var browseId = (string?)item?["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
        var name = FlexColumns(item).ElementAtOrDefault(0)?.FirstOrDefault()?.Text;
        return browseId == null || name == null ? null : BuildArtist(browseId, name, Thumbnail(item?["thumbnail"]));
    }

    /// <summary>
    /// An artist shown as a tile, such as those fans of another one also like.
    /// </summary>
    public static Artist? ParseTileArtist(JsonNode? item)
    {
        var browseId = (string?)item?["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
        var name = Text(item?["title"]);
        return browseId == null || !browseId.StartsWith("UC", StringComparison.Ordinal) || name == null
            ? null
            : BuildArtist(browseId, name, Thumbnail(item?["thumbnailRenderer"]));
    }

    /// <summary>
    /// An artist's page: the artist, the shelves of their releases, the artists their fans also
    /// like and the playlist of their radio.
    /// </summary>
    public static ArtistPage? ParseArtistPage(JsonNode? page, string browseId)
    {
        var header = page?["header"]?.AsObject().Select(p => p.Value).FirstOrDefault();
        var name = Text(header?["title"]);
        if (name == null) return null;

        var artist = BuildArtist(browseId, name, Thumbnail(header?["thumbnail"]));
        var releases = new List<ReleaseShelf>();
        var similar = new List<Artist>();
        foreach (var shelf in Find(page, "musicCarouselShelfRenderer"))
        {
            var basicHeader = shelf?["header"]?["musicCarouselShelfBasicHeaderRenderer"];
            var title = Text(basicHeader?["title"]);
            var items = shelf?["contents"]?.AsArray().Select(c => c?["musicTwoRowItemRenderer"]).ToList() ?? [];
            if (title is "Albums" or "Singles" or "EPs" or "Singles & EPs")
            {
                var more = basicHeader?["moreContentButton"]?["buttonRenderer"]?["navigationEndpoint"]?["browseEndpoint"];
                releases.Add(new ReleaseShelf(
                    items.Select(i => ParseTileAlbum(i, artist)).OfType<Album>().ToList(),
                    (string?)more?["browseId"], (string?)more?["params"]));
            }
            else if (title == "Fans might also like")
            {
                similar.AddRange(items.Select(ParseTileArtist).OfType<Artist>());
            }
        }

        var radio = (string?)header?["startRadioButton"]?["buttonRenderer"]?["navigationEndpoint"]?["watchEndpoint"]?["playlistId"];
        return new ArtistPage(artist, releases, similar, radio);
    }

    /// <summary>
    /// The full list of an artist's albums, or of their singles and EPs.
    /// </summary>
    public static List<Album> ParseDiscography(JsonNode? page, Artist artist)
        => Find(page, "musicTwoRowItemRenderer").Select(i => ParseTileAlbum(i, artist)).OfType<Album>().ToList();

    private static Artist BuildArtist(string browseId, string name, string? thumbnail) => new()
    {
        Id = BuildId("artist", browseId),
        Name = name,
        // Artist pictures are banners, cropped here to a square around their subject
        ImageUrl = Resize(thumbnail, CoverSize, crop: true),
        IsLocal = false,
        ExternalProvider = ProviderName,
        ExternalId = browseId
    };

    public record ReleaseShelf(List<Album> Albums, string? MoreBrowseId, string? MoreParams);

    public record ArtistPage(Artist Artist, List<ReleaseShelf> Releases, List<Artist> SimilarArtists, string? RadioPlaylistId);

    #endregion

    #region Playlists

    /// <summary>
    /// A playlist found by a search, whose details name its curator.
    /// </summary>
    public static ExternalPlaylist? ParseSearchPlaylist(JsonNode? item)
    {
        var browseId = (string?)item?["navigationEndpoint"]?["browseEndpoint"]?["browseId"];
        var columns = FlexColumns(item);
        var name = columns.ElementAtOrDefault(0)?.FirstOrDefault()?.Text;
        if (browseId == null || name == null) return null;

        var curator = SplitGroups(columns.ElementAtOrDefault(1) ?? []).FirstOrDefault(g => !IsLabelGroup(g));
        return BuildPlaylist(PlaylistId(browseId), name, curator == null ? null : string.Concat(curator.Select(r => r.Text)),
            null, null, Thumbnail(item?["thumbnail"]));
    }

    /// <summary>
    /// A playlist's page, its first hundred tracks, and the token of the page after them.
    /// </summary>
    public static (ExternalPlaylist? Playlist, List<Song> Songs, string? Continuation) ParsePlaylistPage(JsonNode? page, string playlistId)
    {
        var header = Find(page, "musicResponsiveHeaderRenderer").FirstOrDefault();
        var name = Text(header?["title"]);
        if (header == null || name == null) return (null, [], null);

        var counts = SplitGroups(Runs(header["secondSubtitle"])).Select(g => g[0].Text).ToList();
        var trackCount = counts.Select(c => Regex.Match(c, @"^([\d,]+) (?:tracks?|songs?)$")).FirstOrDefault(m => m.Success);
        var description = Text(Find(header["description"], "description").FirstOrDefault());
        var playlist = BuildPlaylist(playlistId, name, Text(header["straplineTextOne"]), description,
            trackCount == null ? null : int.Parse(trackCount.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture),
            Thumbnail(header["thumbnail"]));

        var shelf = Find(page, "musicPlaylistShelfRenderer").FirstOrDefault();
        var (songs, continuation) = ParsePlaylistItems(shelf?["contents"]);
        playlist.TrackCount = playlist.TrackCount > 0 ? playlist.TrackCount : songs.Count;
        return (playlist, songs, continuation);
    }

    /// <summary>
    /// A further page of a playlist's tracks.
    /// </summary>
    public static (List<Song> Songs, string? Continuation) ParsePlaylistContinuation(JsonNode? page)
        => ParsePlaylistItems(Find(page, "continuationItems").FirstOrDefault());

    private static (List<Song> Songs, string? Continuation) ParsePlaylistItems(JsonNode? items)
    {
        var list = items?.AsArray() ?? [];
        var songs = list.Select(i => ParseListSong(i?["musicResponsiveListItemRenderer"])).OfType<Song>().ToList();
        var token = (string?)Find(list, "continuationCommand").FirstOrDefault()?["token"];
        return (songs, token);
    }

    private static ExternalPlaylist BuildPlaylist(string playlistId, string name, string? curator, string? description,
        int? trackCount, string? thumbnail) => new()
    {
        Id = PlaylistIdHelper.CreatePlaylistId(ProviderName, playlistId),
        Name = name,
        Description = description,
        CuratorName = curator,
        Provider = ProviderName,
        ExternalId = playlistId,
        TrackCount = trackCount ?? 0,
        CoverUrl = Resize(thumbnail, CoverSize)
    };

    /// <summary>
    /// A playlist's id without the "VL" its page's browse id starts with.
    /// </summary>
    public static string PlaylistId(string browseId) => browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : browseId;

    #endregion

    #region Description

    /// <summary>
    /// Fills a song with what the description of a recording delivered by a label reads:
    /// <code>
    /// Provided to YouTube by Label
    ///
    /// Title · Artist
    ///
    /// Album
    ///
    /// ℗ 2001 Owner
    ///
    /// Released on: 2001-03-07
    ///
    /// Composer: Name
    /// </code>
    /// Videos uploaded otherwise are left as they are.
    /// </summary>
    public static void ApplyDescription(Song song, string? description)
    {
        if (string.IsNullOrEmpty(description) || !description.StartsWith("Provided to YouTube by ", StringComparison.Ordinal))
        {
            return;
        }

        var lines = description.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        song.Label = lines[0]["Provided to YouTube by ".Length..].Trim();

        var composers = new List<string>();
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith('℗'))
            {
                song.Copyright = line;
                continue;
            }

            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) continue;

            var role = line[..colon];
            var value = line[(colon + 2)..].Trim();
            if (role == "Released on" && DateOnly.TryParseExact(value, "yyyy-MM-dd", out var date))
            {
                song.ReleaseDate = value;
                song.Year ??= date.Year;
            }
            else if (role.Split(',').Select(r => r.Trim()).Any(r => r is "Composer" or "Writer" or "Songwriter" or "Composer Lyricist")
                     && !composers.Contains(value))
            {
                composers.Add(value);
            }
        }

        if (composers.Count > 0)
        {
            song.Contributors = composers;
            song.Composer = string.Join(", ", composers);
        }
    }

    #endregion

    #region Runs

    /// <summary>
    /// Every node held under the given name, at any depth.
    /// </summary>
    public static IEnumerable<JsonNode?> Find(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (key == name) yield return value;
                    foreach (var found in Find(value, name)) yield return found;
                }
                break;
            case JsonArray array:
                foreach (var value in array)
                {
                    foreach (var found in Find(value, name)) yield return found;
                }
                break;
        }
    }

    public static string? Text(JsonNode? text)
    {
        var runs = text?["runs"]?.AsArray();
        return runs == null ? (string?)text?["simpleText"] : string.Concat(runs.Select(r => (string?)r?["text"]));
    }

    private static List<Run> Runs(JsonNode? text) => text?["runs"]?.AsArray().Select(r =>
    {
        var browse = r?["navigationEndpoint"]?["browseEndpoint"];
        return new Run((string?)r?["text"] ?? "",
            (string?)browse?["browseId"],
            (string?)browse?["browseEndpointContextSupportedConfigs"]?["browseEndpointContextMusicConfig"]?["pageType"],
            (string?)r?["navigationEndpoint"]?["watchEndpoint"]?["videoId"]);
    }).ToList() ?? [];

    private static List<List<Run>> FlexColumns(JsonNode? item) => item?["flexColumns"]?.AsArray()
        .Select(c => Runs(c?["musicResponsiveListItemFlexColumnRenderer"]?["text"])).ToList() ?? [];

    private static string? FixedColumnText(JsonNode? item)
        => Text(item?["fixedColumns"]?.AsArray().FirstOrDefault()?["musicResponsiveListItemFixedColumnRenderer"]?["text"]);

    /// <summary>
    /// The runs between the " • " that separate the parts of a description.
    /// </summary>
    private static List<List<Run>> SplitGroups(List<Run> runs)
    {
        var groups = new List<List<Run>> { new() };
        foreach (var run in runs)
        {
            if (run.Text == Separator)
            {
                groups.Add([]);
            }
            else
            {
                groups[^1].Add(run);
            }
        }
        return groups.Where(g => g.Count > 0).ToList();
    }

    /// <summary>
    /// Artists listed as "A, B & C", linked to their page when they have one.
    /// </summary>
    private static List<Artist> ToArtists(List<Run>? runs) => runs?
        .Where(r => r.Text is not (", " or " & " or " and " or " x ") && !string.IsNullOrWhiteSpace(r.Text))
        .Select(r => new Artist
        {
            Id = r.BrowseId == null ? "" : BuildId("artist", r.BrowseId),
            Name = r.Text,
            IsLocal = false,
            ExternalProvider = ProviderName,
            ExternalId = r.BrowseId
        }).ToList() ?? [];

    // The kind of item unfiltered searches name first, such as "Song" or "Playlist"
    private static bool IsLabelGroup(List<Run> group)
        => group.Count == 1 && group[0].BrowseId == null && group[0].Text is "Song" or "Video" or "Playlist" or "Album" or "Single" or "EP" or "Artist";

    private static bool IsDuration(string text) => DurationText().IsMatch(text);

    private static bool IsPlays(string text) => text.EndsWith(" plays", StringComparison.Ordinal) || text.EndsWith(" views", StringComparison.Ordinal);

    private static int? ReadYear(List<List<Run>> groups) => groups.Select(g => g[0].Text).Where(t => YearText().IsMatch(t))
        .Select(t => (int?)int.Parse(t, CultureInfo.InvariantCulture)).LastOrDefault();

    public static int? ParseDuration(string? text)
    {
        var match = text == null ? Match.Empty : DurationText().Match(text);
        if (!match.Success) return null;

        var hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return hours * 3600 + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60
               + int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
    }

    private static bool HasExplicitBadge(JsonNode? item, string badgesKey = "badges")
        => item?[badgesKey]?.AsArray().Any(b => (string?)b?["musicInlineBadgeRenderer"]?["icon"]?["iconType"] == "MUSIC_EXPLICIT_BADGE") == true;

    private static bool IsGreyedOut(JsonNode? item)
        => (string?)item?["musicItemRendererDisplayPolicy"] == "MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT";

    private static string? PlayVideoId(JsonNode? item)
        => (string?)Find(item?["overlay"], "watchEndpoint").FirstOrDefault()?["videoId"];

    private static string? Thumbnail(JsonNode? node)
        => (string?)Find(node, "thumbnails").FirstOrDefault()?.AsArray().LastOrDefault()?["url"];

    /// <summary>
    /// The address of a picture at the given size. Only YouTube Music's own pictures can be
    /// resized, video thumbnails stay as they are.
    /// </summary>
    public static string? Resize(string? url, int size, bool crop = false)
    {
        if (url == null || !url.Contains("googleusercontent.com", StringComparison.Ordinal))
        {
            return url;
        }

        var bare = ImageSize().Replace(url, "");
        return $"{bare}=w{size}-h{size}{(crop ? "-p" : "")}-l90-rj";
    }

    public static string BuildId(string type, string id) => $"ext-{ProviderName}-{type}-{id}";

    #endregion
}
