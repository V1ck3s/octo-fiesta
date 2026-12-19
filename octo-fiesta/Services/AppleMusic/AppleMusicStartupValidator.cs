using System.Net;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Validation;

namespace octo_fiesta.Services.AppleMusic;

/// <summary>
/// Checks that alacarte answers with the token given, and that its music folder is mounted.
/// </summary>
public class AppleMusicStartupValidator : BaseStartupValidator
{
    private readonly AppleMusicSettings _settings;
    private readonly IServiceProvider _serviceProvider;

    public override string ServiceName => "Apple Music";

    public AppleMusicStartupValidator(
        IOptions<AppleMusicSettings> settings,
        HttpClient httpClient,
        IServiceProvider serviceProvider)
        : base(httpClient)
    {
        _settings = settings.Value;
        _serviceProvider = serviceProvider;
    }

    public override async Task<ValidationResult> ValidateAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.AlacarteUrl))
        {
            WriteStatus("alacarte", "NOT CONFIGURED", ConsoleColor.Red);
            WriteDetail("Set APPLE_MUSIC_ALACARTE_URL and APPLE_MUSIC_API_TOKEN, shown in alacarte's Settings → Integrations");
            return ValidationResult.NotConfigured("alacarte not configured");
        }

        WriteStatus("alacarte", _settings.AlacarteUrl.Trim(), ConsoleColor.Cyan);
        if (string.IsNullOrWhiteSpace(_settings.ApiToken))
        {
            WriteStatus("API token", "NOT CONFIGURED", ConsoleColor.Red);
            WriteDetail("Set APPLE_MUSIC_API_TOKEN, shown in alacarte's Settings → Integrations");
            return ValidationResult.NotConfigured("alacarte token not configured");
        }
        WriteStatus("API token", MaskSecret(_settings.ApiToken.Trim()), ConsoleColor.Cyan);

        if (string.IsNullOrWhiteSpace(_settings.AlacarteMusicPath) || !Directory.Exists(_settings.AlacarteMusicPath))
        {
            WriteStatus("alacarte music folder", "NOT FOUND", ConsoleColor.Red);
            WriteDetail("Mount alacarte's music folder in octo-fiesta and set APPLE_MUSIC_ALACARTE_MUSIC_PATH to it");
            return ValidationResult.NotConfigured("alacarte music folder not found");
        }
        WriteStatus("alacarte music folder", Path.GetFullPath(_settings.AlacarteMusicPath), ConsoleColor.Cyan);

        // Only registered when Apple Music is the configured music service
        var client = _serviceProvider.GetService<AlacarteClient>();
        if (client is null)
        {
            return ValidationResult.Success("Apple Music configured");
        }

        try
        {
            var status = await client.CheckAsync(cancellationToken);
            switch (status)
            {
                case HttpStatusCode.OK:
                    WriteStatus("alacarte", "REACHABLE", ConsoleColor.Green);
                    return ValidationResult.Success("Apple Music validation completed");
                case HttpStatusCode.Unauthorized:
                    WriteStatus("API token", "INVALID", ConsoleColor.Red);
                    WriteDetail("Copy the token again from alacarte's Settings → Integrations");
                    return ValidationResult.Failure("INVALID", "alacarte rejected the token");
                case HttpStatusCode.NotFound:
                    WriteStatus("alacarte", "INTEGRATION OFF", ConsoleColor.Red);
                    WriteDetail("Turn on the octo-fiesta integration in alacarte's Settings → Integrations");
                    return ValidationResult.Failure("OFF", "the octo-fiesta integration is off in alacarte");
                default:
                    WriteStatus("alacarte", $"HTTP {(int)status}", ConsoleColor.Yellow);
                    return ValidationResult.Failure($"{status}", "alacarte returned an error");
            }
        }
        catch (Exception ex)
        {
            var result = HandleException(ex, "alacarte");
            WriteValidationResult("alacarte", result);
            WriteDetail("Check that APPLE_MUSIC_ALACARTE_URL points to a running alacarte");
            return result;
        }
    }
}
