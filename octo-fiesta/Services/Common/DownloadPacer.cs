namespace octo_fiesta.Services.Common;

/// <summary>
/// Spaces out background downloads, with a pause between two of them and a cap on how many
/// start in an hour. Does nothing when both are zero.
/// </summary>
public sealed class DownloadPacer(TimeSpan pause, int perHour, TimeSpan? window = null)
{
    private readonly TimeSpan _window = window ?? TimeSpan.FromHours(1);
    private readonly Queue<DateTime> _starts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime? _lastStart;

    public bool Enabled => pause > TimeSpan.Zero || perHour > 0;

    /// <summary>
    /// Waits until the next download may start, and counts it as started.
    /// </summary>
    public async Task WaitTurnAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                var now = DateTime.UtcNow;
                while (_starts.Count > 0 && now - _starts.Peek() >= _window)
                {
                    _starts.Dequeue();
                }

                var wait = _lastStart is { } last ? last + pause - now : TimeSpan.Zero;
                if (perHour > 0 && _starts.Count >= perHour)
                {
                    var freed = _starts.Peek() + _window - now;
                    wait = freed > wait ? freed : wait;
                }

                if (wait <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(wait, cancellationToken);
            }

            _lastStart = DateTime.UtcNow;
            if (perHour > 0)
            {
                _starts.Enqueue(_lastStart.Value);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
