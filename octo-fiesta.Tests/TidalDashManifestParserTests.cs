using octo_fiesta.Services.Common;

namespace octo_fiesta.Tests;

/// <summary>
/// The DASH manifest Tidal serves for HI_RES_LOSSLESS, turned into an ordered URL list
/// with the init segment first.
/// </summary>
public class TidalDashManifestParserTests
{
    // Tidal HI_RES_LOSSLESS shape: SegmentTemplate + SegmentTimeline + absolute URLs + FLAC codec.
    private const string TidalHiResDashXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"
             type="static"
             mediaPresentationDuration="PT0M10.500S">
          <Period>
            <AdaptationSet mimeType="audio/mp4" segmentAlignment="true">
              <Representation id="1" codecs="flac" bandwidth="3200000">
                <SegmentTemplate timescale="44100"
                                 initialization="https://cdn.example/track/init.mp4"
                                 media="https://cdn.example/track/chunk-$Number$.mp4"
                                 startNumber="1">
                  <SegmentTimeline>
                    <S t="0" d="220500" r="1"/>
                    <S d="22050"/>
                  </SegmentTimeline>
                </SegmentTemplate>
              </Representation>
            </AdaptationSet>
          </Period>
        </MPD>
        """;

    [Fact]
    public void Parser_TidalHiResDash_ReturnsInitPlusOrderedSegmentUrls()
    {
        var parsed = TidalDashManifestParser.Parse(TidalHiResDashXml);

        // r="1" → first <S> repeats once (2 segments), second <S> adds one, plus init = 4.
        Assert.Equal(new[]
        {
            "https://cdn.example/track/init.mp4",
            "https://cdn.example/track/chunk-1.mp4",
            "https://cdn.example/track/chunk-2.mp4",
            "https://cdn.example/track/chunk-3.mp4",
        }, parsed.Urls);
        Assert.Equal("flac", parsed.Codecs);
        Assert.Equal("audio/mp4", parsed.MimeType);
    }

    [Fact]
    public void Parser_TidalHiResDash_ComputesDurationFromSegmentTimeline()
    {
        // Σ d·(r+1) / timescale = (220500·2 + 22050) / 44100 = 10.5s
        var parsed = TidalDashManifestParser.Parse(TidalHiResDashXml);
        Assert.NotNull(parsed.DurationSeconds);
        Assert.Equal(10.5, parsed.DurationSeconds!.Value, precision: 3);
    }

    [Fact]
    public void Parser_FixedDurationTemplate_FallsBackToMediaPresentationDuration()
    {
        var xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"
                 type="static"
                 mediaPresentationDuration="PT3M47.339S">
              <Period>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="1" codecs="flac">
                    <SegmentTemplate timescale="1" duration="5"
                                     initialization="https://cdn.example/init.mp4"
                                     media="https://cdn.example/seg-$Number$.mp4"
                                     startNumber="1"/>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var parsed = TidalDashManifestParser.Parse(xml);
        Assert.NotNull(parsed.DurationSeconds);
        Assert.Equal(227.339, parsed.DurationSeconds!.Value, precision: 3);
    }

    [Fact]
    public void Parser_SegmentList_HasNoDuration()
    {
        var xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
              <Period>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="1" codecs="flac">
                    <SegmentList>
                      <Initialization sourceURL="https://cdn.example/init.mp4"/>
                      <SegmentURL media="https://cdn.example/seg-1.mp4"/>
                    </SegmentList>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        Assert.Null(TidalDashManifestParser.Parse(xml).DurationSeconds);
    }

    [Fact]
    public void Parser_HandlesSegmentList()
    {
        var xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
              <Period>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="1" codecs="flac">
                    <SegmentList>
                      <Initialization sourceURL="https://cdn.example/init.mp4"/>
                      <SegmentURL media="https://cdn.example/seg-1.mp4"/>
                      <SegmentURL media="https://cdn.example/seg-2.mp4"/>
                    </SegmentList>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var parsed = TidalDashManifestParser.Parse(xml);

        Assert.Equal(new[]
        {
            "https://cdn.example/init.mp4",
            "https://cdn.example/seg-1.mp4",
            "https://cdn.example/seg-2.mp4",
        }, parsed.Urls);
    }

    [Fact]
    public void Parser_HandlesFixedDurationTemplate()
    {
        // 10.5s total / 5s per segment, ceil → 3 segments + init
        var xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"
                 type="static"
                 mediaPresentationDuration="PT10.5S">
              <Period>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="1" codecs="flac">
                    <SegmentTemplate timescale="1"
                                     duration="5"
                                     initialization="https://cdn.example/init.mp4"
                                     media="https://cdn.example/seg-$Number$.mp4"
                                     startNumber="1"/>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var parsed = TidalDashManifestParser.Parse(xml);

        Assert.Equal(new[]
        {
            "https://cdn.example/init.mp4",
            "https://cdn.example/seg-1.mp4",
            "https://cdn.example/seg-2.mp4",
            "https://cdn.example/seg-3.mp4",
        }, parsed.Urls);
    }

    [Fact]
    public void Parser_ThrowsWhenNoSegmentInfo()
    {
        var xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period>
                <AdaptationSet>
                  <Representation id="1" codecs="flac"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        Assert.Throws<InvalidOperationException>(() => TidalDashManifestParser.Parse(xml));
    }
}
