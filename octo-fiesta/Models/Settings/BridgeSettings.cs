namespace octo_fiesta.Models.Settings;

/// <summary>
/// Configuration for the Bridge provider: a self-hosted catalog that serves the Bridge API
/// described in docs/bridge-provider.md.
/// </summary>
public class BridgeSettings
{
    /// <summary>
    /// Address of the bridge, e.g. http://my-bridge:8090
    /// Environment variable: BRIDGE_URL
    /// </summary>
    public string? Url { get; set; }

    internal Uri? BaseAddress =>
        Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/")
            : null;

    /// <summary>
    /// Optional token, sent to the bridge as "Authorization: Bearer &lt;token&gt;"
    /// Environment variable: BRIDGE_TOKEN
    /// </summary>
    public string? Token { get; set; }
}
