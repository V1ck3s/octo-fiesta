using System.Net;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Validation;

namespace octo_fiesta.Services.Bridge;

/// <summary>
/// Checks that the bridge answers <c>GET /</c> with the token given. Registered only when the Bridge
/// is a configured music service.
/// </summary>
public class BridgeStartupValidator : BaseStartupValidator
{
    private readonly BridgeSettings _settings;
    private readonly BridgeClient _client;

    public override string ServiceName => "Bridge";

    public BridgeStartupValidator(IOptions<BridgeSettings> settings, BridgeClient client, HttpClient httpClient)
        : base(httpClient)
    {
        _settings = settings.Value;
        _client = client;
    }

    public override async Task<ValidationResult> ValidateAsync(CancellationToken cancellationToken)
    {
        if (_settings.BaseAddress is not { } address)
        {
            WriteStatus("URL", "NOT CONFIGURED", ConsoleColor.Red);
            WriteDetail("Set BRIDGE_URL (Bridge__Url) to the address of your bridge, e.g. http://my-bridge:8090");
            return ValidationResult.NotConfigured("Bridge URL not configured");
        }
        WriteStatus("URL", address.ToString(), ConsoleColor.Cyan);
        if (!string.IsNullOrWhiteSpace(_settings.Token))
        {
            WriteStatus("Token", "CONFIGURED", ConsoleColor.Cyan);
        }

        try
        {
            var (status, about) = await _client.CheckAsync(cancellationToken);
            switch (status)
            {
                case HttpStatusCode.OK when string.IsNullOrWhiteSpace(about?.Name) || string.IsNullOrWhiteSpace(about.Version):
                    WriteStatus("Bridge", "INVALID RESPONSE", ConsoleColor.Red);
                    return ValidationResult.Failure("INVALID RESPONSE", "Expected a bridge name and version at GET /");
                case HttpStatusCode.OK:
                    WriteStatus("Bridge", "REACHABLE", ConsoleColor.Green);
                    WriteDetail($"{about.Name}, API version {about.Version}"
                        + (about?.Audio?.ContentType is { } format ? $", audio as {format}" : ""));
                    return ValidationResult.Success("Bridge validation completed");
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    WriteStatus("Token", "REFUSED", ConsoleColor.Red);
                    WriteDetail("Set BRIDGE_TOKEN (Bridge__Token) to the token your bridge expects");
                    return ValidationResult.Failure("REFUSED", "the bridge refused the token");
                default:
                    WriteStatus("Bridge", $"HTTP {(int)status}", ConsoleColor.Red);
                    WriteDetail("The address does not answer as a bridge: GET / should return its name and version");
                    return ValidationResult.Failure($"{(int)status}", "the bridge returned an error");
            }
        }
        catch (Exception ex)
        {
            var result = HandleException(ex, "Bridge");
            WriteValidationResult("Bridge", result);
            WriteDetail("Check that BRIDGE_URL points to a running bridge");
            return result;
        }
    }
}
