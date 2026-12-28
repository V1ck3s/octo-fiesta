using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Tests;

public class NavidromeLookupTests : IDisposable
{
    private const string Relative = "Björk/A + B & C/01 #100%.flac";
    private const string Token = "test-read-token";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly LookupHandler _handler = new();
    private readonly SubsonicSettings _settings = new()
    {
        Url = "https://library.example/music/",
        NavidromeEnhancedIndexing = true,
        NavidromeLibraryId = 7,
        NavidromeApiToken = Token
    };

    public void Dispose()
    {
        _handler.Dispose();
        _root.Delete(true);
    }

    private async Task<LocalLibraryService> CreateService(bool outside = false)
    {
        var downloads = Path.Combine(_root.FullName, "downloads");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Library:DownloadPath"] = downloads
        }).Build();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(_handler));
        var service = new LocalLibraryService(config, factory.Object, Mock.Of<IMusicMetadataService>(),
            Options.Create(_settings), NullLogger<LocalLibraryService>.Instance);
        var path = Path.Combine(outside ? _root.FullName : downloads, Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "fixture");
        await service.RegisterDownloadedSongAsync(new Song
        {
            Title = "Recording", Artist = "Artist", ExternalProvider = "deezer", ExternalId = "42"
        }, path);
        return service;
    }

    private static object Track(string id, string path = Relative, string libraryId = "7") =>
        new { id, file = new { path }, library = new { id = libraryId } };

    [Fact]
    public async Task ResolvesAndCachesTheSavedFileUsingBothFilters()
    {
        var service = await CreateService();
        _handler.Items = [Track("exact")];

        Assert.Equal("exact", await service.GetLocalIdForExternalSongAsync("deezer", "42"));
        Assert.Equal("exact", (await service.GetMappingForExternalSongAsync("deezer", "42"))?.LocalSubsonicId);
        var (uri, auth) = Assert.Single(_handler.Calls);
        Assert.Equal("/music/api/v1/tracks", uri.AbsolutePath);
        Assert.Equal("Bearer " + Token, auth);
        Assert.DoesNotContain(Token, uri.OriginalString);
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Contains("library.id:eq:7", query["filter"].ToArray());
        Assert.Contains("file.path:eq:" + Relative, query["filter"].ToArray());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong library")]
    [InlineData("wrong path")]
    [InlineData("ambiguous")]
    public async Task DoesNotGuessFromMetadataWhenNoUniqueExactMatchExists(string scenario)
    {
        var service = await CreateService();
        _handler.Items = scenario switch
        {
            "missing" => [],
            "wrong library" => [Track("different", libraryId: "8")],
            "wrong path" => [Track("different", path: Relative.ToUpperInvariant())],
            _ => [Track("first"), Track("second")]
        };

        Assert.Null(await service.GetLocalIdForExternalSongAsync("deezer", "42"));
        Assert.Equal("/music/api/v1/tracks", Assert.Single(_handler.Calls).Uri.AbsolutePath);
        Assert.Null((await service.GetMappingForExternalSongAsync("deezer", "42"))?.LocalSubsonicId);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task SkipsApiWhenDisabledUnconfiguredOrOutsideLibrary(bool enabled, bool hasToken, bool outside)
    {
        _settings.NavidromeEnhancedIndexing = enabled;
        if (!hasToken) _settings.NavidromeApiToken = null;
        var service = await CreateService(outside);

        Assert.Equal("metadata", await service.GetLocalIdForExternalSongAsync("deezer", "42"));
        var (uri, auth) = Assert.Single(_handler.Calls);
        Assert.EndsWith("/rest/search3", uri.AbsolutePath);
        Assert.Null(auth);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task UnavailableApiFallsBackWithoutSharingBearerToken(HttpStatusCode status)
    {
        _handler.Status = status;
        var service = await CreateService();

        Assert.Equal("metadata", await service.GetLocalIdForExternalSongAsync("deezer", "42"));
        Assert.Equal(2, _handler.Calls.Count);
        Assert.Equal("Bearer " + Token, _handler.Calls[0].Auth);
        Assert.EndsWith("/rest/search3", _handler.Calls[1].Uri.AbsolutePath);
        Assert.Null(_handler.Calls[1].Auth);
        Assert.DoesNotContain(Token, _handler.Calls[1].Uri.OriginalString);
    }

    private sealed class LookupHandler : HttpMessageHandler
    {
        public List<(Uri Uri, string? Auth)> Calls { get; } = [];
        public object[] Items { get; set; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Calls.Add((uri, request.Headers.Authorization?.ToString()));
            var search = uri.AbsolutePath.EndsWith("/rest/search3", StringComparison.Ordinal);
            var body = search
                ? """{"subsonic-response":{"searchResult3":{"song":[{"id":"metadata","artist":"Artist","title":"Recording"}]}}}"""
                : JsonSerializer.Serialize(new { items = Items });
            return Task.FromResult(new HttpResponseMessage(search ? HttpStatusCode.OK : Status)
            {
                Content = new StringContent(body)
            });
        }
    }
}
