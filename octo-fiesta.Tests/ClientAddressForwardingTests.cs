using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using octo_fiesta.Middleware;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Tests;

public class ClientAddressForwardingTests
{
    private const string SubsonicUrl = "http://navidrome:4533";

    [Fact]
    public async Task RequestToSubsonic_CarriesTheClientAddressInsteadOfWhatTheClientSent()
    {
        var sent = await SendAsync($"{SubsonicUrl}/rest/ping", IPAddress.Parse("203.0.113.7"), request =>
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.1");
            request.Headers.TryAddWithoutValidation("X-Real-IP", "198.51.100.1");
            request.Headers.TryAddWithoutValidation("Forwarded", "for=198.51.100.1");
            request.Headers.TryAddWithoutValidation("Remote-User", "admin");
        });

        Assert.Equal(new[] { "203.0.113.7" }, sent.Headers.GetValues("X-Forwarded-For"));
        Assert.Equal(new[] { "203.0.113.7" }, sent.Headers.GetValues("X-Real-IP"));
        Assert.False(sent.Headers.Contains("Forwarded"));
        Assert.False(sent.Headers.Contains("Remote-User"));
    }

    [Fact]
    public async Task RequestToSubsonic_GivesAnIPv4ClientInItsUsualForm()
    {
        var sent = await SendAsync($"{SubsonicUrl}/rest/ping", IPAddress.Parse("203.0.113.7").MapToIPv6());

        Assert.Equal(new[] { "203.0.113.7" }, sent.Headers.GetValues("X-Real-IP"));
    }

    [Fact]
    public async Task RequestToAProvider_DoesNotRevealTheClient()
    {
        var sent = await SendAsync("https://api.deezer.com/track/1", IPAddress.Parse("203.0.113.7"));

        Assert.False(sent.Headers.Contains("X-Forwarded-For"));
        Assert.False(sent.Headers.Contains("X-Real-IP"));
    }

    [Fact]
    public async Task RequestOutsideAClientRequest_HasNoClientAddress()
    {
        var sent = await SendAsync($"{SubsonicUrl}/rest/startScan", client: null);

        Assert.False(sent.Headers.Contains("X-Forwarded-For"));
    }

    [Fact]
    public void TrustedProxies_AcceptsAddressesAndRanges()
    {
        var options = new ForwardedHeadersOptions();

        TrustedProxies.Configure(options, "10.0.0.5, 172.18.0.0/16,::1");

        Assert.Equal(new[] { IPAddress.Parse("10.0.0.5"), IPAddress.IPv6Loopback }, options.KnownProxies);
        Assert.Single(options.KnownNetworks);
        Assert.Equal(IPAddress.Parse("172.18.0.0"), options.KnownNetworks[0].Prefix);
        Assert.Equal(16, options.KnownNetworks[0].PrefixLength);
    }

    [Fact]
    public void TrustedProxies_RejectsAnEntryThatIsNotAnAddress()
    {
        Assert.Throws<InvalidOperationException>(() => TrustedProxies.Configure(new ForwardedHeadersOptions(), "proxy.local"));
    }

    [Fact]
    public async Task TrustedProxy_GivesTheClientAddress_AnyOtherSenderIsTakenAsIs()
    {
        var options = new ForwardedHeadersOptions();
        TrustedProxies.Configure(options, "10.0.0.0/8");

        Assert.Equal("203.0.113.7", await ClientSeenAsync(options, from: "10.0.0.2", forwardedFor: "198.51.100.1, 203.0.113.7"));
        Assert.Equal("192.0.2.9", await ClientSeenAsync(options, from: "192.0.2.9", forwardedFor: "203.0.113.7"));
    }

    private static async Task<string?> ClientSeenAsync(ForwardedHeadersOptions options, string from, string forwardedFor)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(from);
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        string? seen = null;
        var middleware = new ForwardedHeadersMiddleware(
            ctx => { seen = ctx.Connection.RemoteIpAddress?.ToString(); return Task.CompletedTask; },
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, Options.Create(options));
        await middleware.Invoke(context);
        return seen;
    }

    private static async Task<HttpRequestMessage> SendAsync(string url, IPAddress? client, Action<HttpRequestMessage>? prepare = null)
    {
        var accessor = new HttpContextAccessor();
        if (client != null)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = client;
            accessor.HttpContext = context;
        }
        var capture = new CaptureHandler();
        var handler = new ClientAddressHandler(accessor, Options.Create(new SubsonicSettings { Url = SubsonicUrl }))
        {
            InnerHandler = capture
        };
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        prepare?.Invoke(request);
        await new HttpMessageInvoker(handler).SendAsync(request, CancellationToken.None);
        return capture.Sent!;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
