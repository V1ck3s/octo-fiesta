using Moq;
using Moq.Protected;
using octo_fiesta.Models.Domain;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Tests;

public class NativeMetadataTagsTests
{
    [Theory]
    [InlineData("qobuz", true, "1")]
    [InlineData("qobuz", false, "0")]
    [InlineData("qobuz", null, null)]
    [InlineData("tidal", null, null)]
    [InlineData("deezer", null, null)]
    public async Task FlacTagsSurviveReadback(string provider, bool? advisory, string? expected)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        // A 10 ms silent FLAC generated with ffmpeg; no external fixture or media download.
        File.WriteAllBytes(path, Convert.FromBase64String(SilentFlac));
        try
        {
            await new MetadataWriter().Write(path, new Song { ExternalProvider = provider, ExplicitContentLyrics = 1, Title = "Song", Artist = "Artist", Album = "Album",
                Isrc = "GBTEST000001", Barcode = "0012345678901", Label = "Label", IsExplicit = advisory,
                Copyright = "Copyright Owner" });
            using var reread = TagLib.File.Create(path);
            var tags = Assert.IsType<TagLib.Ogg.XiphComment>(reread.GetTag(TagLib.TagTypes.Xiph));
            Assert.Equal("GBTEST000001", tags.GetFirstField("ISRC"));
            Assert.Equal("0012345678901", tags.GetFirstField("BARCODE"));
            Assert.Equal("Label", tags.GetFirstField("LABEL"));
            Assert.Equal(expected, tags.GetFirstField("ITUNESADVISORY"));
            Assert.Equal("Copyright Owner", reread.Tag.Copyright);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FlacKeepsEveryArtist()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentFlac));
        try
        {
            await new MetadataWriter().Write(path, SongWithTwoArtists());
            using var reread = TagLib.File.Create(path);
            var tags = Assert.IsType<TagLib.Ogg.XiphComment>(reread.GetTag(TagLib.TagTypes.Xiph));
            Assert.Equal(new[] { "The Kid Laroi", "Justin Bieber" }, tags.GetField("ARTISTS"));
            Assert.Equal(new[] { "The Kid Laroi, Justin Bieber" }, tags.GetField("ARTIST"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Mp3KeepsEveryArtist()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentMp3));
        try
        {
            await new MetadataWriter().Write(path, SongWithTwoArtists());
            using var reread = TagLib.File.Create(path);
            var id3 = Assert.IsType<TagLib.Id3v2.Tag>(reread.GetTag(TagLib.TagTypes.Id3v2));
            Assert.Equal(new[] { "The Kid Laroi", "Justin Bieber" },
                TagLib.Id3v2.UserTextInformationFrame.Get(id3, "ARTISTS", false)!.Text);
            Assert.Equal(new[] { "The Kid Laroi, Justin Bieber" }, reread.Tag.Performers);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true, "1")]
    [InlineData(false, "0")]
    [InlineData(null, null)]
    public async Task Mp3KeepsTheAdvisory(bool? advisory, string? expected)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentMp3));
        try
        {
            await new MetadataWriter().Write(path, new Song { Title = "Song", Artist = "Artist", Album = "Album", IsExplicit = advisory });
            using var reread = TagLib.File.Create(path);
            var id3 = Assert.IsType<TagLib.Id3v2.Tag>(reread.GetTag(TagLib.TagTypes.Id3v2));
            Assert.Equal(expected, TagLib.Id3v2.UserTextInformationFrame.Get(id3, "ITUNESADVISORY", false)?.Text.Single());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Mp3KeepsTheIsrcInItsOwnFrame()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentMp3));
        try
        {
            await new MetadataWriter().Write(path, new Song { Title = "Song", Artist = "Artist", Album = "Album", Isrc = "GBTEST000001" });
            using var reread = TagLib.File.Create(path);
            var id3 = Assert.IsType<TagLib.Id3v2.Tag>(reread.GetTag(TagLib.TagTypes.Id3v2));
            Assert.Equal(new[] { "GBTEST000001" }, TagLib.Id3v2.TextInformationFrame.Get(id3, "TSRC", false)!.Text);
            Assert.Null(reread.Tag.Comment);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task M4aKeepsTheIsrcInItsOwnBox()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".m4a");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentM4a));
        try
        {
            await new MetadataWriter().Write(path, new Song { Title = "Song", Artist = "Artist", Album = "Album", Isrc = "GBTEST000001" });
            using var reread = TagLib.File.Create(path);
            var apple = Assert.IsType<TagLib.Mpeg4.AppleTag>(reread.GetTag(TagLib.TagTypes.Apple));
            Assert.Equal("GBTEST000001", apple.GetDashBox("com.apple.iTunes", "ISRC"));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true, (byte)1)]
    [InlineData(false, (byte)0)]
    [InlineData(null, null)]
    public async Task M4aKeepsLabelBarcodeAdvisoryAndEveryArtist(bool? advisory, byte? expected)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".m4a");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentM4a));
        try
        {
            var song = SongWithTwoArtists();
            song.Barcode = "0012345678901";
            song.Label = "Label";
            song.IsExplicit = advisory;
            await new MetadataWriter().Write(path, song);

            using var reread = TagLib.File.Create(path);
            var apple = Assert.IsType<TagLib.Mpeg4.AppleTag>(reread.GetTag(TagLib.TagTypes.Apple));
            Assert.Equal("0012345678901", apple.GetDashBox("com.apple.iTunes", "BARCODE"));
            Assert.Equal("Label", apple.GetDashBox("com.apple.iTunes", "LABEL"));
            Assert.Equal(new[] { "The Kid Laroi", "Justin Bieber" }, apple.GetDashBoxes("com.apple.iTunes", "ARTISTS"));
            Assert.Equal(new[] { "The Kid Laroi, Justin Bieber" }, reread.Tag.Performers);
            var rating = apple.DataBoxes("rtng").SingleOrDefault();
            Assert.Equal(expected, rating?.Data.Data.Single());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MusicBrainzIdsAreWrittenOnlyWhenTheLookupIsOn(bool lookup)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        File.WriteAllBytes(path, Convert.FromBase64String(SilentFlac));
        var handler = new Moq.Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", Moq.Protected.ItExpr.IsAny<HttpRequestMessage>(), Moq.Protected.ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("/isrc/")
                    ? "{\"recordings\":[{\"id\":\"rec-1\"}]}"
                    : "{\"releases\":[{\"id\":\"rel-1\",\"barcode\":\"0012345678901\"}]}")
            });
        var factory = new Moq.Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(Moq.It.IsAny<string>())).Returns(new HttpClient(handler.Object));
        var musicBrainz = new octo_fiesta.Services.MusicBrainz.MusicBrainzService(factory.Object,
            Microsoft.Extensions.Options.Options.Create(new octo_fiesta.Models.Settings.SubsonicSettings { MusicBrainzLookup = lookup }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<octo_fiesta.Services.MusicBrainz.MusicBrainzService>.Instance);
        var services = new Moq.Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(octo_fiesta.Services.MusicBrainz.MusicBrainzService))).Returns(musicBrainz);
        try
        {
            await new MetadataWriter(services.Object).Write(path, new Song
            {
                Title = "Song", Artist = "Artist", Album = "Album", Isrc = "GBTEST000001", Barcode = "0012345678901"
            });
            using var reread = TagLib.File.Create(path);
            Assert.Equal(lookup ? "rec-1" : null, reread.Tag.MusicBrainzTrackId);
            Assert.Equal(lookup ? "rel-1" : null, reread.Tag.MusicBrainzReleaseId);
        }
        finally { File.Delete(path); }
    }

    internal const string SilentFlac = "ZkxhQwAAACIBuQG5AAANAAANCsRA8AAAAbnl+CiEcM+L0UCXUFCB5jQfhAAADgYAAABmZm1wZWcAAAAA//h5CAABuFUAAACMQw==";

    // Three silent MPEG frames generated with ffmpeg
    private const string SilentMp3 = "/+MYxAAAAANIAAAAAExBTUUzLjEwMFVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV/+MYxDsAAANIAAAAAFVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV/+MYxHYAAANIAAAAAFVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV";

    // A 10 ms silent AAC in an MP4 container generated with ffmpeg
    internal const string SilentM4a = "AAAAHGZ0eXBNNEEgAAACAE00QSBpc29taXNvMgAAAAhmcmVlAAAAEG1kYXQBGCAHARggBwAAAtZtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAACgABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAACJXRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAAAAAACgAAAAAAAAAAAAAAAQEAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAACRlZHRzAAAAHGVsc3QAAAAAAAAAAQAAAAoAAAQAAAEAAAAAAZ1tZGlhAAAAIG1kaGQAAAAAAAAAAAAAAAAAAB9AAAAEUFXEAAAAAAAtaGRscgAAAAAAAAAAc291bgAAAAAAAAAAAAAAAFNvdW5kSGFuZGxlcgAAAAFIbWluZgAAABBzbWhkAAAAAAAAAAAAAAAkZGluZgAAABxkcmVmAAAAAAAAAAEAAAAMdXJsIAAAAAEAAAEMc3RibAAAAGpzdHNkAAAAAAAAAAEAAABabXA0YQAAAAAAAAABAAAAAAAAAAAAAgAQAAAAAB9AAAAAAAA2ZXNkcwAAAAADgICAJQABAASAgIAXQBUAAAAAAB9AAAABzwWAgIAFFYhW5QAGgICAAQIAAAAgc3R0cwAAAAAAAAACAAAAAQAABAAAAAABAAAAUAAAABxzdHNjAAAAAAAAAAEAAAABAAAAAgAAAAEAAAAUc3RzegAAAAAAAAAEAAAAAgAAABRzdGNvAAAAAAAAAAEAAAAsAAAAGnNncGQBAAAAcm9sbAAAAAIAAAAB//8AAAAcc2JncAAAAAByb2xsAAAAAQAAAAIAAAABAAAAPXVkdGEAAAA1bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAAAAAAAAAAAAAIaWxzdA==";

    private static Song SongWithTwoArtists() => new()
    {
        Title = "STAY", Artist = "The Kid Laroi", Album = "STAY",
        Artists = [new Artist { Name = "The Kid Laroi" }, new Artist { Name = "Justin Bieber" }]
    };

    private sealed class MetadataWriter : BaseDownloadService
    {
        internal MetadataWriter(IServiceProvider? services = null) : base(Moq.Mock.Of<IHttpClientFactory>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Moq.Mock.Of<octo_fiesta.Services.Local.ILocalLibraryService>(),
            Moq.Mock.Of<octo_fiesta.Services.IMusicMetadataService>(), new octo_fiesta.Models.Settings.SubsonicSettings(),
            services ?? Moq.Mock.Of<IServiceProvider>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { }
        protected override string ProviderName => "qobuz";
        public override Task<bool> IsAvailableAsync() => Task.FromResult(true);
        protected override string? ExtractExternalIdFromAlbumId(string albumId) => albumId;
        protected override string? GetTargetQuality() => null;
        protected override Task<DownloadResult> DownloadTrackAsync(string id, Song song,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        internal Task Write(string path, Song song) => WriteMetadataAsync(path, song, CancellationToken.None);
    }
}
