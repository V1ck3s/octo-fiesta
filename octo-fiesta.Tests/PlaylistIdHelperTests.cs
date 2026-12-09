using octo_fiesta.Services.Common;
using Xunit;

namespace octo_fiesta.Tests;

public class PlaylistIdHelperTests
{
    #region IsExternalPlaylist Tests

    [Fact]
    public void IsExternalPlaylist_WithValidPlaylistId_ReturnsTrue()
    {
        // Arrange
        var id = "pl-deezer-123456";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithValidQobuzPlaylistId_ReturnsTrue()
    {
        // Arrange
        var id = "pl-qobuz-789012";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithUpperCasePrefix_ReturnsTrue()
    {
        // Arrange
        var id = "PL-deezer-123456";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithRegularAlbumId_ReturnsFalse()
    {
        // Arrange
        var id = "ext-deezer-album-123456";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithNullId_ReturnsFalse()
    {
        // Arrange
        string? id = null;

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithEmptyString_ReturnsFalse()
    {
        // Arrange
        var id = "";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithRandomString_ReturnsFalse()
    {
        // Arrange
        var id = "random-string-123";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithNavidromePlaylistId_ReturnsFalse()
    {
        // Arrange - Navidrome playlist IDs start with "pl-" but have a different format
        var id = "pl-vpF9RQkDvQJicUQFTYlOJS_697738a2";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsExternalPlaylist_WithSquidWTFPlaylistId_ReturnsTrue()
    {
        var id = "pl-squidwtf-12345678";

        // Act
        var result = PlaylistIdHelper.IsExternalPlaylist(id);

        // Assert
        Assert.True(result);
    }

    #endregion

    #region ParsePlaylistId Tests

    [Fact]
    public void ParsePlaylistId_WithValidDeezerPlaylistId_ReturnsProviderAndExternalId()
    {
        // Arrange
        var id = "pl-deezer-123456";

        // Act
        var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);

        // Assert
        Assert.Equal("deezer", provider);
        Assert.Equal("123456", externalId);
    }

    [Fact]
    public void ParsePlaylistId_WithValidQobuzPlaylistId_ReturnsProviderAndExternalId()
    {
        // Arrange
        var id = "pl-qobuz-789012";

        // Act
        var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);

        // Assert
        Assert.Equal("qobuz", provider);
        Assert.Equal("789012", externalId);
    }

    [Fact]
    public void ParsePlaylistId_WithExternalIdContainingDashes_ParsesCorrectly()
    {
        // Arrange
        var id = "pl-deezer-abc-def-123";

        // Act
        var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);

        // Assert
        Assert.Equal("deezer", provider);
        Assert.Equal("abc-def-123", externalId);
    }

    [Fact]
    public void ParsePlaylistId_WithInvalidFormatNoProvider_ThrowsArgumentException()
    {
        // Arrange
        var id = "pl-123456";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id));
        Assert.Contains("Invalid playlist ID format", exception.Message);
    }

    [Fact]
    public void ParsePlaylistId_WithNonPlaylistId_ThrowsArgumentException()
    {
        // Arrange
        var id = "ext-deezer-album-123456";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id));
        Assert.Contains("Invalid playlist ID format", exception.Message);
    }

    [Fact]
    public void ParsePlaylistId_WithNullId_ThrowsArgumentException()
    {
        // Arrange
        string? id = null;

        // Act & Assert
        Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id!));
    }

    [Fact]
    public void ParsePlaylistId_WithEmptyString_ThrowsArgumentException()
    {
        // Arrange
        var id = "";

        // Act & Assert
        Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id));
    }

    [Fact]
    public void ParsePlaylistId_WithOnlyPrefix_ThrowsArgumentException()
    {
        // Arrange
        var id = "pl-";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id));
        Assert.Contains("Invalid playlist ID format", exception.Message);
    }

    #endregion

    #region CreatePlaylistId Tests

    [Fact]
    public void CreatePlaylistId_WithValidDeezerProviderAndId_ReturnsCorrectFormat()
    {
        // Arrange
        var provider = "deezer";
        var externalId = "123456";

        // Act
        var result = PlaylistIdHelper.CreatePlaylistId(provider, externalId);

        // Assert
        Assert.Equal("ext-deezer-playlist-123456", result);
    }

    [Fact]
    public void CreatePlaylistId_WithValidQobuzProviderAndId_ReturnsCorrectFormat()
    {
        // Arrange
        var provider = "qobuz";
        var externalId = "789012";

        // Act
        var result = PlaylistIdHelper.CreatePlaylistId(provider, externalId);

        // Assert
        Assert.Equal("ext-qobuz-playlist-789012", result);
    }

    [Fact]
    public void CreatePlaylistId_WithUpperCaseProvider_ConvertsToLowerCase()
    {
        // Arrange
        var provider = "DEEZER";
        var externalId = "123456";

        // Act
        var result = PlaylistIdHelper.CreatePlaylistId(provider, externalId);

        // Assert
        Assert.Equal("ext-deezer-playlist-123456", result);
    }

    [Fact]
    public void CreatePlaylistId_WithMixedCaseProvider_ConvertsToLowerCase()
    {
        // Arrange
        var provider = "DeEzEr";
        var externalId = "123456";

        // Act
        var result = PlaylistIdHelper.CreatePlaylistId(provider, externalId);

        // Assert
        Assert.Equal("ext-deezer-playlist-123456", result);
    }

    [Fact]
    public void CreatePlaylistId_WithExternalIdContainingDashes_PreservesDashes()
    {
        // Arrange
        var provider = "deezer";
        var externalId = "abc-def-123";

        // Act
        var result = PlaylistIdHelper.CreatePlaylistId(provider, externalId);

        // Assert
        Assert.Equal("ext-deezer-playlist-abc-def-123", result);
    }

    [Fact]
    public void CreatePlaylistId_WithNullProvider_ThrowsArgumentException()
    {
        // Arrange
        string? provider = null;
        var externalId = "123456";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.CreatePlaylistId(provider!, externalId));
        Assert.Contains("Provider cannot be null or empty", exception.Message);
    }

    [Fact]
    public void CreatePlaylistId_WithEmptyProvider_ThrowsArgumentException()
    {
        // Arrange
        var provider = "";
        var externalId = "123456";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.CreatePlaylistId(provider, externalId));
        Assert.Contains("Provider cannot be null or empty", exception.Message);
    }

    [Fact]
    public void CreatePlaylistId_WithNullExternalId_ThrowsArgumentException()
    {
        // Arrange
        var provider = "deezer";
        string? externalId = null;

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.CreatePlaylistId(provider, externalId!));
        Assert.Contains("External ID cannot be null or empty", exception.Message);
    }

    [Fact]
    public void CreatePlaylistId_WithEmptyExternalId_ThrowsArgumentException()
    {
        // Arrange
        var provider = "deezer";
        var externalId = "";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.CreatePlaylistId(provider, externalId));
        Assert.Contains("External ID cannot be null or empty", exception.Message);
    }

    #endregion

    #region Round-Trip Tests

    [Fact]
    public void RoundTrip_CreateAndParse_ReturnsOriginalValues()
    {
        // Arrange
        var originalProvider = "deezer";
        var originalExternalId = "123456";

        // Act
        var playlistId = PlaylistIdHelper.CreatePlaylistId(originalProvider, originalExternalId);
        var (parsedProvider, parsedExternalId) = PlaylistIdHelper.ParsePlaylistId(playlistId);

        // Assert
        Assert.Equal(originalProvider, parsedProvider);
        Assert.Equal(originalExternalId, parsedExternalId);
    }

    [Fact]
    public void RoundTrip_CreateWithUpperCaseAndParse_ReturnsLowerCaseProvider()
    {
        // Arrange
        var originalProvider = "QOBUZ";
        var originalExternalId = "789012";

        // Act
        var playlistId = PlaylistIdHelper.CreatePlaylistId(originalProvider, originalExternalId);
        var (parsedProvider, parsedExternalId) = PlaylistIdHelper.ParsePlaylistId(playlistId);

        // Assert
        Assert.Equal("qobuz", parsedProvider); // Converted to lowercase
        Assert.Equal(originalExternalId, parsedExternalId);
    }

    [Fact]
    public void RoundTrip_WithComplexExternalId_PreservesValue()
    {
        // Arrange
        var originalProvider = "deezer";
        var originalExternalId = "abc-123-def-456";

        // Act
        var playlistId = PlaylistIdHelper.CreatePlaylistId(originalProvider, originalExternalId);
        var (parsedProvider, parsedExternalId) = PlaylistIdHelper.ParsePlaylistId(playlistId);

        // Assert
        Assert.Equal(originalProvider, parsedProvider);
        Assert.Equal(originalExternalId, parsedExternalId);
    }

    #endregion

    #region Current ("ext-") format

    [Theory]
    [InlineData("ext-deezer-playlist-8454338222", "deezer", "8454338222")]
    [InlineData("ext-qobuz-playlist-1578664", "qobuz", "1578664")]
    [InlineData("ext-tidal-playlist-0dfc3b10-fbdb-4419-bf54-11b90051fa6c", "tidal", "0dfc3b10-fbdb-4419-bf54-11b90051fa6c")]
    [InlineData("EXT-Deezer-Playlist-42", "deezer", "42")]
    public void ParsePlaylistId_WithExtFormat_ReturnsProviderAndExternalId(string id, string expectedProvider, string expectedExternalId)
    {
        Assert.True(PlaylistIdHelper.IsExternalPlaylist(id));

        var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);

        Assert.Equal(expectedProvider, provider);
        Assert.Equal(expectedExternalId, externalId);
    }

    [Theory]
    [InlineData("ext-deezer-album-123456")]
    [InlineData("ext-deezer-song-123456")]
    [InlineData("ext-deezer-playlist-")]
    [InlineData("ext-spotify-playlist-123")]
    public void IsExternalPlaylist_WithNonPlaylistExtId_ReturnsFalse(string id)
    {
        Assert.False(PlaylistIdHelper.IsExternalPlaylist(id));
    }

    [Fact]
    public void CreatePlaylistId_RoundTripsThroughParse()
    {
        var id = PlaylistIdHelper.CreatePlaylistId("deezer", "8454338222");

        Assert.StartsWith("ext-", id);
        Assert.Equal(("deezer", "8454338222"), PlaylistIdHelper.ParsePlaylistId(id));
    }

    #endregion
}
