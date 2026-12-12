namespace octo_fiesta.Services.Tidal;

/// <summary>
/// Where the Tidal provider reads the catalogue and the streams. Paths and answers are those
/// of Tidal's v1 API, whether Tidal answers them with the account's own tokens or a
/// self-hosted hifi-api instance answers them with its accounts.
/// </summary>
public interface ITidalApi
{
    Task<bool> IsAvailableAsync();

    /// <summary>
    /// The answer to a catalogue path such as <c>/tracks/1</c>, or null when the call failed.
    /// </summary>
    Task<string?> GetAsync(string path);

    /// <summary>
    /// The playback info of a track at a quality tier, or null when it was refused.
    /// </summary>
    Task<string?> GetPlaybackInfoAsync(string trackId, string quality, CancellationToken cancellationToken);
}
