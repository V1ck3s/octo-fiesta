using System.Collections.Concurrent;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

public class NavidromeScanTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly ConcurrentQueue<Uri> _requests = new();
    private readonly SubsonicSettings _settings = new()
    {
        Url = "http://localhost:4533",
        AdminUsername = "scanner",
        AdminPassword = "test",
        NavidromeEnhancedIndexing = true,
        NavidromeLibraryId = 7
    };

    private const string Idle = """{"subsonic-response":{"status":"ok","scanStatus":{"scanning":false}}}""";
    private const string Failed = """{"subsonic-response":{"status":"failed","error":{"code":10}}}""";

    private string Local(string path) => Path.Combine(_root.FullName, path);
    private IEnumerable<Uri> Scans => _requests.Where(u => u.AbsolutePath == "/rest/startScan");
    private static string[] Targets(Uri uri) => QueryHelpers.ParseQuery(uri.Query).TryGetValue("target", out var targets)
        ? targets.Select(t => t!).ToArray() : [];

    private LocalLibraryService Service(bool admin = true, Func<Uri, Task<string>>? start = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Library:DownloadPath"] = _root.FullName
        }).Build();

        var client = new HttpClient(new Handler(async uri =>
        {
            _requests.Enqueue(uri);
            return uri.AbsolutePath switch
            {
                "/rest/getUser" => admin
                    ? """{"subsonic-response":{"status":"ok","user":{"adminRole":true}}}"""
                    : """{"subsonic-response":{"status":"ok","user":{"adminRole":false}}}""",
                "/rest/getScanStatus" => Idle,
                "/rest/startScan" => start == null ? Idle : await start(uri),
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
        }));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        return new LocalLibraryService(config, factory.Object, Mock.Of<IMusicMetadataService>(),
            Options.Create(_settings), NullLogger<LocalLibraryService>.Instance);
    }

    [Fact]
    public async Task AlbumBurstScansEachDistinctFolderOnce()
    {
        var service = Service();
        var results = await Task.WhenAll(
            service.TriggerLibraryScanAsync(Local("AC + DC/A & B/01.flac")),
            service.TriggerLibraryScanAsync(Local("AC + DC/A & B/02.flac")),
            service.TriggerLibraryScanAsync(Local("Łódź/Live #1/03.flac")));
        Assert.All(results, result => Assert.True(result));
        var scan = Assert.Single(Scans);
        Assert.Equal(new[] { "7:AC + DC/A & B", "7:Łódź/Live #1" }, Targets(scan).Order(StringComparer.Ordinal));
        var query = QueryHelpers.ParseQuery(scan.Query);
        Assert.Equal("scanner", query["u"].ToString());
        Assert.False(query.ContainsKey("fullScan"));
    }

    [Fact]
    public async Task FilesSavedDuringAnActiveScanGetAnotherBatch()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = Service(start: async _ =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return Idle;
        });

        var first = service.TriggerLibraryScanAsync(Local("A/01.flac"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.TriggerLibraryScanAsync(Local("A/02.flac"));
        var third = service.TriggerLibraryScanAsync(Local("B/03.flac"));
        release.SetResult();

        Assert.All(await Task.WhenAll(first, second, third), result => Assert.True(result));
        Assert.Collection(Scans,
            scan => Assert.Equal(new[] { "7:A" }, Targets(scan)),
            scan => Assert.Equal(new[] { "7:A", "7:B" }, Targets(scan).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("Artist/A_B/01.flac")]
    [InlineData("100%/Album/01.flac")]
    [InlineData("../other/01.flac")]
    [InlineData("01.flac")]
    public async Task UnsafeOrUnknownTargetsUseOneNormalScanForTheWholeBatch(string path)
    {
        var service = Service();
        await Task.WhenAll(service.TriggerLibraryScanAsync(Local("Good/01.flac")),
            service.TriggerLibraryScanAsync(Local(path)));
        var scan = Assert.Single(Scans);
        Assert.Empty(Targets(scan));
        Assert.False(QueryHelpers.ParseQuery(scan.Query).ContainsKey("fullScan"));
    }

    [Fact]
    public async Task DisabledScanningMakesNoRequests()
    {
        _settings.DisableLibraryScan = true;
        Assert.False(await Service().TriggerLibraryScanAsync(Local("Album/01.flac")));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task NonAdminNeverStartsAScan()
    {
        Assert.False(await Service(admin: false).TriggerLibraryScanAsync(Local("Album/01.flac")));
        Assert.Empty(Scans);
    }

    [Fact]
    public async Task DisabledEnhancedIndexingKeepsTheOriginalRequest()
    {
        _settings.NavidromeEnhancedIndexing = new SubsonicSettings().NavidromeEnhancedIndexing;
        _settings.NavidromeApiToken = "unused";
        Assert.True(await Service().TriggerLibraryScanAsync(Local("Album/01.flac")));
        Assert.Empty(Targets(Assert.Single(Scans)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedTargetRetriesWithoutTargetOnce(bool fallbackSucceeds)
    {
        var service = Service(start: uri =>
            Task.FromResult(Targets(uri).Length == 0 && fallbackSucceeds ? Idle : Failed));
        Assert.Equal(fallbackSucceeds, await service.TriggerLibraryScanAsync(Local("Album/01.flac")));
        Assert.Collection(Scans,
            first => Assert.Equal(new[] { "7:Album" }, Targets(first)),
            second => Assert.Empty(Targets(second)));
    }

    private sealed class Handler(Func<Uri, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => new() { Content = new StringContent(await respond(request.RequestUri!)) };
    }

    public void Dispose() => _root.Delete(true);
}
