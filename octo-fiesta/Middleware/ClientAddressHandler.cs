using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Middleware;

/// <summary>
/// Tells the Subsonic server which client a request is made for, so its logs and ban tools see
/// the client rather than octo-fiesta. Requests to any other host are left as they are.
/// </summary>
public sealed class ClientAddressHandler : DelegatingHandler
{
    // Navidrome believes these from a trusted source, so a client must never set them through us.
    // Remote-User would even log in without a password.
    private static readonly string[] ClientSuppliedHeaders = ["X-Forwarded-For", "X-Real-IP", "Forwarded", "Remote-User"];

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly SubsonicSettings _subsonicSettings;

    public ClientAddressHandler(IHttpContextAccessor httpContextAccessor, IOptions<SubsonicSettings> subsonicSettings)
    {
        _httpContextAccessor = httpContextAccessor;
        _subsonicSettings = subsonicSettings.Value;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsForSubsonicServer(request.RequestUri))
        {
            foreach (var header in ClientSuppliedHeaders)
                request.Headers.Remove(header);

            var client = _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress;
            if (client != null)
            {
                var address = (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString();
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", address);
                request.Headers.TryAddWithoutValidation("X-Real-IP", address);
            }
        }
        return base.SendAsync(request, cancellationToken);
    }

    private bool IsForSubsonicServer(Uri? target) =>
        target != null
        && Uri.TryCreate(_subsonicSettings.Url, UriKind.Absolute, out var server)
        && Uri.Compare(target, server, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}
