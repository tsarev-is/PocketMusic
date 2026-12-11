using System.Text.Json;
using System.Text.Json.Serialization;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The tags that identification found, to write into a file and into the library. A field that is <see langword="null"/> is left as the
/// file has it.
/// </summary>
public sealed record TagEdit
{
    /// <summary>
    /// Gets the title.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Gets the artists as credited, as one text.
    /// </summary>
    public string? Artist { get; init; }

    /// <summary>
    /// Gets the album.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// Gets the album artist.
    /// </summary>
    public string? AlbumArtist { get; init; }

    /// <summary>
    /// Gets the release date (<c>1997-05-21</c>, <c>1997</c>). A date of month precision (<c>1997-05</c>) is kept as its year,
    /// because a tag carries either a whole date or a year, and the read-back must find what was written.
    /// </summary>
    public string? Date
    {
        get => _date;
        init => _date = Normalize(value);
    }

    /// <summary>
    /// Gets the number of the track on its disc.
    /// </summary>
    public int? TrackNumber { get; init; }

    /// <summary>
    /// Gets the number of the disc.
    /// </summary>
    public int? DiscNumber { get; init; }

    /// <summary>
    /// Gets the number of discs.
    /// </summary>
    public int? DiscTotal { get; init; }

    /// <summary>
    /// Gets the MBID of the recording.
    /// </summary>
    public string? RecordingMbid { get; init; }

    /// <summary>
    /// Gets the MBID of the release.
    /// </summary>
    public string? ReleaseMbid { get; init; }

    /// <summary>
    /// Gets the MBID of the release group.
    /// </summary>
    public string? ReleaseGroupMbid { get; init; }

    /// <summary>
    /// Gets the type of the release group (<c>album</c>).
    /// </summary>
    public string? ReleaseType { get; init; }

    /// <summary>
    /// Gets the MBID of the first artist.
    /// </summary>
    public string? ArtistMbid { get; init; }

    /// <summary>
    /// Gets the MBID of the first album artist.
    /// </summary>
    public string? AlbumArtistMbid { get; init; }

    /// <summary>
    /// The public source edition key used to group published tracks in the collection.
    /// </summary>
    public string? SourceEdition { get; init; }
    /// <summary>
    /// The earlier source key that identifies the same edition in an existing collection.
    /// </summary>
    public string? PreviousSourceEdition { get; init; }
    /// <summary>
    /// The local path of the selected edition cover at publication.
    /// </summary>
    public string? CachedCover { get; init; }

    private readonly string? _date;

    private static string? Normalize(string? date)
    {
        if (string.IsNullOrWhiteSpace(date))
        {
            return null;
        }

        date = date.Trim();
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
        {
            return date;
        }

        return date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), out var year) && year > 0 ? date[..4] : null;
    }

    /// <summary>
    /// Gets the year of <see cref="Date"/>.
    /// </summary>
    [JsonIgnore]
    public int? Year => Date is { Length: >= 4 } date && int.TryParse(date.AsSpan(0, 4), out var year) && year > 0 ? year : null;

    /// <summary>
    /// Puts the edit over the tags of a file.
    /// </summary>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <returns>
    /// The tags the file has once the edit is written.
    /// </returns>
    public TagSnapshot ApplyTo(TagSnapshot tags)
    {
        return tags with
        {
            SourceEdition = SourceEdition ?? tags.SourceEdition,
            PreviousSourceEdition = PreviousSourceEdition ?? tags.PreviousSourceEdition,
            Title = Title ?? tags.Title,
            Artists = Artist is { Length: > 0 } artist ? [artist] : tags.Artists,
            Album = Album ?? tags.Album,
            AlbumArtist = AlbumArtist ?? tags.AlbumArtist,
            Date = Date ?? tags.Date,
            Year = Year ?? tags.Year,
            TrackNumber = TrackNumber ?? tags.TrackNumber,
            DiscNumber = DiscNumber ?? tags.DiscNumber,
            DiscTotal = DiscTotal ?? tags.DiscTotal,
            RecordingMbid = RecordingMbid ?? tags.RecordingMbid,
            ReleaseMbid = ReleaseMbid ?? tags.ReleaseMbid,
            ReleaseGroupMbid = ReleaseGroupMbid ?? tags.ReleaseGroupMbid,
            ReleaseType = ReleaseType ?? tags.ReleaseType,
            ArtistMbid = ArtistMbid ?? tags.ArtistMbid,
            AlbumArtistMbid = AlbumArtistMbid ?? tags.AlbumArtistMbid,
        };
    }

    /// <summary>
    /// Tells whether writing the edit would change nothing the file already has.
    /// </summary>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file already carries these tags.
    /// </returns>
    public bool IsAlreadyIn(TagSnapshot tags) => ApplyTo(tags).Digest() == tags.Digest();
}

/// <summary>
/// Trim-safe JSON of <see cref="TagEdit"/> (the journal of a file rewrite keeps it).
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TagEdit))]
internal sealed partial class TagEditJson : JsonSerializerContext;
