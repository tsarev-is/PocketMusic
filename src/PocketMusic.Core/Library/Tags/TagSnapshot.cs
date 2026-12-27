using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// A cover image found in a file or its folder, identified by the SHA-256 of its bytes.
/// </summary>
/// <param name="Sha256">
/// SHA-256 of the image bytes, lower-case hex.
/// </param>
/// <param name="Mime">
/// MIME type.
/// </param>
/// <param name="Width">
/// Width in pixels.
/// </param>
/// <param name="Height">
/// Height in pixels.
/// </param>
public sealed record ArtworkFacts(string Sha256, string Mime, int? Width, int? Height);

/// <summary>
/// One of the artists a joint credit names.
/// </summary>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Mbid">
/// The MusicBrainz ID of this very artist.
/// </param>
public sealed record CreditedArtist(string Name, string? Mbid = null);

/// <summary>
/// Tags and technical data read from one file. Text is already decoded (cp1251 rule applied), not normalised.
/// </summary>
public sealed record TagSnapshot
{
    /// <summary>
    /// The artists behind a joint credit, when the tags or the source name them separately; empty otherwise. <see cref="Artists"/> keeps
    /// the credit as it is written.
    /// </summary>
    public IReadOnlyList<CreditedArtist> CreditedArtists { get; init; } = [];

    /// <summary>
    /// The artists behind the joint credit of the album, as <see cref="CreditedArtists"/>.
    /// </summary>
    public IReadOnlyList<CreditedArtist> CreditedAlbumArtists { get; init; } = [];

    /// <summary>
    /// A file whose tags are absent or unreadable.
    /// </summary>
    public static TagSnapshot Empty { get; } = new();

    /// <summary>
    /// Track title.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Comment stored in the audio tags.
    /// </summary>
    public string? Comment { get; init; }

    /// <summary>
    /// Track artists, one entry per value of the artist field.
    /// </summary>
    public IReadOnlyList<string> Artists { get; init; } = [];

    /// <summary>
    /// Album title.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// Record label named in the file.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>
    /// Album artist.
    /// </summary>
    public string? AlbumArtist { get; init; }

    /// <summary>
    /// Track number.
    /// </summary>
    public int? TrackNumber { get; init; }

    /// <summary>
    /// Disc number.
    /// </summary>
    public int? DiscNumber { get; init; }

    /// <summary>
    /// Number of discs.
    /// </summary>
    public int? DiscTotal { get; init; }

    /// <summary>
    /// Number of tracks on the disc, if the tag has it. The library does not keep it, so the digest leaves it out.
    /// </summary>
    public int? TrackTotal { get; init; }

    /// <summary>
    /// Release date: <c>yyyy</c> or <c>yyyy-MM-dd</c>.
    /// </summary>
    public string? Date { get; init; }

    /// <summary>
    /// Release year.
    /// </summary>
    public int? Year { get; init; }

    /// <summary>
    /// Genres.
    /// </summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary>
    /// Compilation flag (<c>TCMP</c>, <c>cpil</c>, <c>COMPILATION=1</c>).
    /// </summary>
    public bool IsCompilation { get; init; }

    /// <summary>
    /// MusicBrainz recording MBID.
    /// </summary>
    public string? RecordingMbid { get; init; }

    /// <summary>
    /// MusicBrainz release MBID.
    /// </summary>
    public string? ReleaseMbid { get; init; }

    /// <summary>
    /// MusicBrainz release group MBID.
    /// </summary>
    public string? ReleaseGroupMbid { get; init; }

    /// <summary>
    /// Primary release type supplied by the MusicBrainz album type tag.
    /// </summary>
    public string? ReleaseType { get; init; }

    /// <summary>
    /// MusicBrainz MBID of the track artist.
    /// </summary>
    public string? ArtistMbid { get; init; }

    /// <summary>
    /// MusicBrainz MBID of the album artist.
    /// </summary>
    public string? AlbumArtistMbid { get; init; }

    /// <summary>
    /// The identifiers of the track artists as they stand in one field of the file.
    /// </summary>
    [JsonInclude]
    internal string? ArtistMbidField { get; init; }

    /// <summary>
    /// The identifiers of the album artists as they stand in one field of the file.
    /// </summary>
    [JsonInclude]
    internal string? AlbumArtistMbidField { get; init; }

    /// <summary>
    /// ISRC.
    /// </summary>
    public string? Isrc { get; init; }

    /// <summary>
    /// ReplayGain track gain in dB (for Opus converted from R128).
    /// </summary>
    public double? RgTrackGain { get; init; }

    /// <summary>
    /// ReplayGain track peak (linear).
    /// </summary>
    public double? RgTrackPeak { get; init; }

    /// <summary>
    /// ReplayGain album gain in dB.
    /// </summary>
    public double? RgAlbumGain { get; init; }

    /// <summary>
    /// ReplayGain album peak (linear).
    /// </summary>
    public double? RgAlbumPeak { get; init; }

    /// <summary>
    /// Duration in milliseconds.
    /// </summary>
    public long? DurationMs { get; init; }

    /// <summary>
    /// Bitrate in kbit/s.
    /// </summary>
    public int? Bitrate { get; init; }

    /// <summary>
    /// Sample rate in Hz.
    /// </summary>
    public int? SampleRate { get; init; }

    /// <summary>
    /// Bit depth of lossless audio.
    /// </summary>
    public int? BitDepth { get; init; }

    /// <summary>
    /// Number of channels.
    /// </summary>
    public int? Channels { get; init; }

    /// <summary>
    /// The embedded cover chosen for the file: the front cover, otherwise the first picture.
    /// </summary>
    public ArtworkFacts? Artwork { get; init; }

    /// <summary>
    /// The public source edition key used to group published tracks in the collection.
    /// </summary>
    public string? SourceEdition { get; init; }
    /// <summary>
    /// The earlier source key that identifies the same edition in an existing collection.
    /// </summary>
    public string? PreviousSourceEdition { get; init; }

    /// <summary>
    /// Diagnostic code when the tags could not be read (<see cref="LibraryCodes.TagsUnreadable"/>).
    /// </summary>
    public string? ProblemCode { get; init; }

    /// <summary>
    /// Whether the tags did not read because reading the file failed (an I/O error), not because the tags are damaged: a later read
    /// may succeed.
    /// </summary>
    public bool ReadInterrupted { get; init; }

    /// <summary>
    /// Gets the lyrics embedded in the tags (synchronized or plain), or <see langword="null"/> without them. They are stored for
    /// the recording when the file is indexed, so a track has its embedded lyrics the moment its import ends.
    /// </summary>
    public Lyrics.LyricsText? Lyrics { get; init; }

    /// <summary>
    /// Whether single-byte fields of the tags held cp1251 text that the reader decoded («Теги в старой кодировке»): the file still has it.
    /// </summary>
    public bool LegacyEncoding { get; init; }

    /// <summary>
    /// Gets whether the lyrics fields were looked at: only then the absence of <see cref="Lyrics"/> means the file has none.
    /// </summary>
    public bool LyricsRead { get; init; }

    /// <summary>
    /// SHA-256 of the tag fields (technical data and lyrics excluded): equal digests mean the same tags.
    /// </summary>
    /// <returns>
    /// Lower-case hex digest.
    /// </returns>
    public string Digest()
    {
        var builder = new StringBuilder();
        void Add(object? value)
        {
            builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append('\u001f');
        }

        Add(Title);
        Add(string.Join('\u001e', Artists));
        Add(Album);
        Add(AlbumArtist);
        Add(TrackNumber);
        Add(DiscNumber);
        Add(DiscTotal);
        Add(Date);
        Add(string.Join('\u001e', Genres));
        Add(IsCompilation);
        Add(RecordingMbid);
        Add(ReleaseMbid);
        Add(ReleaseGroupMbid);
        Add(ArtistMbid);
        Add(AlbumArtistMbid);
        Add(Isrc);
        Add(RgTrackGain);
        Add(RgTrackPeak);
        Add(RgAlbumGain);
        Add(RgAlbumPeak);
        Add(Artwork?.Sha256);
        if (Label != null) { Add(nameof(Label)); Add(Label); }
        if (ReleaseType != null) { Add(nameof(ReleaseType)); Add(ReleaseType); }
        foreach (var (field, credits) in new[] { (nameof(CreditedArtists), CreditedArtists), (nameof(CreditedAlbumArtists), CreditedAlbumArtists) })
        {
            if (credits.Count > 0)
            {
                Add(field);
                Add(string.Join('\u001e', credits.Select(c => c.Name + '\u001d' + c.Mbid)));
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// The digest the versions before the separate artists of a joint credit gave to these tags: a library from before has it until the file
    /// is read again.
    /// </summary>
    /// <returns>
    /// Lower-case hex digest.
    /// </returns>
    internal string EarlierDigest() => (this with
    {
        CreditedArtists = [],
        CreditedAlbumArtists = [],
        ArtistMbid = ArtistMbidField ?? ArtistMbid,
        AlbumArtistMbid = AlbumArtistMbidField ?? AlbumArtistMbid,
    }).Digest();
}
