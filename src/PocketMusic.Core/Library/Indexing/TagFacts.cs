using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// What the rule «Сборник без признака» needs to know of a file's tags. The library keeps these
/// facts in the <c>file</c> row, so the rule never opens a file.
/// </summary>
/// <param name="Album">
/// The album tag as written; <see langword="null"/> when the file has none (a folder name does not count).
/// </param>
/// <param name="Year">
/// Release year.
/// </param>
/// <param name="DiscNo">
/// Disc number.
/// </param>
/// <param name="TrackNo">
/// Track number from the tags.
/// </param>
/// <param name="Artist">
/// The first track artist as written, guests included.
/// </param>
/// <param name="TitleNorm">
/// Normalised title of the track (from the file name when the tags have none): with the album, slot and artist, it tells two copies
/// of one track from two tracks.
/// </param>
/// <param name="HasAlbumArtist">
/// Whether the tags carry an album artist.
/// </param>
/// <param name="IsCompilation">
/// Whether the tags carry a compilation flag.
/// </param>
/// <param name="HasReleaseMbid">
/// Whether the tags carry a MusicBrainz release ID.
/// </param>
/// <param name="HasTitle">
/// Whether the tags carry a title (otherwise it comes from the file name).
/// </param>
/// <param name="LegacyTags">
/// Whether the reader decoded cp1251 text out of single-byte fields («Теги в старой кодировке»).
/// </param>
/// <param name="Watermark">
/// Whether the comment of the tags carries the name of a site («Скачано с zaycev.net»): the library keeps no comment.
/// </param>
public sealed record TagFacts(
    string? Album,
    int? Year,
    int? DiscNo,
    int? TrackNo,
    string? Artist,
    string TitleNorm,
    bool HasAlbumArtist,
    bool IsCompilation,
    bool HasReleaseMbid,
    bool HasTitle = true,
    bool LegacyTags = false,
    bool Watermark = false)
{
    /// <summary>
    /// Facts of a file without readable tags: never part of the rule.
    /// </summary>
    public static TagFacts None { get; } = new(null, null, null, null, null, "", false, false, false);

    /// <summary>
    /// Normalised album title; empty without an album tag.
    /// </summary>
    public string AlbumNorm => NameNormalizer.Normalize(Album);

    /// <summary>
    /// Whether the rule may apply: an album and an artist, and none of an album artist, a compilation flag and a release MBID.
    /// </summary>
    public bool IsCandidate => !HasAlbumArtist && !IsCompilation && !HasReleaseMbid && AlbumNorm.Length > 0 && !string.IsNullOrWhiteSpace(Artist);

    /// <summary>
    /// The facts of the tags read from a file.
    /// </summary>
    /// <param name="path">
    /// Path of the file: the title comes from its name when the tags have none.
    /// </param>
    /// <param name="tags">
    /// The tags.
    /// </param>
    /// <returns>
    /// The facts.
    /// </returns>
    public static TagFacts From(string path, TagSnapshot tags)
    {
        var descriptor = TrackDescriptor.From(path, tags);
        return new TagFacts(
            string.IsNullOrWhiteSpace(tags.Album) ? null : tags.Album.Trim(),
            tags.Year,
            tags.DiscNumber,
            tags.TrackNumber,
            tags.Artists.Count > 0 ? tags.Artists[0] : null,
            descriptor.TitleNorm,
            !string.IsNullOrWhiteSpace(tags.AlbumArtist),
            tags.IsCompilation,
            !string.IsNullOrWhiteSpace(tags.ReleaseMbid),
            !string.IsNullOrWhiteSpace(tags.Title),
            tags.LegacyEncoding,
            TagNoise.HasWatermark(tags.Comment));
    }

    /// <summary>
    /// Reads the facts of a file without its cover.
    /// </summary>
    /// <param name="reader">
    /// The tag reader.
    /// </param>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// The facts; <see cref="None"/> for a file whose tags are damaged or that is not audio the library reads; <see langword="null"/>
    /// when reading the file failed and may succeed later.
    /// </returns>
    public static TagFacts? TryRead(TagReader reader, string path)
    {
        try
        {
            var sniff = reader.Sniff(path);
            switch (sniff.Status)
            {
                case SniffStatus.Supported:
                    var tags = reader.Read(path, sniff, withArtwork: false);
                    return tags.ReadInterrupted ? null : From(path, tags);
                case SniffStatus.Unreadable:
                    return null;
                default:
                    return None;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The parameters of the <c>fact_*</c> columns of a <c>file</c> row.
    /// </summary>
    /// <param name="now">
    /// Unix milliseconds: <c>facts_read_at</c>.
    /// </param>
    /// <returns>
    /// <c>@fa</c>, <c>@fan</c>, <c>@fy</c>, <c>@fd</c>, <c>@ft</c>, <c>@far</c>, <c>@faa</c>, <c>@fc</c>, <c>@fm</c>, <c>@fat</c>, <c>@fti</c>, <c>@flt</c>,
    /// <c>@fwm</c>.
    /// </returns>
    internal (string, object?)[] Parameters(long now)
    {
        return
        [
            ("@fa", Album), ("@fan", Album is null ? null : AlbumNorm), ("@fy", Year), ("@fd", DiscNo), ("@ft", TrackNo), ("@far", Artist),
            ("@faa", HasAlbumArtist ? 1 : 0), ("@fc", IsCompilation ? 1 : 0), ("@fm", HasReleaseMbid ? 1 : 0), ("@fat", now),
            ("@fti", HasTitle ? 1 : 0), ("@flt", LegacyTags ? 1 : 0), ("@fwm", Watermark ? 1 : 0),
        ];
    }

    /// <summary>
    /// The <c>SET</c> list of an <c>UPDATE file</c> that writes the facts with <see cref="Parameters"/>.
    /// </summary>
    internal const string SetColumns =
        "fact_album = @fa, fact_album_norm = @fan, fact_year = @fy, fact_disc = @fd, fact_track = @ft, fact_artist = @far, "
        + "fact_album_artist = @faa, fact_compilation = @fc, fact_release_mbid = @fm, facts_read_at = @fat, fact_title = @fti, "
        + "fact_legacy_tags = @flt, fact_watermark = @fwm";
}
