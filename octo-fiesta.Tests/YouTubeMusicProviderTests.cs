using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Subsonic;
using octo_fiesta.Services.YouTubeMusic;

namespace octo_fiesta.Tests;

/// <summary>
/// The YouTube Music provider, which reads the pages of music.youtube.com's web player.
/// The answers below keep only the parts of real ones the provider reads.
/// </summary>
public class YouTubeMusicProviderTests
{
    private const string Cover = "https://yt3.googleusercontent.com/discovery=w120-h120-l90-rj";

    /// <summary>
    /// A JSON template with each "@name" replaced by its value, raw strings being unable to hold
    /// that many closing braces once interpolated.
    /// </summary>
    private static string Fill(string template, params (string Name, string Value)[] values)
        => values.OrderByDescending(v => v.Name.Length).Aggregate(template, (json, v) => json.Replace("@" + v.Name, v.Value));

    private static string Link(string text, string browseId, string pageType) => Fill(
        """{"text":"@text","navigationEndpoint":{"browseEndpoint":{"browseId":"@id","browseEndpointContextSupportedConfigs":{"browseEndpointContextMusicConfig":{"pageType":"@type"}}}}}""",
        ("text", text), ("id", browseId), ("type", pageType));

    private static string Artist(string name, string id) => Link(name, id, "MUSIC_PAGE_TYPE_ARTIST");

    private static string AlbumRun(string title, string id) => Link(title, id, "MUSIC_PAGE_TYPE_ALBUM");

    private static string Watch(string title, string videoId) => Fill(
        """{"text":"@title","navigationEndpoint":{"watchEndpoint":{"videoId":"@video"}}}""", ("title", title), ("video", videoId));

    private static string Text(string text) => Fill("""{"text":"@text"}""", ("text", text));

    private static readonly string Dot = Text(" • ");

    private static readonly string Thumbnail = Fill(
        """{"musicThumbnailRenderer":{"thumbnail":{"thumbnails":[{"url":"@url","width":120,"height":120}]}}}""", ("url", Cover));

    private static string Column(params string[] runs) => Fill(
        """{"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[@runs]}}}""", ("runs", string.Join(",", runs)));

    private const string ExplicitBadge = """{"musicInlineBadgeRenderer":{"icon":{"iconType":"MUSIC_EXPLICIT_BADGE"}}}""";

    private static string SearchSong(string videoId, string title, bool isExplicit = false) => Fill("""
        {"musicResponsiveListItemRenderer":{"thumbnail":@thumbnail,"flexColumns":[@title,@details,@plays],"badges":[@badges]}}
        """,
        ("thumbnail", Thumbnail),
        ("title", Column(Watch(title, videoId))),
        ("details", Column(Artist("Daft Punk", "UCdaft"), Dot, AlbumRun("Discovery", "MPREb_discovery"), Dot, Text("5:21"))),
        ("plays", Column(Text("866M plays"))),
        ("badges", isExplicit ? ExplicitBadge : ""));

    private static string Duration(string text) => Fill(
        """[{"musicResponsiveListItemFixedColumnRenderer":{"text":{"runs":[@text]}}}]""", ("text", Text(text)));

    private static string AlbumTrack(int index, string title, string videoId, string? audioId) => Fill("""
        {"musicResponsiveListItemRenderer":{"index":{"runs":[@index]},
          "flexColumns":[@title,{"musicResponsiveListItemFlexColumnRenderer":{"text":{}}}],
          "fixedColumns":@duration,"menu":{"menuRenderer":{"items":[@credits]}}}}
        """,
        ("index", Text(index.ToString())),
        ("title", Column(Watch(title, videoId))),
        ("duration", Duration("5:21")),
        ("credits", audioId == null ? "" : Fill(
            """{"menuNavigationItemRenderer":{"navigationEndpoint":{"browseEndpoint":{"browseId":"MPTC@audio"}}}}""", ("audio", audioId))));

    private static readonly string AlbumPage = Fill("""
        {"contents":{"twoColumnBrowseResultsRenderer":{
          "tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{"contents":[{"musicResponsiveHeaderRenderer":{
            "title":{"runs":[@name]},"subtitle":{"runs":[@type,@dot,@year]},"straplineTextOne":{"runs":[@artist]},
            "thumbnail":@thumbnail}}]}}}}],
          "secondaryContents":{"sectionListRenderer":{"contents":[{"musicShelfRenderer":{"contents":[@first,@second]}}]}}}}}
        """,
        ("name", Text("Discovery")), ("type", Text("Album")), ("dot", Dot), ("year", Text("2001")),
        ("artist", Artist("Daft Punk", "UCdaft")), ("thumbnail", Thumbnail),
        ("first", AlbumTrack(1, "One More Time", "FGBhQbmPwH8", "fa5IWHDbftI")),
        ("second", AlbumTrack(2, "Aerodynamic", "L93-7vRfxNs", null)));

    private static string PanelSong(string videoId, string title, string byline, string length) => Fill("""
        {"playlistPanelVideoRenderer":{"videoId":"@video","title":{"runs":[@title]},"longBylineText":{"runs":[@byline]},
          "lengthText":{"runs":[@length]},"thumbnail":{"thumbnails":[{"url":"@cover"}]}}}
        """,
        ("video", videoId), ("title", Text(title)), ("byline", byline), ("length", Text(length)), ("cover", Cover));

    private static readonly string NextPage = Fill("""
        {"contents":{"singleColumnMusicWatchNextResultsRenderer":{"playlist":{"playlistPanelRenderer":{"contents":[@first,@second]}}}}}
        """,
        ("first", PanelSong("fa5IWHDbftI", "One More Time",
            string.Join(",", Artist("Daft Punk", "UCdaft"), Dot, AlbumRun("Discovery", "MPREb_discovery"), Dot, Text("2001")), "5:21")),
        ("second", PanelSong("modjo1", "Lady", string.Join(",", Artist("Modjo", "UCmodjo"), Dot, Text("2001")), "3:47")));

    private static string PlaylistItem(string videoId, string title) => Fill("""
        {"musicResponsiveListItemRenderer":{"flexColumns":[@title,@artists,@album],"fixedColumns":@duration}}
        """,
        ("title", Column(Watch(title, videoId))),
        ("artists", Column(Artist("Daft Punk", "UCdaft"), Text(" & "), Artist("Pharrell Williams", "UCpharrell"))),
        ("album", Column(AlbumRun("Random Access Memories", "MPREb_ram"))),
        ("duration", Duration("6:09")));

    private static readonly string PlaylistPage = Fill("""
        {"contents":{"twoColumnBrowseResultsRenderer":{
          "tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{"contents":[{"musicResponsiveHeaderRenderer":{
            "title":{"runs":[@name]},"straplineTextOne":{"runs":[@curator]},
            "secondSubtitle":{"runs":[@views,@dot,@count,@dot,@length]},"thumbnail":@thumbnail}}]}}}}],
          "secondaryContents":{"sectionListRenderer":{"contents":[{"musicPlaylistShelfRenderer":{"contents":[@first,@second,
            {"continuationItemRenderer":{"continuationEndpoint":{"continuationCommand":{"token":"page-2"}}}}]}}]}}}}}
        """,
        ("name", Text("Daft Punk Essentials")), ("curator", Text("Ilan")), ("views", Text("8.4K views")), ("dot", Dot),
        ("count", Text("3 tracks")), ("length", Text("16 minutes")), ("thumbnail", Thumbnail),
        ("first", PlaylistItem("getlucky", "Get Lucky")), ("second", PlaylistItem("lose", "Lose Yourself to Dance")));

    private static readonly string PlaylistContinuation = Fill("""
        {"onResponseReceivedActions":[{"appendContinuationItemsAction":{"continuationItems":[@item]}}]}
        """, ("item", PlaylistItem("touch", "Touch")));

    private static YouTubeMusicMetadataService Metadata(TidalStubHandler handler, ExplicitFilter filter = ExplicitFilter.All)
        => new(new YouTubeMusicClient(TidalTestFactory.HttpClientFactory(handler), NullLogger<YouTubeMusicClient>.Instance),
            Options.Create(new SubsonicSettings { ExplicitFilter = filter }));

    private static Func<HttpRequestMessage, HttpResponseMessage> ByBody(params (string Fragment, string Body)[] answers) => request =>
    {
        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        var answer = answers.FirstOrDefault(a => body.Contains(a.Fragment, StringComparison.Ordinal));
        return answer.Body == null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.Body) };
    };

    [Fact]
    public void ParseListSong_ReadsArtistAlbumDurationAndExplicitBadge()
    {
        var song = YouTubeMusicParser.ParseListSong(JsonNode.Parse(SearchSong("fa5IWHDbftI", "One More Time", isExplicit: true))!["musicResponsiveListItemRenderer"]);

        Assert.NotNull(song);
        Assert.Equal("fa5IWHDbftI", song.ExternalId);
        Assert.Equal("Daft Punk", song.Artist);
        Assert.Equal("ext-youtubemusic-artist-UCdaft", song.ArtistId);
        Assert.Equal("Discovery", song.Album);
        Assert.Equal("ext-youtubemusic-album-MPREb_discovery", song.AlbumId);
        Assert.Equal(321, song.Duration);
        Assert.True(song.IsExplicit);
        Assert.Equal("https://yt3.googleusercontent.com/discovery=w1200-h1200-l90-rj", song.CoverArtUrlLarge);
        Assert.Equal(AudioFormat.Aac(128), song.ExpectedFormat);
    }

    [Fact]
    public void ParseAlbumPage_TakesTheRecordingOverTheMusicVideo()
    {
        var album = YouTubeMusicParser.ParseAlbumPage(JsonNode.Parse(AlbumPage), "MPREb_discovery");

        Assert.NotNull(album);
        Assert.Equal("Daft Punk", album.Artist);
        Assert.Equal(2001, album.Year);
        Assert.Equal("album", album.ReleaseType);
        Assert.Equal(2, album.SongCount);

        // The credits link to the recording, the title to the official video
        Assert.Equal(["fa5IWHDbftI", "L93-7vRfxNs"], album.Songs.Select(s => s.ExternalId));
        var first = album.Songs[0];
        Assert.Equal(1, first.Track);
        Assert.Equal(2, first.TotalTracks);
        Assert.Equal("Daft Punk", first.AlbumArtist);
        Assert.Equal("ext-youtubemusic-artist-UCdaft", first.ArtistId);
        Assert.Equal(2001, first.Year);
        Assert.Equal(album.CoverArtUrl, first.CoverArtUrl);
    }

    [Fact]
    public void ApplyDescription_ReadsLabelOwnerDateAndWriters()
    {
        var song = new Song();
        YouTubeMusicParser.ApplyDescription(song, """
            Provided to YouTube by Daft Life Ltd./ADA France

            One More Time · Daft Punk

            Discovery

            ℗ 2001 Daft Life Limited

            Released on: 2001-03-07

            Producer, Synthesizer: Thomas Bangalter
            Writer: Anthony Moore
            Composer, Lyricist: Thomas Bangalter

            Auto-generated by YouTube.
            """);

        Assert.Equal("Daft Life Ltd./ADA France", song.Label);
        Assert.Equal("℗ 2001 Daft Life Limited", song.Copyright);
        Assert.Equal("2001-03-07", song.ReleaseDate);
        Assert.Equal(2001, song.Year);
        Assert.Equal(["Anthony Moore", "Thomas Bangalter"], song.Contributors);
    }

    [Fact]
    public void ApplyDescription_LeavesUploadsWithoutALabelAlone()
    {
        var song = new Song { Copyright = "kept" };
        YouTubeMusicParser.ApplyDescription(song, "Official video of One More Time\nWriter: someone");

        Assert.Equal("kept", song.Copyright);
        Assert.Empty(song.Contributors);
    }

    [Theory]
    [InlineData("https://lh3.googleusercontent.com/abc=w540-h225-p-l90-rj", "https://lh3.googleusercontent.com/abc=w544-h544-p-l90-rj")]
    [InlineData("https://yt3.googleusercontent.com/abc=s1200", "https://yt3.googleusercontent.com/abc=w544-h544-p-l90-rj")]
    [InlineData("https://i.ytimg.com/vi/abc/hqdefault.jpg", "https://i.ytimg.com/vi/abc/hqdefault.jpg")]
    public void Resize_ChangesOnlyYouTubeMusicPictures(string url, string expected)
        => Assert.Equal(expected, YouTubeMusicParser.Resize(url, 544, crop: true));

    [Fact]
    public async Task SearchAll_SearchesEachKindWithItsFilter()
    {
        var handler = new TidalStubHandler().Respond("/youtubei/v1/search", ByBody(
            ("EgWKAQIIAWoKEAoQCRADEAQQBQ", Fill("""{"contents":[@clean,@explicit]}""",
                ("clean", SearchSong("fa5IWHDbftI", "One More Time")), ("explicit", SearchSong("x", "Explicit", true)))),
            ("EgWKAQIYAWoKEAoQCRADEAQQBQ", """{"contents":[]}"""),
            ("EgWKAQIgAWoKEAoQCRADEAQQBQ", Fill("""
                {"contents":[{"musicResponsiveListItemRenderer":{"navigationEndpoint":{"browseEndpoint":{"browseId":"UCdaft"}},
                  "thumbnail":@thumbnail,"flexColumns":[@name]}}]}
                """, ("thumbnail", Thumbnail), ("name", Column(Text("Daft Punk")))))));

        var result = await Metadata(handler, ExplicitFilter.CleanOnly).SearchAllAsync("daft punk", 20, 20, 5);

        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Bodies, b => Assert.Contains("\"clientName\":\"WEB_REMIX\"", b));
        Assert.Equal("fa5IWHDbftI", Assert.Single(result.Songs).ExternalId);
        Assert.Equal("ext-youtubemusic-artist-UCdaft", Assert.Single(result.Artists).Id);
        Assert.Empty(result.Albums);
    }

    [Fact]
    public async Task GetSong_TakesItsPlaceFromTheAlbum()
    {
        var handler = new TidalStubHandler()
            .Respond("/youtubei/v1/next", NextPage)
            .Respond("/youtubei/v1/browse", AlbumPage);

        var song = await Metadata(handler).GetSongAsync("youtubemusic", "fa5IWHDbftI");

        Assert.NotNull(song);
        Assert.Equal("Discovery", song.Album);
        Assert.Equal(1, song.Track);
        Assert.Equal(2, song.TotalTracks);
        Assert.Equal(2001, song.Year);
        Assert.Equal("Daft Punk", song.AlbumArtist);
    }

    [Fact]
    public async Task GetPlaylistTracks_FollowsThePagesInOrder()
    {
        var handler = new TidalStubHandler().Respond("/youtubei/v1/browse", ByBody(
            ("\"continuation\":\"page-2\"", PlaylistContinuation),
            ("\"browseId\":\"VLPLdaft\"", PlaylistPage)));

        var songs = await Metadata(handler).GetPlaylistTracksAsync("youtubemusic", "PLdaft");

        Assert.Equal(["Get Lucky", "Lose Yourself to Dance", "Touch"], songs.Select(s => s.Title));
        Assert.Equal([1, 2, 3], songs.Select(s => s.Track));
        Assert.Equal(["Daft Punk", "Pharrell Williams"], songs[0].Artists.Select(a => a.Name));
        Assert.Equal("ext-youtubemusic-album-MPREb_ram", songs[0].AlbumId);
        Assert.Equal(369, songs[0].Duration);
    }

    [Fact]
    public async Task GetPlaylistByUrl_ReadsTheListParameter()
    {
        var handler = new TidalStubHandler().Respond("/youtubei/v1/browse", PlaylistPage);
        var metadata = Metadata(handler);

        var playlist = await metadata.GetPlaylistByUrlAsync(new Uri("https://music.youtube.com/playlist?list=PLdaft&si=share"));

        Assert.NotNull(playlist);
        Assert.Equal("ext-youtubemusic-playlist-PLdaft", playlist.Id);
        Assert.Equal("Daft Punk Essentials", playlist.Name);
        Assert.Equal("Ilan", playlist.CuratorName);
        Assert.Equal(3, playlist.TrackCount);
        Assert.Contains("\"browseId\":\"VLPLdaft\"", handler.Bodies.Single());
        Assert.Null(await metadata.GetPlaylistByUrlAsync(new Uri("https://open.spotify.com/playlist/abc")));
    }

    [Fact]
    public async Task SongRadio_ReadsThePlayerQueue()
    {
        var handler = new TidalStubHandler().Respond("/youtubei/v1/next", NextPage);

        var radio = await Metadata(handler).GetSongRadioAsync("youtubemusic", "fa5IWHDbftI", 10);

        Assert.Equal(["fa5IWHDbftI", "modjo1"], radio.Select(s => s.ExternalId));
        Assert.Equal("Modjo", radio[1].Artist);
        Assert.Contains("\"playlistId\":\"RDAMVMfa5IWHDbftI\"", handler.Bodies.Single());
    }

    [Fact]
    public void PlaylistCurator_NamesTheService()
        => Assert.Equal("🎵 YouTube Music Ilan",
            PlaylistCurator.ArtistName(new ExternalPlaylist { Provider = "youtubemusic", CuratorName = "Ilan" }));
}
