using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Middleware;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class SubsonicAuthenticationMiddlewareTests
{
    private const string OkResponse = """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""";
    private const string WrongPasswordResponse = """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":40,"message":"Wrong username or password"}}}""";

    private int _pingCount;
    private int _nextCount;
    private int _roleCount;
    private int _forwardCount;
    private Func<HttpResponseMessage> _upstream = () => Ok(OkResponse);
    private Func<HttpResponseMessage> _role = () => Ok(UserResponse(admin: false));
    private IHttpClientFactory _factory = null!;

    [Fact]
    public async Task ValidCredentials_AreCachedSoTheNextRequestSkipsThePing()
    {
        var middleware = CreateMiddleware();

        var first = await InvokeAsync(middleware, "u=alice&p=secret");
        var second = await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(200, first.Response.StatusCode);
        Assert.Equal(200, second.Response.StatusCode);
        Assert.Equal(2, _nextCount);
        Assert.Equal(1, _pingCount);
    }

    [Fact]
    public async Task WrongPassword_Returns401WithCode40()
    {
        _upstream = () => Ok(WrongPasswordResponse);
        var middleware = CreateMiddleware();

        var context = await InvokeAsync(middleware, "u=alice&p=wrong");

        Assert.Equal(401, context.Response.StatusCode);
        Assert.Contains("\"code\": 40", Body(context));
        Assert.Equal(0, _nextCount);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task UnreachableUpstream_Returns503AndSkipsPingsDuringBackoff(Type exceptionType)
    {
        _upstream = () => throw (Exception)Activator.CreateInstance(exceptionType)!;
        var middleware = CreateMiddleware();

        var first = await InvokeAsync(middleware, "u=alice&p=secret");
        var second = await InvokeAsync(middleware, "u=bob&p=other");

        Assert.Equal(503, first.Response.StatusCode);
        Assert.Contains("\"code\": 0", Body(first));
        Assert.Contains("unreachable", Body(first));
        Assert.Equal(503, second.Response.StatusCode);
        Assert.Equal(1, _pingCount);
        Assert.Equal(0, _nextCount);
    }

    [Fact]
    public async Task CachedCredentials_StillPassWhileUpstreamIsDown()
    {
        var middleware = CreateMiddleware();
        await InvokeAsync(middleware, "u=alice&p=secret");

        _upstream = () => throw new HttpRequestException("connection refused");
        await InvokeAsync(middleware, "u=bob&p=other");
        var cached = await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(200, cached.Response.StatusCode);
        Assert.Equal(2, _nextCount);
    }

    [Fact]
    public async Task UpstreamHttpError_Returns503WithoutBackoff()
    {
        _upstream = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var middleware = CreateMiddleware();

        var first = await InvokeAsync(middleware, "u=alice&p=secret");
        var second = await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(503, first.Response.StatusCode);
        Assert.Contains("Subsonic server error", Body(first));
        Assert.Equal(503, second.Response.StatusCode);
        Assert.Equal(2, _pingCount);
    }

    [Fact]
    public async Task UnexpectedError_Returns503WithoutBackoff()
    {
        _upstream = () => throw new InvalidOperationException("bug");
        var middleware = CreateMiddleware();

        var first = await InvokeAsync(middleware, "u=alice&p=secret");
        _upstream = () => Ok(OkResponse);
        var second = await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(503, first.Response.StatusCode);
        Assert.Equal(200, second.Response.StatusCode);
        Assert.Equal(2, _pingCount);
    }

    [Fact]
    public async Task MissingCredentials_Returns401WithoutPing()
    {
        var middleware = CreateMiddleware();

        var context = await InvokeAsync(middleware, "c=client");

        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal(0, _pingCount);
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 0)]
    public async Task AdminsOnly_SendsOnlyAdminsThroughOctoFiesta(bool admin, int expectedNext, int expectedForwards)
    {
        _role = () => Ok(UserResponse(admin));
        var middleware = CreateMiddleware(externalAdminsOnly: true);

        var context = await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(expectedNext, _nextCount);
        Assert.Equal(expectedForwards, _forwardCount);
        if (!admin)
            Assert.Equal("library", Body(context));
    }

    [Fact]
    public async Task AdminsOnly_ReadsTheRoleOnceWhileTheCredentialsAreCached()
    {
        var middleware = CreateMiddleware(externalAdminsOnly: true);

        await InvokeAsync(middleware, "u=alice&p=secret");
        await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(1, _roleCount);
        Assert.Equal(2, _forwardCount);
    }

    [Fact]
    public async Task AdminsOnly_WhenTheRoleCannotBeRead_TreatsTheUserAsNotAdmin()
    {
        _role = () => throw new HttpRequestException("connection reset");
        var middleware = CreateMiddleware(externalAdminsOnly: true);

        await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(0, _nextCount);
        Assert.Equal(1, _forwardCount);
    }

    [Fact]
    public async Task WithoutAdminsOnly_TheRoleIsNeverAsked()
    {
        var middleware = CreateMiddleware();

        await InvokeAsync(middleware, "u=alice&p=secret");

        Assert.Equal(0, _roleCount);
        Assert.Equal(1, _nextCount);
    }

    private SubsonicAuthenticationMiddleware CreateMiddleware(bool externalAdminsOnly = false)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/rest/getUser")
                {
                    _roleCount++;
                    return _role();
                }
                if (path != "/rest/ping")
                {
                    _forwardCount++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("library") };
                }
                _pingCount++;
                return _upstream();
            });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));
        _factory = factory.Object;

        return new SubsonicAuthenticationMiddleware(
            _ =>
            {
                _nextCount++;
                return Task.CompletedTask;
            },
            NullLogger<SubsonicAuthenticationMiddleware>.Instance,
            Options.Create(Settings(externalAdminsOnly)),
            factory.Object);
    }

    private static SubsonicSettings Settings(bool externalAdminsOnly = false) =>
        new() { Url = "http://navidrome:4533", ExternalAdminsOnly = externalAdminsOnly };

    private static string UserResponse(bool admin) =>
        """{"subsonic-response":{"status":"ok","user":{"username":"alice","adminRole":""" + (admin ? "true" : "false") + "}}}";

    private async Task<HttpContext> InvokeAsync(SubsonicAuthenticationMiddleware middleware, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/rest/getAlbumList2";
        context.Request.QueryString = new QueryString($"?{query}&v=1.16.1&f=json");
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, new SubsonicRequestParser(),
            new SubsonicProxyService(_factory, Options.Create(Settings()), new HttpContextAccessor()));
        return context;
    }

    private static string Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };
}
