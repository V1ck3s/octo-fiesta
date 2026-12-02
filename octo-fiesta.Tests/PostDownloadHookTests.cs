using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.PostDownload;

namespace octo_fiesta.Tests;

// Runs real processes through sh, available on the Linux CI runners and in the Docker image
public class PostDownloadHookTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "octo-fiesta-post-download-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<ILocalLibraryService> _localLibraryServiceMock = new();

    public PostDownloadHookTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Directory.Delete(_dir, true);
    }

    private PostDownloadHook CreateHook(PostDownloadSettings settings) =>
        new(Options.Create(settings), _localLibraryServiceMock.Object, NullLogger<PostDownloadHook>.Instance);

    private static Song Song(string title) => new() { Title = title, Artist = "Artist", Album = "Album", ExternalProvider = "deezer", ExternalId = "1" };

    [Fact]
    public async Task TrackDownloaded_RunsTheCommandWithArgumentsAndEnvironment()
    {
        var output = Path.Combine(_dir, "out.txt");
        var hook = CreateHook(new PostDownloadSettings
        {
            TrackCommand = $"sh -c 'printf \"%s|%s|%s\" \"$1\" \"$OCTO_FIESTA_TITLE\" \"$OCTO_FIESTA_EVENT\" > \"$2\"' sh {{path}} {output}"
        });

        hook.TrackDownloaded(Song("It's \"quoted\" & spaced"), "/music/a b/c.flac");
        await hook.DrainAsync();

        Assert.Equal("/music/a b/c.flac|It's \"quoted\" & spaced|track", File.ReadAllText(output));
    }

    [Fact]
    public async Task Commands_RunOneAtATimeInOrder()
    {
        var output = Path.Combine(_dir, "order.txt");
        // Each command appends its start and end; overlapping runs would interleave them
        var hook = CreateHook(new PostDownloadSettings
        {
            TrackCommand = $"sh -c 'echo start \"$1\" >> \"$2\"; sleep 0.2; echo end \"$1\" >> \"$2\"' sh {{title}} {output}"
        });

        hook.TrackDownloaded(Song("1"), "/x/1.flac");
        hook.TrackDownloaded(Song("2"), "/x/2.flac");
        hook.TrackDownloaded(Song("3"), "/x/3.flac");
        await hook.DrainAsync();

        Assert.Equal(new[] { "start 1", "end 1", "start 2", "end 2", "start 3", "end 3" }, File.ReadAllLines(output));
    }

    [Fact]
    public async Task AlbumDownloaded_RunsOnlyTheAlbumCommand()
    {
        var output = Path.Combine(_dir, "album.txt");
        var hook = CreateHook(new PostDownloadSettings
        {
            AlbumCommand = $"sh -c 'printf \"%s \" \"$@\" > {output}' sh {{dir}} {{paths}}"
        });

        Assert.True(hook.HasAlbumCommand);
        hook.TrackDownloaded(Song("ignored"), "/music/Artist/Album/01.flac");
        hook.AlbumDownloaded(new Album { Title = "Album" }, "deezer", "7",
            new[] { "/music/Artist/Album/01.flac", "/music/Artist/Album/02.flac" });
        await hook.DrainAsync();

        Assert.Equal("/music/Artist/Album /music/Artist/Album/01.flac /music/Artist/Album/02.flac ", File.ReadAllText(output));
    }

    [Fact]
    public async Task Rescan_OnlyWhenEnabledAndTheCommandSucceeds()
    {
        var withoutRescan = CreateHook(new PostDownloadSettings { TrackCommand = "true" });
        withoutRescan.TrackDownloaded(Song("a"), "/x/a.flac");
        await withoutRescan.DrainAsync();
        _localLibraryServiceMock.Verify(x => x.TriggerLibraryScanAsync(), Times.Never);

        var failing = CreateHook(new PostDownloadSettings { TrackCommand = "false", RescanLibrary = true });
        failing.TrackDownloaded(Song("b"), "/x/b.flac");
        await failing.DrainAsync();
        _localLibraryServiceMock.Verify(x => x.TriggerLibraryScanAsync(), Times.Never);

        var withRescan = CreateHook(new PostDownloadSettings { TrackCommand = "true", RescanLibrary = true });
        withRescan.TrackDownloaded(Song("c"), "/x/c.flac");
        await withRescan.DrainAsync();
        _localLibraryServiceMock.Verify(x => x.TriggerLibraryScanAsync(), Times.Once);
    }

    [Fact]
    public async Task FailuresDoNotStopTheQueue()
    {
        var output = Path.Combine(_dir, "after.txt");
        var hook = CreateHook(new PostDownloadSettings
        {
            TrackCommand = $"sh -c 'test \"$1\" = ok && touch {output}; test \"$1\" = ok' sh {{title}}"
        });

        hook.TrackDownloaded(Song("fails"), "/x/1.flac");
        hook.TrackDownloaded(Song("ok"), "/x/2.flac");
        await hook.DrainAsync();

        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task MissingProgram_IsLoggedNotThrown()
    {
        var hook = CreateHook(new PostDownloadSettings { TrackCommand = "octo-fiesta-no-such-program {path}" });

        hook.TrackDownloaded(Song("a"), "/x/a.flac");
        await hook.DrainAsync();
    }

    [Fact]
    public async Task HangingCommand_IsKilledAtTheTimeout()
    {
        var hook = CreateHook(new PostDownloadSettings { TrackCommand = "sleep 30", TimeoutSeconds = 1 });
        var started = DateTime.UtcNow;

        hook.TrackDownloaded(Song("a"), "/x/a.flac");
        await hook.DrainAsync();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task InteractiveCommand_GetsEndOfInput()
    {
        // cat would wait forever on an open stdin
        var hook = CreateHook(new PostDownloadSettings { TrackCommand = "cat", TimeoutSeconds = 20 });
        var started = DateTime.UtcNow;

        hook.TrackDownloaded(Song("a"), "/x/a.flac");
        await hook.DrainAsync();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("beet import 'unterminated")]
    public void UnsetOrInvalidCommand_IsDisabled(string? command)
    {
        var hook = CreateHook(new PostDownloadSettings { TrackCommand = command, AlbumCommand = command });

        Assert.False(hook.HasAlbumCommand);
        hook.TrackDownloaded(Song("a"), "/x/a.flac");
        Assert.True(hook.DrainAsync().IsCompleted);
    }
}
