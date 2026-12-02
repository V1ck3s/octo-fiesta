using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using octo_fiesta.Models.Domain;

namespace octo_fiesta.Services.PostDownload;

/// <summary>
/// A post-download command ready to run: the program and its arguments, placeholders
/// already replaced, and the OCTO_FIESTA_* environment variables describing the download.
/// </summary>
public sealed record PostDownloadCommand(
    string Event,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// Turns a configured command template into a <see cref="PostDownloadCommand"/> for a
/// downloaded track or album.
/// </summary>
public static partial class PostDownloadCommandBuilder
{
    public const string TrackEvent = "track";
    public const string AlbumEvent = "album";

    private const string PathsPlaceholder = "{paths}";
    private const string EnvironmentPrefix = "OCTO_FIESTA_";

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderRegex();

    /// <summary>
    /// Builds the command run after a track download. <paramref name="template"/> must
    /// already be split with <see cref="CommandLineSplitter.Split"/>.
    /// </summary>
    public static PostDownloadCommand ForTrack(IReadOnlyList<string> template, Song song, string path)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["path"] = path,
            ["dir"] = Path.GetDirectoryName(path),
            ["artist"] = song.Artist,
            ["albumArtist"] = song.AlbumArtist ?? song.Artist,
            ["album"] = song.Album,
            ["title"] = song.Title,
            ["track"] = song.Track?.ToString(CultureInfo.InvariantCulture),
            ["disc"] = song.DiscNumber?.ToString(CultureInfo.InvariantCulture),
            ["year"] = song.Year?.ToString(CultureInfo.InvariantCulture),
            ["provider"] = song.ExternalProvider,
            ["id"] = song.ExternalId,
            ["albumId"] = song.AlbumId
        };

        return Build(TrackEvent, template, values, paths: [path]);
    }

    /// <summary>
    /// Builds the command run after an album download. <paramref name="trackPaths"/> are the
    /// album's files; {dir} is the deepest folder holding all of them, so a multi-disc
    /// album with a folder per disc still gets its album folder.
    /// </summary>
    public static PostDownloadCommand ForAlbum(IReadOnlyList<string> template, Album album, string provider, string albumExternalId, IReadOnlyList<string> trackPaths)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["dir"] = CommonDirectory(trackPaths),
            ["artist"] = album.Artist,
            ["albumArtist"] = album.Artist,
            ["album"] = album.Title,
            ["year"] = album.Year?.ToString(CultureInfo.InvariantCulture),
            ["provider"] = provider,
            ["albumId"] = albumExternalId
        };

        return Build(AlbumEvent, template, values, trackPaths);
    }

    private static PostDownloadCommand Build(string eventName, IReadOnlyList<string> template, Dictionary<string, string?> values, IReadOnlyList<string> paths)
    {
        var arguments = new List<string>(template.Count);
        foreach (var token in template)
        {
            if (string.Equals(token, PathsPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange(paths);
                continue;
            }

            // Unknown placeholders are left alone: the braces may mean something to the command
            arguments.Add(PlaceholderRegex().Replace(token, match =>
                values.TryGetValue(match.Groups[1].Value, out var value) ? value ?? string.Empty : match.Value));
        }

        var environment = new Dictionary<string, string>
        {
            [EnvironmentPrefix + "EVENT"] = eventName,
            [EnvironmentPrefix + "PATHS"] = string.Join('\n', paths)
        };
        foreach (var (name, value) in values)
        {
            environment[EnvironmentPrefix + ToEnvironmentName(name)] = value ?? string.Empty;
        }

        return new PostDownloadCommand(eventName, arguments, environment);
    }

    // albumArtist -> ALBUM_ARTIST
    private static string ToEnvironmentName(string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (char.IsUpper(c) && builder.Length > 0)
            {
                builder.Append('_');
            }
            builder.Append(char.ToUpperInvariant(c));
        }
        return builder.ToString();
    }

    private static string? CommonDirectory(IReadOnlyList<string> paths)
    {
        string? common = null;
        foreach (var path in paths)
        {
            var dir = Path.GetDirectoryName(path);
            if (dir == null)
            {
                continue;
            }

            if (common == null)
            {
                common = dir;
                continue;
            }

            while (common != null && !IsSameOrInside(dir, common))
            {
                common = Path.GetDirectoryName(common);
            }
        }
        return common;
    }

    private static bool IsSameOrInside(string dir, string ancestor) =>
        dir == ancestor ||
        dir.StartsWith(Path.EndsInDirectorySeparator(ancestor) ? ancestor : ancestor + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}

/// <summary>
/// Splits a command line into arguments the way a POSIX shell does for words: whitespace
/// separates arguments, single quotes keep their content verbatim, double quotes keep it
/// with backslash escapes for \" and \\, and a backslash outside quotes escapes the next
/// character. Nothing else (variables, globs, pipes) is interpreted.
/// </summary>
public static class CommandLineSplitter
{
    /// <exception cref="FormatException">A quote is left open or the line ends with a backslash</exception>
    public static IReadOnlyList<string> Split(string commandLine)
    {
        var arguments = new List<string>();
        var current = new StringBuilder();
        var inArgument = false;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            switch (c)
            {
                case ' ' or '\t' or '\n' or '\r':
                    if (inArgument)
                    {
                        arguments.Add(current.ToString());
                        current.Clear();
                        inArgument = false;
                    }
                    break;

                case '\'':
                    inArgument = true;
                    var close = commandLine.IndexOf('\'', i + 1);
                    if (close < 0)
                    {
                        throw new FormatException("Unterminated single quote");
                    }
                    current.Append(commandLine, i + 1, close - i - 1);
                    i = close;
                    break;

                case '"':
                    inArgument = true;
                    for (i++; ; i++)
                    {
                        if (i >= commandLine.Length)
                        {
                            throw new FormatException("Unterminated double quote");
                        }
                        if (commandLine[i] == '"')
                        {
                            break;
                        }
                        if (commandLine[i] == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\')
                        {
                            i++;
                        }
                        current.Append(commandLine[i]);
                    }
                    break;

                case '\\':
                    if (i + 1 >= commandLine.Length)
                    {
                        throw new FormatException("Trailing backslash");
                    }
                    inArgument = true;
                    current.Append(commandLine[++i]);
                    break;

                default:
                    inArgument = true;
                    current.Append(c);
                    break;
            }
        }

        if (inArgument)
        {
            arguments.Add(current.ToString());
        }
        return arguments;
    }
}
