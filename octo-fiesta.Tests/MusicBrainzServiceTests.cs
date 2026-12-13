using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.MusicBrainz;

namespace octo_fiesta.Tests;

public class MusicBrainzServiceTests
{
    private const string RecordingJson = """{"isrc":"USSM12103949","recordings":[{"id":"rec-1","title":"STAY"},{"id":"rec-2","title":"STAY"}]}""";
    private const string ReleasesJson = """{"releases":[{"id":"near","barcode":"886449399896","score":90},{"id":"rel-1","barcode":"886449399895","score":100}]}""";

    private readonly List<string> _requested = new();
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = request =>
        Json(request.RequestUri!.AbsolutePath.Contains("/isrc/") ? RecordingJson : ReleasesJson);

    [Fact]
    public async Task FindsTheRecordingByIsrcAndTheReleaseByBarcode()
    {
        var service = CreateService();

        var ids = await service.FindIdsAsync(new Song { Isrc = "USSM12103949", Barcode = "0886449399895" }, CancellationToken.None);

        Assert.Equal(("rec-1", "rel-1"), ids);
        Assert.Contains(_requested, u => u.Contains("/isrc/USSM12103949"));
        Assert.Contains(_requested, u => u.Contains("query=barcode:0886449399895"));
    }

    [Fact]
    public async Task ReleaseOfAnAlbum_IsLookedUpOnce()
    {
        var service = CreateService();

        await service.FindIdsAsync(new Song { Barcode = "886449399895" }, CancellationToken.None);
        var second = await service.FindIdsAsync(new Song { Barcode = "886449399895" }, CancellationToken.None);

        Assert.Equal("rel-1", second.ReleaseId);
        Assert.Single(_requested);
    }

    [Fact]
    public async Task OnlyAReleaseWithTheSameBarcodeCounts()
    {
        _respond = _ => Json("""{"releases":[{"id":"near","barcode":"111","score":100}]}""");
        var service = CreateService();

        var ids = await service.FindIdsAsync(new Song { Barcode = "886449399895" }, CancellationToken.None);

        Assert.Null(ids.ReleaseId);
    }

    [Fact]
    public async Task UnavailableMusicBrainz_LeavesTheIdsOut()
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var service = CreateService();

        var ids = await service.FindIdsAsync(new Song { Isrc = "USSM12103949" }, CancellationToken.None);

        Assert.Equal((null, null), ids);
    }

    [Fact]
    public async Task BusyMusicBrainz_IsAskedAgain()
    {
        var calls = 0;
        _respond = request => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(RecordingJson);
        var service = CreateService();

        var ids = await service.FindIdsAsync(new Song { Isrc = "USSM12103949" }, CancellationToken.None);

        Assert.Equal("rec-1", ids.RecordingId);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task UnreachableMusicBrainz_LeavesTheIdsOut()
    {
        _respond = _ => throw new HttpRequestException("no route");
        var service = CreateService();

        Assert.Equal((null, null), await service.FindIdsAsync(new Song { Isrc = "X", Barcode = "1" }, CancellationToken.None));
    }

    [Fact]
    public async Task TrackWithoutIsrcOrBarcode_AsksNothing()
    {
        var service = CreateService();

        Assert.Equal((null, null), await service.FindIdsAsync(new Song(), CancellationToken.None));
        Assert.Empty(_requested);
    }

    private const string SearchJson = """
        {"recordings":[
          {"id":"live","title":"One More Time","length":380000,"artist-credit":[{"name":"Daft Punk"}],"isrcs":["GBDUW0700001"]},
          {"id":"other","title":"One More Night","length":320000,"artist-credit":[{"name":"Daft Punk"}],"isrcs":["USXXX1100001"]},
          {"id":"rec-omt","title":"One More Time","length":320746,"artist-credit":[{"name":"Daft Punk"}],
           "isrcs":["GBAHT1305744","GBDUW0000053"],"releases":[{"title":"Greatest Hits"},{"title":"Discovery"}]}]}
        """;

    [Fact]
    public async Task TrackWithoutIsrc_GetsTheOneOfTheRecordingFoundByItsTags()
    {
        _respond = _ => Json(SearchJson);
        var service = CreateService();
        var song = new Song { Title = "One More Time", Artist = "Daft Punk", Album = "Discovery", Duration = 320, Year = 2001 };

        var ids = await service.FindIdsAsync(song, CancellationToken.None);

        // The live take is too long, the other title is another song, and of the two ISRCs
        // the one assigned closest to 2001 is the original release's
        Assert.Equal("rec-omt", ids.RecordingId);
        Assert.Equal("GBDUW0000053", song.Isrc);
        var query = Uri.UnescapeDataString(Assert.Single(_requested));
        Assert.Contains("recording:\"One More Time\" AND artist:\"Daft Punk\" AND dur:[315000 TO 325000]", query);
    }

    [Fact]
    public async Task TrackWithoutIsrc_KeepsNoneWhenNoRecordingMatches()
    {
        _respond = _ => Json("""{"recordings":[{"id":"x","title":"Something Else","length":320000,"artist-credit":[{"name":"Daft Punk"}],"isrcs":["GBDUW0000099"]}]}""");
        var service = CreateService();
        var song = new Song { Title = "One More Time", Artist = "Daft Punk", Duration = 320 };

        var ids = await service.FindIdsAsync(song, CancellationToken.None);

        Assert.Null(ids.RecordingId);
        Assert.Null(song.Isrc);
    }

    [Fact]
    public async Task RequestsAreAtLeastASecondApart()
    {
        var service = CreateService();
        var clock = Stopwatch.StartNew();

        await service.FindIdsAsync(new Song { Isrc = "USSM12103949", Barcode = "886449399895" }, CancellationToken.None);

        Assert.Equal(2, _requested.Count);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1), $"took {clock.Elapsed}");
    }

    private MusicBrainzService CreateService()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                _requested.Add(request.RequestUri!.ToString());
                return _respond(request);
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(MusicBrainzService.HttpClientName)).Returns(new HttpClient(handler.Object));
        return new MusicBrainzService(factory.Object, Options.Create(new SubsonicSettings { MusicBrainzLookup = true }),
            NullLogger<MusicBrainzService>.Instance);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
}
