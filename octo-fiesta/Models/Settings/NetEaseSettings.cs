namespace octo_fiesta.Models.Settings;

/// <summary>
/// Configuration for the NetEase Cloud Music metadata and download provider.
/// </summary>
public class NetEaseSettings
{
    public const string DefaultBaseUrl = "https://ncm.squid.wtf";

    /// <summary>
    /// Address of the NetEase Cloud Music API (ncm.squid.wtf or a compatible instance).
    /// Environment variable: NETEASE_BASE_URL
    /// </summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
}
