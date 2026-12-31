using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Validation;

namespace octo_fiesta.Services.NetEase;

/// <summary>
/// Checks that the NetEase API answers a search and resolves a file for the track it finds.
/// </summary>
public class NetEaseStartupValidator : BaseStartupValidator
{
    private readonly NetEaseSettings _settings;
    private readonly IServiceProvider _serviceProvider;

    public override string ServiceName => "NetEase";

    public NetEaseStartupValidator(
        IOptions<NetEaseSettings> settings,
        HttpClient httpClient,
        IServiceProvider serviceProvider)
        : base(httpClient)
    {
        _settings = settings.Value;
        _serviceProvider = serviceProvider;
    }

    public override async Task<ValidationResult> ValidateAsync(CancellationToken cancellationToken)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? NetEaseSettings.DefaultBaseUrl : _settings.BaseUrl.Trim();
        WriteStatus("API", baseUrl, ConsoleColor.Cyan);

        // Only registered when NetEase is the configured music service
        var client = _serviceProvider.GetService<NetEaseClient>();
        if (client is null)
        {
            return ValidationResult.Success("NetEase configured");
        }

        try
        {
            var metadata = _serviceProvider.GetRequiredService<IMusicMetadataService>();
            var song = (await metadata.SearchSongsAsync("Daft Punk One More Time", 1)).FirstOrDefault();
            if (song?.ExternalId is null)
            {
                WriteStatus("Catalog", "NO ANSWER", ConsoleColor.Red);
                WriteDetail("The NetEase API returned no search results from this server");
                return ValidationResult.Failure("NO ANSWER", "NetEase returned no search results");
            }
            WriteStatus("Catalog", "REACHABLE", ConsoleColor.Green);

            // Downloads ask for lossless first; tracks without one still have a 320 kbps file.
            // An unavailable file is still an entry, with a null url.
            if (!await HasFileAsync(NetEaseClient.LosslessBitRate) && !await HasFileAsync(NetEaseClient.Mp3BitRate))
            {
                WriteStatus("Streams", "NONE", ConsoleColor.Red);
                WriteDetail("The track it finds may be region-locked or VIP-only");
                return ValidationResult.Failure("NONE", "NetEase resolves no audio file");
            }

            async Task<bool> HasFileAsync(int bitRate)
            {
                var file = await client.SongUrlAsync(song.ExternalId, bitRate, cancellationToken);
                return NetEaseParser.Str(file?["url"]) is not null && file?["freeTrialInfo"] is null;
            }
            WriteStatus("Streams", "AVAILABLE", ConsoleColor.Green);
            return ValidationResult.Success("NetEase validation completed");
        }
        catch (Exception ex)
        {
            var result = HandleException(ex, "NetEase");
            WriteValidationResult("NetEase", result);
            WriteDetail("Check that the NetEase API address answers and serves the NetEase catalog");
            return result;
        }
    }
}
