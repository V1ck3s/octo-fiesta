using octo_fiesta.Models.Domain;
using octo_fiesta.Services.PostDownload;

namespace octo_fiesta.Tests;

public class PostDownloadCommandTests
{
    [Theory]
    [InlineData("beet import -q {dir}", new[] { "beet", "import", "-q", "{dir}" })]
    [InlineData("  a   b\tc  ", new[] { "a", "b", "c" })]
    [InlineData("sh -c 'echo \"$1\" | tee x' sh", new[] { "sh", "-c", "echo \"$1\" | tee x", "sh" })]
    [InlineData("say \"a \\\"b\\\" \\\\ \\n\"", new[] { "say", "a \"b\" \\ \\n" })]
    [InlineData("a\\ b c''d \"\"", new[] { "a b", "cd", "" })]
    [InlineData("", new string[0])]
    public void Split_HandlesQuotesAndEscapes(string commandLine, string[] expected)
    {
        Assert.Equal(expected, CommandLineSplitter.Split(commandLine));
    }

    [Theory]
    [InlineData("echo 'open")]
    [InlineData("echo \"open")]
    [InlineData("echo \\")]
    public void Split_RejectsUnterminatedInput(string commandLine)
    {
        Assert.Throws<FormatException>(() => CommandLineSplitter.Split(commandLine));
    }

    [Fact]
    public void ForTrack_ReplacesPlaceholdersInsideEachArgument()
    {
        var path = Path.Combine("/music", "AC DC", "Back in Black", "01 - Hells Bells.flac");
        var song = new Song
        {
            Title = "Hells Bells",
            Artist = "AC/DC",
            Album = "Back in Black",
            AlbumId = "ext-deezer-album-42",
            Track = 1,
            DiscNumber = 1,
            Year = 1980,
            ExternalProvider = "deezer",
            ExternalId = "123"
        };

        var command = PostDownloadCommandBuilder.ForTrack(
            CommandLineSplitter.Split("beet import -qs --set=source={provider}:{id} {path} {unknown} {ALBUMARTIST}"),
            song, path);

        Assert.Equal(PostDownloadCommandBuilder.TrackEvent, command.Event);
        Assert.Equal(new[] { "beet", "import", "-qs", "--set=source=deezer:123", path, "{unknown}", "AC/DC" }, command.Arguments);
        Assert.Equal(path, command.Environment["OCTO_FIESTA_PATH"]);
        Assert.Equal(Path.GetDirectoryName(path), command.Environment["OCTO_FIESTA_DIR"]);
        Assert.Equal("AC/DC", command.Environment["OCTO_FIESTA_ALBUM_ARTIST"]);
        Assert.Equal("1980", command.Environment["OCTO_FIESTA_YEAR"]);
        Assert.Equal("track", command.Environment["OCTO_FIESTA_EVENT"]);
    }

    [Fact]
    public void ForAlbum_UsesTheAlbumFolderAndExpandsPaths()
    {
        var albumDir = Path.Combine("/music", "Artist", "Album");
        var paths = new[]
        {
            Path.Combine(albumDir, "CD1", "01 - A.flac"),
            Path.Combine(albumDir, "CD1", "02 - B.flac"),
            Path.Combine(albumDir, "CD2", "01 - C.flac")
        };
        var album = new Album { Title = "Album", Artist = "Artist", Year = 2001 };

        var command = PostDownloadCommandBuilder.ForAlbum(
            CommandLineSplitter.Split("tag --dir={dir} {paths} --album {album}"),
            album, "qobuz", "99", paths);

        Assert.Equal(PostDownloadCommandBuilder.AlbumEvent, command.Event);
        Assert.Equal(
            new[] { "tag", "--dir=" + albumDir }.Concat(paths).Concat(new[] { "--album", "Album" }),
            command.Arguments);
        Assert.Equal(string.Join('\n', paths), command.Environment["OCTO_FIESTA_PATHS"]);
        Assert.Equal("99", command.Environment["OCTO_FIESTA_ALBUM_ID"]);
    }

    [Fact]
    public void ForAlbum_DirIsTheTrackFolderForASingleFolderAlbum()
    {
        var albumDir = Path.Combine("/music", "Artist", "Album");
        var paths = new[] { Path.Combine(albumDir, "01.flac"), Path.Combine(albumDir, "02.flac") };

        var command = PostDownloadCommandBuilder.ForAlbum(
            CommandLineSplitter.Split("beet import -q {dir}"), new Album(), "deezer", "1", paths);

        Assert.Equal(albumDir, command.Arguments[^1]);
    }

    [Fact]
    public void ForAlbum_DoesNotTreatASiblingWithACommonPrefixAsAParent()
    {
        var paths = new[]
        {
            Path.Combine("/music", "Artist", "Album", "01.flac"),
            Path.Combine("/music", "Artist", "Album (Deluxe)", "01.flac")
        };

        var command = PostDownloadCommandBuilder.ForAlbum(
            CommandLineSplitter.Split("{dir}"), new Album(), "deezer", "1", paths);

        Assert.Equal(Path.Combine("/music", "Artist"), command.Arguments[0]);
    }
}
