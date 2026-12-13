using octo_fiesta.Services.Validation;
using YoutubeExplode;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// Checks that YouTube Music answers a search and serves the audio of the song it finds.
/// YouTube changes what it asks of the apps it serves now and then, which breaks downloads
/// until YoutubeExplode follows.
/// </summary>
public class YouTubeMusicStartupValidator : BaseStartupValidator
{
    private readonly IServiceProvider _serviceProvider;

    public override string ServiceName => "YouTube Music";

    public YouTubeMusicStartupValidator(HttpClient httpClient, IServiceProvider serviceProvider)
        : base(httpClient)
    {
        _serviceProvider = serviceProvider;
    }

    public override async Task<ValidationResult> ValidateAsync(CancellationToken cancellationToken)
    {
        WriteStatus("Account", "NONE NEEDED", ConsoleColor.Cyan);

        // Only registered when YouTube Music is the configured music service
        var metadata = _serviceProvider.GetService<YouTubeMusicClient>() is null ? null : _serviceProvider.GetService<IMusicMetadataService>();
        if (metadata is null)
        {
            return ValidationResult.Success("YouTube Music needs no configuration");
        }

        try
        {
            var song = (await metadata.SearchSongsAsync("Daft Punk One More Time", 1)).FirstOrDefault();
            if (song?.ExternalId is null)
            {
                WriteStatus("Catalog", "NO ANSWER", ConsoleColor.Red);
                WriteDetail("YouTube Music returned no search results from this server");
                return ValidationResult.Failure("NO ANSWER", "YouTube Music returned no search results");
            }
            WriteStatus("Catalog", "REACHABLE", ConsoleColor.Green);

            var manifest = await new YoutubeClient(_httpClient).Videos.Streams.GetManifestAsync(song.ExternalId, cancellationToken);
            if (!manifest.GetAudioOnlyStreams().Any())
            {
                WriteStatus("Streams", "NONE", ConsoleColor.Red);
                WriteDetail("YouTube serves no audio to YoutubeExplode, downloads need an update of octo-fiesta");
                return ValidationResult.Failure("NONE", "YouTube serves no audio stream");
            }
            WriteStatus("Streams", "AVAILABLE", ConsoleColor.Green);
            return ValidationResult.Success("YouTube Music validation completed");
        }
        catch (Exception ex)
        {
            var result = HandleException(ex, "YouTube Music");
            WriteValidationResult("YouTube Music", result);
            WriteDetail("Downloads may need an update of octo-fiesta when YouTube changes its apps");
            return result;
        }
    }
}
