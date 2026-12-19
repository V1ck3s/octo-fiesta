namespace octo_fiesta.Models.Domain;

/// <summary>
/// Represents an artist
/// </summary>
public class Artist
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public int? AlbumCount { get; set; }
    public bool IsLocal { get; set; }

    /// <summary>
    /// When the user starred the library artist of the same name, as the Subsonic server reports it
    /// </summary>
    public string? Starred { get; set; }
    public string? ExternalProvider { get; set; }
    public string? ExternalId { get; set; }
}
