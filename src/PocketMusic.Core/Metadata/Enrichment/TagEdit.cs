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
    /// Gets the number of tracks on the disc.
    /// </summary>
    public int? TrackTotal { get; init; }

    /// <summary>
    /// Gets whether the album is a compilation of various artists; <see langword="null"/> leaves the mark as it is.
    /// </summary>
    public bool? Compilation { get; init; }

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
    /// The artists of a joint credit, each with the own MBID; <see cref="Artist"/> keeps the credit as it is written.
    /// </summary>
    public IReadOnlyList<CreditedArtist>? CreditedArtists { get; init; }

    /// <summary>
    /// The artists of the joint credit of the album.
    /// </summary>
    public IReadOnlyList<CreditedArtist>? CreditedAlbumArtists { get; init; }

    /// <summary>
    /// The field of <see cref="Clear"/> that takes the MBIDs of the artists out of the file: they belong to the artist of before.
    /// </summary>
    public const string ArtistIdentity = "artistId";

    /// <summary>
    /// The field of <see cref="Clear"/> that takes the MBIDs of the album artists out of the file.
    /// </summary>
    public const string AlbumArtistIdentity = "albumArtistId";

    /// <summary>
    /// The field of <see cref="Clear"/> that takes the MBID of the recording out of the file. Like the other identities it is cleared before
    /// the values of the same edit are written.
    /// </summary>
    public const string RecordingIdentity = "recordingId";

    /// <summary>
    /// The field of <see cref="Clear"/> that takes the MBIDs of the edition and of its group and the type of the group out of the file.
    /// </summary>
    public const string ReleaseIdentity = "releaseId";

    // A credit that is written anew says by itself who is behind it; the separate names of the one before do not.
    [JsonIgnore]
    internal bool ReplacesArtist => Artist is not null || Artists is not null || Clears("artist");

    [JsonIgnore]
    internal bool ReplacesAlbumArtist => AlbumArtist is not null || Clears("albumArtist");

    /// <summary>
    /// The public source edition key used to group published tracks in the collection.
    /// </summary>
    public string? SourceEdition { get; init; }
    /// <summary>
    /// The earlier source key that identifies the same edition in an existing collection.
    /// </summary>
    public string? PreviousSourceEdition { get; init; }

    /// <summary>
    /// The genre the owner set («Изменить теги»).
    /// </summary>
    public string? Genre { get; init; }

    /// <summary>
    /// The comment without the name of a site that stood in it.
    /// </summary>
    public string? Comment { get; init; }

    /// <summary>
    /// The path the file must take instead of the one of the folder template: the previous path of an undone owner edit.
    /// </summary>
    public string? TargetPath { get; init; }

    /// <summary>
    /// Whether the edit tidies untidy names, or takes such a fix back. The file then takes the file name of the folder template and leaves its
    /// folder only when the artist or the album itself changes; a name that is taken is waited for, never numbered; and a finished replacement
    /// of the file stays undoable.
    /// </summary>
    public bool Tidy { get; init; }

    /// <summary>
    /// A prepared JPEG to embed as the front cover (the owner's «Обложка»), kept until the write is done.
    /// </summary>
    public string? CoverPath { get; init; }

    /// <summary>
    /// The SHA-256 of <see cref="CoverPath"/>, which tells whether a file already carries the cover.
    /// </summary>
    public string? CoverSha256 { get; init; }

    /// <summary>
    /// The fields to remove from the file (the undo of an owner edit that filled a field the file did not have): any of
    /// <c>title</c>, <c>artist</c>, <c>album</c>, <c>albumArtist</c>, <c>date</c>, <c>track</c>, <c>disc</c>, <c>discTotal</c>, <c>genre</c>,
    /// <c>comment</c>, or an identity (<see cref="RecordingIdentity"/>, <see cref="ReleaseIdentity"/>, <see cref="ArtistIdentity"/>,
    /// <see cref="AlbumArtistIdentity"/>).
    /// </summary>
    public IReadOnlyList<string>? Clear { get; init; }

    /// <summary>
    /// Every artist the file must carry, in order (the undo of an owner edit of a file with several artists); wins over <see cref="Artist"/>.
    /// </summary>
    public IReadOnlyList<string>? Artists { get; init; }

    /// <summary>
    /// Every genre the file must carry (the undo of an owner edit); wins over <see cref="Genre"/>.
    /// </summary>
    public IReadOnlyList<string>? Genres { get; init; }

    /// <summary>
    /// The embedded pictures the file must carry instead of its own, as saved files named <c>&lt;sha&gt;.&lt;type&gt;.pic</c>; wins over
    /// <see cref="CoverPath"/>. Only edits that an earlier version left waiting have it: a new cover touches the front cover alone now.
    /// </summary>
    public IReadOnlyList<string>? Pictures { get; init; }

    /// <summary>
    /// The front cover to put back as the file had it (the undo of a new cover); the other pictures of the file stay. <see cref="CoverSha256"/> tells the
    /// picture the file showed as its cover then.
    /// </summary>
    public SavedCover? FormerCover { get; init; }

    /// <summary>
    /// Whether the front cover is removed (the undo of a new cover over a file that had none); the other pictures of the file stay.
    /// </summary>
    public bool RemoveCover { get; init; }

    // Puts back the pictures of before a new cover.
    [JsonIgnore]
    internal bool SetsFormerCover => Pictures is not null || FormerCover is not null || RemoveCover;

    [JsonIgnore]
    internal bool SetsCover => CoverPath is not null || SetsFormerCover;

    // The saved pictures the edit needs to be written.
    [JsonIgnore]
    internal IEnumerable<string> PicturePaths => new[] { CoverPath, FormerCover?.Path }.Concat(Pictures ?? []).OfType<string>();

    /// <summary>
    /// Reads an edit the library stored.
    /// </summary>
    /// <param name="json">
    /// The stored text.
    /// </param>
    /// <returns>
    /// The edit, or <see langword="null"/> when there is none or the text is damaged: that concerns its own file only.
    /// </returns>
    internal static TagEdit? Parse(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize(json, TagEditJson.Default.TagEdit);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal bool Clears(string field) => Clear?.Contains(field) == true;

    /// <summary>
    /// Puts a newer edit over an older one that is not in the file yet: a field of the newer edit wins, a field only the older edit sets stays,
    /// and a field one of them clears follows the newer one.
    /// </summary>
    /// <param name="older">
    /// The edit that waits.
    /// </param>
    /// <param name="newer">
    /// The edit that comes now.
    /// </param>
    /// <returns>
    /// The edit that writes both.
    /// </returns>
    public static TagEdit Merge(TagEdit older, TagEdit newer)
    {
        var newerSets = new HashSet<string>(StringComparer.Ordinal);
        void Sets(bool set, string field)
        {
            if (set)
            {
                newerSets.Add(field);
            }
        }

        Sets(newer.Title is not null, "title");
        Sets(newer.Artist is not null || newer.Artists is not null, "artist");
        Sets(newer.Album is not null, "album");
        Sets(newer.AlbumArtist is not null, "albumArtist");
        Sets(newer.Date is not null, "date");
        Sets(newer.TrackNumber is not null, "track");
        Sets(newer.DiscNumber is not null, "disc");
        Sets(newer.DiscTotal is not null, "discTotal");
        Sets(newer.TrackTotal is not null, "trackTotal");
        Sets(newer.Genre is not null || newer.Genres is not null, "genre");
        Sets(newer.Comment is not null, "comment");
        Sets(newer.ArtistMbid is not null || newer.CreditedArtists is not null, ArtistIdentity);
        Sets(newer.AlbumArtistMbid is not null || newer.CreditedAlbumArtists is not null, AlbumArtistIdentity);
        var clear = (older.Clear ?? []).Where(field => !newerSets.Contains(field)).Concat(newer.Clear ?? []).Distinct(StringComparer.Ordinal).ToList();
        bool Cleared(string field) => newer.Clear?.Contains(field) == true;
        var newerCover = newer.SetsCover;
        return older with
        {
            SourceEdition = newer.SourceEdition ?? older.SourceEdition,
            PreviousSourceEdition = newer.PreviousSourceEdition ?? older.PreviousSourceEdition,
            Title = Cleared("title") ? null : newer.Title ?? older.Title,
            Artist = Cleared("artist") ? null : newer.Artists is not null ? null : newer.Artist ?? older.Artist,
            Artists = Cleared("artist") ? null : newer.Artists ?? (newer.Artist is not null ? null : older.Artists),
            Album = Cleared("album") ? null : newer.Album ?? older.Album,
            AlbumArtist = Cleared("albumArtist") ? null : newer.AlbumArtist ?? older.AlbumArtist,
            Date = Cleared("date") ? null : newer.Date ?? older.Date,
            TrackNumber = Cleared("track") ? null : newer.TrackNumber ?? older.TrackNumber,
            DiscNumber = Cleared("disc") ? null : newer.DiscNumber ?? older.DiscNumber,
            DiscTotal = Cleared("discTotal") ? null : newer.DiscTotal ?? older.DiscTotal,
            TrackTotal = Cleared("trackTotal") ? null : newer.TrackTotal ?? older.TrackTotal,
            Compilation = newer.Compilation ?? older.Compilation,
            Genre = Cleared("genre") ? null : newer.Genres is not null ? null : newer.Genre ?? older.Genre,
            Genres = Cleared("genre") ? null : newer.Genres ?? (newer.Genre is not null ? null : older.Genres),
            Comment = Cleared("comment") ? null : newer.Comment ?? older.Comment,
            RecordingMbid = newer.RecordingMbid ?? (Cleared(RecordingIdentity) ? null : older.RecordingMbid),
            ReleaseMbid = newer.ReleaseMbid ?? (Cleared(ReleaseIdentity) ? null : older.ReleaseMbid),
            ReleaseGroupMbid = newer.ReleaseGroupMbid ?? (Cleared(ReleaseIdentity) ? null : older.ReleaseGroupMbid),
            ReleaseType = newer.ReleaseType ?? (Cleared(ReleaseIdentity) ? null : older.ReleaseType),
            ArtistMbid = newer.ArtistMbid ?? (Cleared(ArtistIdentity) ? null : older.ArtistMbid),
            AlbumArtistMbid = newer.AlbumArtistMbid ?? (Cleared(AlbumArtistIdentity) ? null : older.AlbumArtistMbid),
            CreditedArtists = newer.CreditedArtists ?? (newer.ReplacesArtist ? null : older.CreditedArtists),
            CreditedAlbumArtists = newer.CreditedAlbumArtists ?? (newer.ReplacesAlbumArtist ? null : older.CreditedAlbumArtists),
            // A tidied file waits for a name made of its tags of that moment: newer tags make another name.
            TargetPath = newer.TargetPath ?? (older.Tidy ? null : older.TargetPath),
            Tidy = older.Tidy || newer.Tidy,
            CoverPath = newerCover ? newer.CoverPath : older.CoverPath,
            CoverSha256 = newerCover ? newer.CoverSha256 : older.CoverSha256,
            Pictures = newerCover ? newer.Pictures : older.Pictures,
            FormerCover = newerCover ? newer.FormerCover : older.FormerCover,
            RemoveCover = newerCover ? newer.RemoveCover : older.RemoveCover,
            Clear = clear.Count == 0 ? null : clear,
        };
    }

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
            Title = Clears("title") ? null : Title ?? tags.Title,
            Artists = Clears("artist") ? [] : Artists is { Count: > 0 } artists ? artists : Artist is { Length: > 0 } artist ? [artist] : tags.Artists,
            Album = Clears("album") ? null : Album ?? tags.Album,
            AlbumArtist = Clears("albumArtist") ? null : AlbumArtist ?? tags.AlbumArtist,
            Date = Clears("date") ? null : Date ?? tags.Date,
            Year = Clears("date") ? null : Year ?? tags.Year,
            TrackNumber = Clears("track") ? null : TrackNumber ?? tags.TrackNumber,
            DiscNumber = Clears("disc") ? null : DiscNumber ?? tags.DiscNumber,
            DiscTotal = Clears("discTotal") ? null : DiscTotal ?? tags.DiscTotal,
            TrackTotal = Clears("trackTotal") ? null : TrackTotal ?? tags.TrackTotal,
            IsCompilation = Compilation ?? tags.IsCompilation,
            RecordingMbid = RecordingMbid ?? (Clears(RecordingIdentity) ? null : tags.RecordingMbid),
            ReleaseMbid = ReleaseMbid ?? (Clears(ReleaseIdentity) ? null : tags.ReleaseMbid),
            ReleaseGroupMbid = ReleaseGroupMbid ?? (Clears(ReleaseIdentity) ? null : tags.ReleaseGroupMbid),
            ReleaseType = ReleaseType ?? (Clears(ReleaseIdentity) ? null : tags.ReleaseType),
            ArtistMbid = CreditedArtists is { Count: > 0 } credits ? credits[0].Mbid
                : ArtistMbid ?? (Clears(ArtistIdentity) ? null : tags.ArtistMbid),
            AlbumArtistMbid = CreditedAlbumArtists is { Count: > 0 } albumCredits ? albumCredits[0].Mbid
                : AlbumArtistMbid ?? (Clears(AlbumArtistIdentity) ? null : tags.AlbumArtistMbid),
            CreditedArtists = CreditedArtists ?? (ReplacesArtist ? [] : tags.CreditedArtists),
            CreditedAlbumArtists = CreditedAlbumArtists ?? (ReplacesAlbumArtist ? [] : tags.CreditedAlbumArtists),
            Genres = Clears("genre") ? [] : Genres is { Count: > 0 } genres ? genres : Genre is { Length: > 0 } genre ? [genre] : tags.Genres,
            Comment = Clears("comment") ? null : Comment ?? tags.Comment,
            Artwork = CoverSha256 is { } cover ? new ArtworkFacts(cover, "image/jpeg", null, null) : SetsFormerCover ? null : tags.Artwork,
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
    public bool IsAlreadyIn(TagSnapshot tags) => ApplyTo(tags) is var after && after.Digest() == tags.Digest()
        && after.TrackTotal == tags.TrackTotal && string.Equals(after.Comment, tags.Comment, StringComparison.Ordinal);
}

/// <summary>
/// Trim-safe JSON of <see cref="TagEdit"/> (the journal of a file rewrite keeps it).
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TagEdit))]
internal sealed partial class TagEditJson : JsonSerializerContext;
