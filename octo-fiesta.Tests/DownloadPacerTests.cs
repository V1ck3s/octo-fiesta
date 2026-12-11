using System.Diagnostics;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Tests;

public class DownloadPacerTests
{
    [Fact]
    public async Task WithoutPauseOrLimit_NeverWaits()
    {
        var pacer = new DownloadPacer(TimeSpan.Zero, 0);
        var watch = Stopwatch.StartNew();

        for (var i = 0; i < 20; i++)
        {
            await pacer.WaitTurnAsync(CancellationToken.None);
        }

        Assert.False(pacer.Enabled);
        Assert.True(watch.ElapsedMilliseconds < 100);
    }

    [Fact]
    public async Task Pause_SpacesOutTwoDownloads()
    {
        var pacer = new DownloadPacer(TimeSpan.FromMilliseconds(200), 0);

        await pacer.WaitTurnAsync(CancellationToken.None);
        var watch = Stopwatch.StartNew();
        await pacer.WaitTurnAsync(CancellationToken.None);

        Assert.True(watch.ElapsedMilliseconds >= 180, $"waited {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Limit_HoldsTheNextDownloadUntilTheWindowFrees()
    {
        var pacer = new DownloadPacer(TimeSpan.Zero, 2, window: TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        await pacer.WaitTurnAsync(CancellationToken.None);
        await pacer.WaitTurnAsync(CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds < 100);

        await pacer.WaitTurnAsync(CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds >= 280, $"waited {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Waiting_StopsWhenCancelled()
    {
        var pacer = new DownloadPacer(TimeSpan.FromHours(1), 0);
        await pacer.WaitTurnAsync(CancellationToken.None);

        using var cancellation = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pacer.WaitTurnAsync(cancellation.Token));
    }
}
