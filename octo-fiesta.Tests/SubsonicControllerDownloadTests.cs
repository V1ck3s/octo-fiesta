using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class SubsonicControllerDownloadTests
{
    private readonly Mock<ILocalLibraryService> _localLibraryServiceMock = new();
    private readonly Mock<IDownloadService> _downloadServiceMock = new();
    private readonly Mock<HttpMessageHandler> _httpHandlerMock = new();

    private SubsonicController CreateController(string id)
    {
        var responseBuilder = new SubsonicResponseBuilder();
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });

        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(_httpHandlerMock.Object));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/rest/download";
        httpContext.Request.QueryString = new QueryString($"?id={id}");

        var proxyService = new SubsonicProxyService(
            httpClientFactoryMock.Object,
            settings,
            new HttpContextAccessor { HttpContext = httpContext });

        var hostLifetimeMock = new Mock<IHostApplicationLifetime>();
        hostLifetimeMock.SetupGet(x => x.ApplicationStopping).Returns(CancellationToken.None);

        var controller = new SubsonicController(
            settings,
            new Mock<IMusicMetadataService>().Object,
            _localLibraryServiceMock.Object,
            _downloadServiceMock.Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            proxyService,
            hostLifetimeMock.Object,
            new Mock<ILogger<SubsonicController>>().Object);

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Fact]
    public async Task Download_ExternalSong_IsServedLikeStream()
    {
        // Clients such as Shelv save songs for offline play with download, not stream:
        // an external song must be fetched from the provider instead of 404ing on the server.
        _localLibraryServiceMock.Setup(x => x.ParseExternalId("ext-deezer-song-123"))
            .Returns((true, "deezer", "song", "123"));
        _localLibraryServiceMock.Setup(x => x.ParseSongId("ext-deezer-song-123"))
            .Returns((true, "deezer", "123"));
        _downloadServiceMock
            .Setup(x => x.DownloadAndStreamAsync("deezer", "123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((Stream)new MemoryStream([1, 2, 3]), "01 - Song.mp3"));

        var result = await CreateController("ext-deezer-song-123").Download();

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("audio/mpeg", file.ContentType);
        _downloadServiceMock.Verify(
            x => x.DownloadAndStreamAsync("deezer", "123", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("local-song-1", false, null)]
    [InlineData("ext-deezer-album-456", true, "album")]
    public async Task Download_AnythingElse_IsRelayedToSubsonicServer(string id, bool isExternal, string? type)
    {
        _localLibraryServiceMock.Setup(x => x.ParseExternalId(id))
            .Returns((isExternal, isExternal ? "deezer" : null, type, isExternal ? "456" : null));
        HttpRequestMessage? relayed = null;
        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => relayed = request)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 9]) });

        await CreateController(id).Download();

        Assert.NotNull(relayed);
        Assert.Contains("/rest/download", relayed!.RequestUri!.AbsolutePath);
        _downloadServiceMock.Verify(
            x => x.DownloadAndStreamAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
