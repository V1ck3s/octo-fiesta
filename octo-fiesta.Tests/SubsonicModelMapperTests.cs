using Microsoft.Extensions.Logging;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Subsonic;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace octo_fiesta.Tests;

public class SubsonicModelMapperTests
{
    private readonly SubsonicModelMapper _mapper;
    private readonly Mock<ILogger<SubsonicModelMapper>> _mockLogger;
    private readonly SubsonicResponseBuilder _responseBuilder;

    public SubsonicModelMapperTests()
    {
        _responseBuilder = new SubsonicResponseBuilder();
        _mockLogger = new Mock<ILogger<SubsonicModelMapper>>();
        _mapper = new SubsonicModelMapper(_responseBuilder, _mockLogger.Object);
    }

    [Fact]
    public void ParseSearchResponse_JsonWithSongs_ParsesCorrectly()
    {
        // Arrange
        var jsonResponse = @"{
            ""subsonic-response"": {
                ""status"": ""ok"",
                ""version"": ""1.16.1"",
                ""searchResult3"": {
                    ""song"": [
                        {
                            ""id"": ""song1"",
                            ""title"": ""Test Song"",
                            ""artist"": ""Test Artist"",
                            ""album"": ""Test Album""
                        }
                    ]
                }
            }
        }";
        var responseBody = Encoding.UTF8.GetBytes(jsonResponse);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/json");

        // Assert
        Assert.Single(songs);
        Assert.Empty(albums);
        Assert.Empty(artists);
    }

    [Fact]
    public void ParseSearchResponse_XmlWithSongs_ParsesCorrectly()
    {
        // Arrange
        var xmlResponse = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<subsonic-response xmlns=""http://subsonic.org/restapi"" status=""ok"" version=""1.16.1"">
    <searchResult3>
        <song id=""song1"" title=""Test Song"" artist=""Test Artist"" album=""Test Album"" />
    </searchResult3>
</subsonic-response>";
        var responseBody = Encoding.UTF8.GetBytes(xmlResponse);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/xml");

        // Assert
        Assert.Single(songs);
        Assert.Empty(albums);
        Assert.Empty(artists);
    }

    [Fact]
    public void ParseSearchResponse_JsonWithAllTypes_ParsesAllCorrectly()
    {
        // Arrange
        var jsonResponse = @"{
            ""subsonic-response"": {
                ""status"": ""ok"",
                ""version"": ""1.16.1"",
                ""searchResult3"": {
                    ""song"": [
                        {""id"": ""song1"", ""title"": ""Song 1""}
                    ],
                    ""album"": [
                        {""id"": ""album1"", ""name"": ""Album 1""}
                    ],
                    ""artist"": [
                        {""id"": ""artist1"", ""name"": ""Artist 1""}
                    ]
                }
            }
        }";
        var responseBody = Encoding.UTF8.GetBytes(jsonResponse);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/json");

        // Assert
        Assert.Single(songs);
        Assert.Single(albums);
        Assert.Single(artists);
    }

    [Fact]
    public void ParseSearchResponse_XmlWithAllTypes_ParsesAllCorrectly()
    {
        // Arrange
        var xmlResponse = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<subsonic-response xmlns=""http://subsonic.org/restapi"" status=""ok"" version=""1.16.1"">
    <searchResult3>
        <song id=""song1"" title=""Song 1"" />
        <album id=""album1"" name=""Album 1"" />
        <artist id=""artist1"" name=""Artist 1"" />
    </searchResult3>
</subsonic-response>";
        var responseBody = Encoding.UTF8.GetBytes(xmlResponse);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/xml");

        // Assert
        Assert.Single(songs);
        Assert.Single(albums);
        Assert.Single(artists);
    }

    [Fact]
    public void ParseSearchResponse_InvalidJson_ReturnsEmpty()
    {
        // Arrange
        var invalidJson = "{invalid json}";
        var responseBody = Encoding.UTF8.GetBytes(invalidJson);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/json");

        // Assert
        Assert.Empty(songs);
        Assert.Empty(albums);
        Assert.Empty(artists);
    }

    [Fact]
    public void ParseSearchResponse_EmptySearchResult_ReturnsEmpty()
    {
        // Arrange
        var jsonResponse = @"{
            ""subsonic-response"": {
                ""status"": ""ok"",
                ""version"": ""1.16.1"",
                ""searchResult3"": {}
            }
        }";
        var responseBody = Encoding.UTF8.GetBytes(jsonResponse);

        // Act
        var (songs, albums, artists) = _mapper.ParseSearchResponse(responseBody, "application/json");

        // Assert
        Assert.Empty(songs);
        Assert.Empty(albums);
        Assert.Empty(artists);
    }

    [Fact]
    public void MergeSearchResults_Json_MergesSongsCorrectly()
    {
        // Arrange
        var localSongs = new List<object>
        {
            new Dictionary<string, object> { ["id"] = "local1", ["title"] = "Local Song" }
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>
            {
                new Song {Title = "External Song" }
            },
            Albums = new List<Album>(),
            Artists = new List<Artist>()
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            localSongs, new List<object>(), new List<object>(), externalResult, new List<ExternalPlaylist>(), true);

        // Assert
        Assert.Equal(2, mergedSongs.Count);
    }

    [Fact]
    public void MergeSearchResults_Json_DropsExternalSongAlreadyInLibrary()
    {
        var localSongs = new List<object>
        {
            new Dictionary<string, object> { ["id"] = "navidrome-real-id", ["title"] = "Keine Angst", ["artist"] = "Danger Dan" }
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>
            {
                new Song { Title = "Keine Angst", Artist = "Danger Dan", ExternalProvider = "squidwtf", ExternalId = "4024016711" }
            },
            Albums = new List<Album>(),
            Artists = new List<Artist>()
        };

        var (mergedSongs, _, _) = _mapper.MergeSearchResults(
            localSongs, new List<object>(), new List<object>(), externalResult, new List<ExternalPlaylist>(), true);

        Assert.Single(mergedSongs);
        var only = Assert.IsType<Dictionary<string, object>>(mergedSongs[0]);
        Assert.Equal("navidrome-real-id", only["id"]);
    }

    [Fact]
    public void MergeSearchResults_Json_ShowsOneVersionOfAnAlbum()
    {
        var localAlbums = new List<object>
        {
            new Dictionary<string, object> { ["id"] = "navidrome-album", ["name"] = "Homework", ["artist"] = "Daft Punk", ["songCount"] = 16 },
            new Dictionary<string, object> { ["id"] = "navidrome-partial", ["name"] = "MG Ultra", ["artist"] = "Machine Girl", ["songCount"] = 4 }
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>
            {
                new Album { Id = "ext-deezer-album-301775", Title = "homework", Artist = "Daft Punk", SongCount = 16 },
                new Album { Id = "ext-deezer-album-294609352", Title = "Homework (25th Anniversary Edition)", Artist = "Daft Punk", SongCount = 31 },
                new Album { Id = "ext-deezer-album-622821311", Title = "MG Ultra", Artist = "Machine Girl", SongCount = 13 }
            },
            Artists = new List<Artist>()
        };

        var (_, mergedAlbums, _) = _mapper.MergeSearchResults(
            new List<object>(), localAlbums, new List<object>(), externalResult, new List<ExternalPlaylist>(), true);

        // complete local Homework hides its twin; partial local MG Ultra is replaced by the full one
        var ids = mergedAlbums.Cast<Dictionary<string, object>>().Select(a => a["id"]).ToList();
        Assert.Equal(new object[] { "navidrome-album", "ext-deezer-album-294609352", "ext-deezer-album-622821311" }, ids);
    }

    [Fact]
    public void MergeSearchResults_Xml_DropsExternalAlbumAlreadyInLibrary()
    {
        var localAlbums = new List<object>
        {
            new XElement("album", new XAttribute("id", "navidrome-album"), new XAttribute("name", "Homework"), new XAttribute("artist", "Daft Punk"), new XAttribute("songCount", "16")),
            new XElement("album", new XAttribute("id", "navidrome-discovery"), new XAttribute("name", "Discovery"), new XAttribute("artist", "Daft Punk"), new XAttribute("songCount", "14"))
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>
            {
                new Album { Id = "ext-deezer-album-301775", Title = "Homework", Artist = "Daft Punk", SongCount = 16 },
                new Album { Id = "ext-deezer-album-1", Title = "Homework", Artist = "Someone Else", SongCount = 6 },
                new Album { Id = "ext-deezer-album-2", Title = "Discovery", Artist = "Daft Punk", SongCount = 0 } // 0 = unknown: kept
            },
            Artists = new List<Artist>()
        };

        var (_, mergedAlbums, _) = _mapper.MergeSearchResults(
            new List<object>(), localAlbums, new List<object>(), externalResult, new List<ExternalPlaylist>(), false);

        Assert.Equal(4, mergedAlbums.Count); // 2 local + other artist + twin of unknown size
    }

    [Fact]
    public void MergeSearchResults_Json_KeepsOneOfDuplicateExternalAlbums()
    {
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>
            {
                new Album { Id = "ext-deezer-album-1", Title = "Piss In The Wind", Artist = "Joji", SongCount = 0 },
                new Album { Id = "ext-deezer-album-2", Title = "Nectar", Artist = "Joji", SongCount = 18 },
                new Album { Id = "ext-deezer-album-3", Title = "Piss In The Wind", Artist = "Joji", SongCount = 22 },
                new Album { Id = "ext-deezer-album-4", Title = "Nectar", Artist = "Joji", SongCount = 18 }
            },
            Artists = new List<Artist>()
        };

        var (_, mergedAlbums, _) = _mapper.MergeSearchResults(
            new List<object>(), new List<object>(), new List<object>(), externalResult, new List<ExternalPlaylist>(), true);

        var ids = mergedAlbums.Cast<Dictionary<string, object>>().Select(a => a["id"]).ToList();
        Assert.Equal(new object[] { "ext-deezer-album-2", "ext-deezer-album-3" }, ids);
    }

    [Fact]
    public void MergeSearchResults_Xml_PartialLocalAlbumReplacedByFullerExternal()
    {
        var localAlbums = new List<object>
        {
            new XElement("album", new XAttribute("id", "navidrome-partial"), new XAttribute("name", "MG Ultra"), new XAttribute("artist", "Machine Girl"), new XAttribute("songCount", "4"))
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album> { new Album { Id = "ext-deezer-album-622821311", Title = "MG Ultra", Artist = "Machine Girl", SongCount = 13 } },
            Artists = new List<Artist>()
        };

        var (_, mergedAlbums, _) = _mapper.MergeSearchResults(
            new List<object>(), localAlbums, new List<object>(), externalResult, new List<ExternalPlaylist>(), false);

        var only = Assert.IsType<XElement>(Assert.Single(mergedAlbums));
        Assert.Equal("ext-deezer-album-622821311", only.Attribute("id")?.Value);
    }

    [Fact]
    public void MergeSearchResults_Json_CaseInsensitiveDeduplication()
    {
        // Arrange
        var localArtists = new List<object>
        {
            new Dictionary<string, object> { ["id"] = "local1", ["name"] = "Test Artist" }
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>(),
            Artists = new List<Artist>
            {
                new Artist { Id = "ext1", Name = "test artist" } // Different case - should still be filtered
            }
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            new List<object>(), new List<object>(), localArtists, externalResult, new List<ExternalPlaylist>(), true);

        // Assert
        Assert.Single(mergedArtists); // Only the local artist
    }

    [Fact]
    public void MergeSearchResults_Xml_MergesSongsCorrectly()
    {
        // Arrange
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        var localSongs = new List<object>
        {
            new XElement("song", new XAttribute("id", "local1"), new XAttribute("title", "Local Song"))
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>
            {
                new Song {Title = "External Song" }
            },
            Albums = new List<Album>(),
            Artists = new List<Artist>()
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            localSongs, new List<object>(), new List<object>(), externalResult, new List<ExternalPlaylist>(), false);

        // Assert
        Assert.Equal(2, mergedSongs.Count);
    }

    [Fact]
    public void MergeSearchResults_Xml_DeduplicatesArtists()
    {
        // Arrange
        var localArtists = new List<object>
        {
            new XElement("artist", new XAttribute("id", "local1"), new XAttribute("name", "Test Artist"))
        };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>(),
            Artists = new List<Artist>
            {
                new Artist { Id = "ext1", Name = "Test Artist" }, // Same name - should be filtered
                new Artist { Id = "ext2", Name = "Different Artist" } // Different name - should be included
            }
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            new List<object>(), new List<object>(), localArtists, externalResult, new List<ExternalPlaylist>(), false);

        // Assert
        Assert.Equal(2, mergedArtists.Count); // 1 local + 1 external (duplicate filtered)
    }

    [Fact]
    public void MergeSearchResults_EmptyLocalResults_ReturnsOnlyExternal()
    {
        // Arrange
        var externalResult = new SearchResult
        {
            Songs = new List<Song> { new Song { Title = "ext1" } },
            Albums = new List<Album> { new Album { Id = "ext2" } },
            Artists = new List<Artist> { new Artist { Id = "ext3", Name = "Artist" } }
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            new List<object>(), new List<object>(), new List<object>(), externalResult, new List<ExternalPlaylist>(), true);

        // Assert
        Assert.Single(mergedSongs);
        Assert.Single(mergedAlbums);
        Assert.Single(mergedArtists);
    }

    [Fact]
    public void MergeSearchResults_EmptyExternalResults_ReturnsOnlyLocal()
    {
        // Arrange
        var localSongs = new List<object> { new Dictionary<string, object> { ["id"] = "local1" } };
        var localAlbums = new List<object> { new Dictionary<string, object> { ["id"] = "local2" } };
        var localArtists = new List<object> { new Dictionary<string, object> { ["id"] = "local3", ["name"] = "Local" } };
        var externalResult = new SearchResult
        {
            Songs = new List<Song>(),
            Albums = new List<Album>(),
            Artists = new List<Artist>()
        };

        // Act
        var (mergedSongs, mergedAlbums, mergedArtists) = _mapper.MergeSearchResults(
            localSongs, localAlbums, localArtists, externalResult, new List<ExternalPlaylist>(), true);

        // Assert
        Assert.Single(mergedSongs);
        Assert.Single(mergedAlbums);
        Assert.Single(mergedArtists);
    }
}
