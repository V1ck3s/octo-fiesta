using System.Net;
using YoutubeExplode;
using YoutubeExplode.Exceptions;

namespace octo_fiesta.Services.YouTubeMusic;

/// <summary>
/// The YoutubeClient that downloads use, renewed when YouTube rejects its visitor.
/// </summary>
/// <remarks>
/// A YoutubeClient keeps the same visitor for its whole life: YoutubeExplode caches the
/// visitorData it got from sw.js_data, and the VISITOR_INFO1_LIVE cookie makes YouTube hand
/// that same visitorData back. YouTube flags some visitors: the player answers as usual, but
/// every stream URL it gives answers 403, or the player asks to "confirm you're not a bot".
/// A flagged visitor stays flagged, so one long-lived client fails every download until the
/// process restarts. A new client gets a new visitor, which most often works.
/// </remarks>
public class YouTubeVisitorSession
{
    /// <summary>
    /// Visitors tried for one operation before giving up.
    /// </summary>
    public const int MaxVisitors = 3;

    private readonly Func<YoutubeClient> _createClient;
    private readonly ILogger<YouTubeVisitorSession> _logger;
    private YoutubeClient _client;

    public YouTubeVisitorSession(ILogger<YouTubeVisitorSession> logger)
        : this(() => new YoutubeClient(new HttpClient(CreatePrimaryHandler())), logger)
    {
    }

    /// <summary>
    /// The handler under each client. Not one from IHttpClientFactory: its pooled handlers keep
    /// cookies, so they would send the rejected visitor's VISITOR_INFO1_LIVE to the new client's
    /// first request and YouTube would hand the same visitor back. YoutubeExplode keeps its own
    /// cookies per client, which is what a new visitor needs.
    /// </summary>
    internal static SocketsHttpHandler CreatePrimaryHandler() => new()
    {
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    internal YouTubeVisitorSession(Func<YoutubeClient> createClient, ILogger<YouTubeVisitorSession> logger)
    {
        _createClient = createClient;
        _logger = logger;
        _client = createClient();
    }

    /// <summary>
    /// The current client, for calls that don't fetch streams.
    /// </summary>
    public YoutubeClient Client => Volatile.Read(ref _client);

    /// <summary>
    /// Runs an operation on the current client, and again on a new visitor when YouTube
    /// rejects the current one, up to <see cref="MaxVisitors"/> visitors.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<YoutubeClient, Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var visitor = 1; ; visitor++)
        {
            var client = Client;
            try
            {
                return await operation(client);
            }
            catch (Exception ex) when (IsVisitorRejected(ex) && visitor < MaxVisitors && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("YouTube rejected the visitor ({Reason}), trying a new one ({Visitor}/{Max})",
                    ex.Message, visitor + 1, MaxVisitors);
                Renew(client);
            }
        }
    }

    /// <summary>
    /// Whether an error means YouTube rejects the visitor, rather than the video or the network.
    /// </summary>
    public static bool IsVisitorRejected(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => true,
        VideoUnplayableException => ex.Message.Contains("not a bot", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// Replaces the client, unless a concurrent download already did. The old one is left to
    /// the garbage collector, as other downloads may still be reading through it.
    /// </summary>
    private void Renew(YoutubeClient rejected)
        => Interlocked.CompareExchange(ref _client, _createClient(), rejected);
}
