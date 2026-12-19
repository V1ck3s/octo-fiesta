using octo_fiesta.Models.Domain;

namespace octo_fiesta.Services.Common;

/// <summary>Format-specific identifiers, artist lists and provider advisory tags.</summary>
internal static class NativeMetadataTags
{
    private const string ITunes = "com.apple.iTunes";

    internal static void Write(TagLib.File file, Song song)
    {
        // Players read every artist from ARTISTS, ARTIST stays a single readable name.
        var artists = song.Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        var severalArtists = artists.Length > 1;
        if (file is TagLib.Flac.File && file.GetTag(TagLib.TagTypes.Xiph, true) is TagLib.Ogg.XiphComment vorbis)
        {
            if (!string.IsNullOrWhiteSpace(song.Barcode)) vorbis.SetField("BARCODE", song.Barcode);
            if (!string.IsNullOrWhiteSpace(song.Label)) vorbis.SetField("LABEL", song.Label);
            if (severalArtists)
            {
                vorbis.SetField("ARTIST", string.Join(", ", artists));
                vorbis.SetField("ARTISTS", artists);
            }
            // iTunes advisory: 1 = explicit, 0 = none, 2 = clean edit. A false flag only says the
            // track is not explicit, not that it is an edited version, so 2 is never written.
            // Unknown writes nothing.
            if (song.IsExplicit.HasValue)
                vorbis.SetField("ITUNESADVISORY", song.IsExplicit.Value ? "1" : "0");
        }
        if (file is TagLib.Mpeg.AudioFile && file.GetTag(TagLib.TagTypes.Id3v2, true) is TagLib.Id3v2.Tag id3)
        {
            if (!string.IsNullOrWhiteSpace(song.Barcode))
                TagLib.Id3v2.UserTextInformationFrame.Get(id3, "BARCODE", true).Text = new[] { song.Barcode };
            if (!string.IsNullOrWhiteSpace(song.Label))
                TagLib.Id3v2.TextInformationFrame.Get(id3, "TPUB", true).Text = new[] { song.Label };
            if (severalArtists)
            {
                TagLib.Id3v2.TextInformationFrame.Get(id3, "TPE1", true).Text = new[] { string.Join(", ", artists) };
                TagLib.Id3v2.UserTextInformationFrame.Get(id3, "ARTISTS", true).Text = artists;
            }
            // The user text frame MusicBrainz Picard writes the iTunes advisory in
            if (song.IsExplicit.HasValue)
                TagLib.Id3v2.UserTextInformationFrame.Get(id3, "ITUNESADVISORY", true).Text = new[] { song.IsExplicit.Value ? "1" : "0" };
        }
        if (file is TagLib.Mpeg4.File && file.GetTag(TagLib.TagTypes.Apple, true) is TagLib.Mpeg4.AppleTag apple)
        {
            // The same freeform names MusicBrainz Picard writes, which Navidrome reads
            if (!string.IsNullOrWhiteSpace(song.Barcode)) apple.SetDashBox(ITunes, "BARCODE", song.Barcode);
            if (!string.IsNullOrWhiteSpace(song.Label)) apple.SetDashBox(ITunes, "LABEL", song.Label);
            if (severalArtists)
            {
                apple.Performers = new[] { string.Join(", ", artists) };
                apple.SetDashBoxes(ITunes, "ARTISTS", artists);
            }
            // iTunes advisory as one signed byte, with the same values as ITUNESADVISORY
            if (song.IsExplicit.HasValue)
                apple.SetData("rtng", new TagLib.ByteVector((byte)(song.IsExplicit.Value ? 1 : 0)),
                    (uint)TagLib.Mpeg4.AppleDataBox.FlagType.ForTempo);
        }
    }
}
