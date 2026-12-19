using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using octo_fiesta.Services.YouTubeMusic;
using YoutubeExplode;
using YoutubeExplode.Exceptions;

namespace octo_fiesta.Tests;

/// <summary>
/// The session renews its YoutubeClient when YouTube rejects the visitor, as it does for some
/// visitors: the player answers, but every stream URL it hands out answers 403.
/// </summary>
public class YouTubeVisitorSessionTests
{
    /// <summary>
    /// A YouTube that hands out visitor-1, visitor-2... and rejects the visitors it is told to.
    /// </summary>
    private sealed class FakeYouTube : HttpMessageHandler
    {
        private int _visitors;

        public HashSet<string> Rejected { get; } = [];
        public HashSet<string> NotABot { get; } = [];
        public int VisitorsHandedOut => _visitors;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/sw.js_data")
            {
                // Like YouTube, hands the visitor of a VISITOR_INFO1_LIVE cookie back
                var cookie = request.Headers.TryGetValues("Cookie", out var cookies)
                    ? string.Join(";", cookies).Split(';').Select(c => c.Trim())
                        .FirstOrDefault(c => c.StartsWith("VISITOR_INFO1_LIVE=", StringComparison.Ordinal))
                    : null;
                var visitor = cookie?["VISITOR_INFO1_LIVE=".Length..] ?? $"visitor-{Interlocked.Increment(ref _visitors)}";
                var blob = string.Join(",", Enumerable.Repeat("null", 13)) + $",\"{visitor}\"";
                var answer = Answer(HttpStatusCode.OK, $")]}}'[[null,null,[[[{blob}]]]]]");
                answer.Headers.Add("Set-Cookie", $"VISITOR_INFO1_LIVE={visitor}; Domain=.youtube.com; Path=/");
                return answer;
            }
            if (uri.AbsolutePath == "/youtubei/v1/player")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var visitor = System.Text.Json.JsonDocument.Parse(body).RootElement
                    .GetProperty("context").GetProperty("client").GetProperty("visitorData").GetString()!;
                return Answer(HttpStatusCode.OK, NotABot.Contains(visitor) ? LoginRequired : Player(visitor));
            }
            if (uri.Host == "rr1.googlevideo.com")
            {
                var visitor = System.Web.HttpUtility.ParseQueryString(uri.Query)["visitor"]!;
                return Rejected.Contains(visitor)
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                    : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([0, 0]) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Answer(HttpStatusCode code, string body)
            => new(code) { Content = new StringContent(body) };

        private static string Player(string visitor) => $$$"""
            {"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"FGBhQbmPwH8"},
             "streamingData":{"adaptiveFormats":[{"itag":140,
               "url":"https://rr1.googlevideo.com/videoplayback?itag=140&visitor={{{visitor}}}",
               "mimeType":"audio/mp4; codecs=\"mp4a.40.2\"","bitrate":130000,"contentLength":"5000000"}]}}
            """;

        private const string LoginRequired = """
            {"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm you're not a bot"}}
            """;
    }

    private static (YouTubeVisitorSession Session, FakeYouTube YouTube) Session()
    {
        var youtube = new FakeYouTube();
        var session = new YouTubeVisitorSession(
            () => new YoutubeClient(new HttpClient(youtube, disposeHandler: false)),
            NullLogger<YouTubeVisitorSession>.Instance);
        return (session, youtube);
    }

    private static Task<int> AudioStreams(YouTubeVisitorSession session) => session.RunAsync(
        async youtube => (await youtube.Videos.Streams.GetManifestAsync("FGBhQbmPwH8")).GetAudioOnlyStreams().Count(),
        CancellationToken.None);

    [Fact]
    public async Task RunAsync_VisitorWhoseStreamsAnswer403_RetriesWithANewVisitor()
    {
        var (session, youtube) = Session();
        youtube.Rejected.Add("visitor-1");

        Assert.Equal(1, await AudioStreams(session));
        Assert.Equal(2, youtube.VisitorsHandedOut);
    }

    [Fact]
    public async Task RunAsync_AfterRenewal_KeepsTheVisitorThatWorks()
    {
        var (session, youtube) = Session();
        youtube.Rejected.Add("visitor-1");

        await AudioStreams(session);
        await AudioStreams(session);

        Assert.Equal(2, youtube.VisitorsHandedOut);
    }

    [Fact]
    public async Task RunAsync_NotABot_RetriesWithANewVisitor()
    {
        var (session, youtube) = Session();
        youtube.NotABot.Add("visitor-1");

        Assert.Equal(1, await AudioStreams(session));
        Assert.Equal(2, youtube.VisitorsHandedOut);
    }

    [Fact]
    public async Task RunAsync_EveryVisitorRejected_GivesUpAfterMaxVisitors()
    {
        var (session, youtube) = Session();
        for (var i = 1; i <= 10; i++)
        {
            youtube.Rejected.Add($"visitor-{i}");
        }

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => AudioStreams(session));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Equal(YouTubeVisitorSession.MaxVisitors, youtube.VisitorsHandedOut);
    }

    [Fact]
    public async Task RunAsync_OtherErrors_KeepTheVisitor()
    {
        var (session, youtube) = Session();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync<int>(
            _ => throw new InvalidOperationException("no AAC stream"), CancellationToken.None));
        await AudioStreams(session);

        Assert.Equal(1, youtube.VisitorsHandedOut);
    }

    [Fact]
    public void CreatePrimaryHandler_KeepsNoCookies()
        => Assert.False(YouTubeVisitorSession.CreatePrimaryHandler().UseCookies);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    public void IsVisitorRejected_HttpErrors(HttpStatusCode status, bool rejected)
        => Assert.Equal(rejected, YouTubeVisitorSession.IsVisitorRejected(new HttpRequestException("x", null, status)));

    [Fact]
    public void IsVisitorRejected_UnavailableVideo_IsNotTheVisitor()
    {
        Assert.False(YouTubeVisitorSession.IsVisitorRejected(new VideoUnavailableException("Video 'x' is not available. Reason: This video is private.")));
        Assert.True(YouTubeVisitorSession.IsVisitorRejected(new VideoUnavailableException("Video 'x' is not available. Reason: Sign in to confirm you're not a bot.")));
    }
}
