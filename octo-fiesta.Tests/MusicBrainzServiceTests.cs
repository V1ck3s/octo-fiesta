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
