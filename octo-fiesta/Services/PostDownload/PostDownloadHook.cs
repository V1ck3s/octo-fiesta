using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.PostDownload;

/// <summary>
/// Runs the user's post-download commands (e.g. a beets import) once files land in
/// permanent storage. Calls return immediately; commands run in the background.
/// </summary>
public interface IPostDownloadHook
{
    /// <summary>Whether an album command is configured, so callers can skip gathering paths.</summary>
    bool HasAlbumCommand { get; }

    void TrackDownloaded(Song song, string path);

    void AlbumDownloaded(Album album, string provider, string albumExternalId, IReadOnlyList<string> trackPaths);
}

/// <summary>
/// Queues commands and runs them one at a time, in order, so tools with a single database
/// (beets) never see two imports at once. A failing or hanging command is logged and killed,
/// it never affects the download.
/// </summary>
public sealed class PostDownloadHook : IPostDownloadHook, IDisposable
{
    private const int MaxOutputChars = 4000;

    private readonly PostDownloadSettings _settings;
    private readonly ILocalLibraryService _localLibraryService;
    private readonly ILogger<PostDownloadHook> _logger;
    private readonly IReadOnlyList<string>? _trackTemplate;
    private readonly IReadOnlyList<string>? _albumTemplate;
    private readonly Channel<PostDownloadCommand> _queue = Channel.CreateUnbounded<PostDownloadCommand>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _worker;

    public PostDownloadHook(IOptions<PostDownloadSettings> settings, ILocalLibraryService localLibraryService, ILogger<PostDownloadHook> logger)
    {
        _settings = settings.Value;
        _localLibraryService = localLibraryService;
        _logger = logger;
        _trackTemplate = ParseTemplate(_settings.TrackCommand, nameof(PostDownloadSettings.TrackCommand));
        _albumTemplate = ParseTemplate(_settings.AlbumCommand, nameof(PostDownloadSettings.AlbumCommand));
        _worker = _trackTemplate == null && _albumTemplate == null ? Task.CompletedTask : Task.Run(ProcessQueueAsync);
    }

    public bool HasAlbumCommand => _albumTemplate != null;

    public void TrackDownloaded(Song song, string path)
    {
        if (_trackTemplate != null)
        {
            _queue.Writer.TryWrite(PostDownloadCommandBuilder.ForTrack(_trackTemplate, song, path));
        }
    }

    public void AlbumDownloaded(Album album, string provider, string albumExternalId, IReadOnlyList<string> trackPaths)
    {
        if (_albumTemplate != null && trackPaths.Count > 0)
        {
            _queue.Writer.TryWrite(PostDownloadCommandBuilder.ForAlbum(_albumTemplate, album, provider, albumExternalId, trackPaths));
        }
    }

    /// <summary>Stops accepting commands and waits for the queued ones (used by tests).</summary>
    public Task DrainAsync()
    {
        _queue.Writer.TryComplete();
        return _worker;
    }

    public void Dispose() => _queue.Writer.TryComplete();

    private IReadOnlyList<string>? ParseTemplate(string? commandLine, string settingName)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        try
        {
            var template = CommandLineSplitter.Split(commandLine);
            if (template.Count == 0)
            {
                return null;
            }
            _logger.LogInformation("Post-download {Setting} enabled: {Command}", settingName, commandLine);
            return template;
        }
        catch (FormatException ex)
        {
            _logger.LogError("Ignoring PostDownload__{Setting}, it cannot be parsed: {Error}", settingName, ex.Message);
            return null;
        }
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var command in _queue.Reader.ReadAllAsync())
        {
            try
            {
                if (await RunAsync(command) && _settings.RescanLibrary)
                {
                    await _localLibraryService.TriggerLibraryScanAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Post-download {Event} command failed", command.Event);
            }
        }
    }

    private async Task<bool> RunAsync(PostDownloadCommand command)
    {
        var startInfo = new ProcessStartInfo(command.Arguments[0])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in command.Arguments.Skip(1))
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var (name, value) in command.Environment)
        {
            startInfo.Environment[name] = value;
        }

        var display = string.Join(' ', command.Arguments);
        _logger.LogInformation("Running post-download {Event} command: {Command}", command.Event, display);

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _logger.LogError("Could not start post-download {Event} command {Program}: {Error}",
                command.Event, command.Arguments[0], ex.Message);
            return false;
        }

        using (process)
        {
            // No one can answer a prompt: an interactive command gets end of input instead of hanging
            process.StandardInput.Close();
            var output = ReadTailAsync(process.StandardOutput);
            var error = ReadTailAsync(process.StandardError);

            var stopwatch = Stopwatch.StartNew();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Exited in the meantime
                }
                await process.WaitForExitAsync();
                _logger.LogWarning("Post-download {Event} command killed after {Timeout}s: {Command}\n{Output}",
                    command.Event, _settings.TimeoutSeconds, display, Combine(await output, await error));
                return false;
            }

            var log = Combine(await output, await error);
            if (process.ExitCode != 0)
            {
                _logger.LogWarning("Post-download {Event} command exited with code {ExitCode}: {Command}\n{Output}",
                    command.Event, process.ExitCode, display, log);
                return false;
            }

            _logger.LogInformation("Post-download {Event} command finished in {Elapsed:0.0}s", command.Event, stopwatch.Elapsed.TotalSeconds);
            if (log.Length > 0)
            {
                _logger.LogDebug("Post-download {Event} command output:\n{Output}", command.Event, log);
            }
            return true;
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader)
    {
        var tail = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > MaxOutputChars)
            {
                tail.Remove(0, tail.Length - MaxOutputChars);
            }
        }
        return tail.ToString();
    }

    private static string Combine(string output, string error) =>
        string.Join('\n', new[] { output.TrimEnd(), error.TrimEnd() }.Where(s => s.Length > 0));
}
