namespace octo_fiesta.Models.Bridge;

// The objects of the Bridge API (docs/bridge-provider.md), read with System.Text.Json's web defaults
// (camelCase). Ids are the bridge's own opaque strings, durations whole seconds, covers image URLs.

/// <summary>What <c>GET /</c> answers: the bridge's name, the API version and the format of its audio.</summary>
public class BridgeAbout
{
    public string? Name { get; set; }
    public string? Version { get; set; }
    public BridgeAudio? Audio { get; set; }
}

/// <summary>The format <c>/songs/{id}/audio</c> answers with, announced to clients before a download.</summary>
public class BridgeAudio
{
    /// <summary>audio/mp4 (AAC), audio/mpeg (MP3) or audio/flac</summary>
    public string? ContentType { get; set; }

    /// <summary>In kbps</summary>
    public int? BitRate { get; set; }
}

public class BridgeSearch
{
    public List<BridgeSong>? Songs { get; set; }
    public List<BridgeAlbum>? Albums { get; set; }
    public List<BridgeArtist>? Artists { get; set; }
    public List<BridgePlaylist>? Playlists { get; set; }
}

public class BridgeArtistRef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public class BridgeAlbumRef
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
}

public class BridgeSong
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<BridgeArtistRef>? Artists { get; set; }
    public BridgeAlbumRef? Album { get; set; }
    public int? Track { get; set; }
    public int? Disc { get; set; }
    public int? Duration { get; set; }
    public int? Year { get; set; }
    public string? Cover { get; set; }
    public string? Isrc { get; set; }
    public bool? Explicit { get; set; }
}

public class BridgeAlbum
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<BridgeArtistRef>? Artists { get; set; }
    public int? Year { get; set; }
    public string? Cover { get; set; }
    public int? SongCount { get; set; }

    /// <summary>album, single, ep or compilation</summary>
    public string? Type { get; set; }

    public List<BridgeSong>? Songs { get; set; }
}

public class BridgeArtist
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Picture { get; set; }
    public List<BridgeAlbum>? Albums { get; set; }
}

public class BridgePlaylist
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Owner { get; set; }
    public string? Cover { get; set; }
    public int? SongCount { get; set; }
    public List<BridgeSong>? Songs { get; set; }
}
