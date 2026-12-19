namespace octo_fiesta.Models.Settings;

/// <summary>
/// Configuration for the Apple Music provider, served by an alacarte instance
/// (https://github.com/norifm/alacarte) that holds the Apple Music account.
/// </summary>
public class AppleMusicSettings
{
    /// <summary>
    /// Address of the alacarte web UI, e.g. http://alacarte:7373
    /// </summary>
    public string? AlacarteUrl { get; set; }

    /// <summary>
    /// Token of alacarte's octo-fiesta integration, shown in its Settings → Integrations
    /// </summary>
    public string? ApiToken { get; set; }

    /// <summary>
    /// Where alacarte's music folder is mounted in octo-fiesta. alacarte downloads there,
    /// then octo-fiesta moves each file into its own library, so this folder should not be
    /// one the Subsonic server scans.
    /// </summary>
    public string? AlacarteMusicPath { get; set; }
}
