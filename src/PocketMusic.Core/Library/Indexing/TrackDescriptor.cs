using System.Globalization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Text;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Kind of an artist row (<c>artist.kind</c>).
/// </summary>
public enum ArtistKind
{
    /// <summary>
    /// A named artist.
    /// </summary>
    Normal,

    /// <summary>
    /// «Неизвестный исполнитель»: the file has no artist.
    /// </summary>
    Unknown,

    /// <summary>
    /// «Various Artists» of compilations.
    /// </summary>
    Various,
}

/// <summary>
/// An artist as the indexer needs it.
/// </summary>
/// <param name="Name">
/// Display name.
/// </param>
/// <param name="Kind">
/// Kind of the artist.
/// </param>
/// <param name="Mbid">
/// MusicBrainz MBID.
/// </param>
public sealed record ArtistRef(string Name, ArtistKind Kind, string? Mbid = null)
{
    /// <summary>
    /// The artists this credit names together, when the tags or the source tell them; empty when only the text is known.
    /// </summary>
    public IReadOnlyList<CreditedArtist> Parts { get; init; } = [];

    /// <summary>
    /// Normalised name used for matching.
    /// </summary>
    public string NameNorm => NameNormalizer.Normalize(Name);

    internal string KindName => Kind switch
    {
        ArtistKind.Unknown => "unknown",
        ArtistKind.Various => "various",
        _ => "normal",
    };
}

/// <summary>
/// The library's view of one file after the album assembly rules: title, artists, album and position, with the rules for
/// missing tags and compilations applied.
/// </summary>
public sealed partial record TrackDescriptor
{
    /// <summary>
    /// Name of the artist of files without one.
    /// </summary>
    public static string UnknownArtistName => CoreStrings.Library_UnknownArtist;

    /// <summary>
    /// Album artist of compilations.
    /// </summary>
    public const string VariousArtistsName = "Various Artists";

    /// <summary>
    /// Track title.
    /// </summary>
    public required string Title { get; init; }

    /// <summary>
    /// Track artists, the first one primary.
    /// </summary>
    public required IReadOnlyList<ArtistRef> Artists { get; init; }

    /// <summary>
    /// Album title; <see langword="null"/> for a track without an album.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// Album artist (Various Artists for compilations).
    /// </summary>
    public required ArtistRef AlbumArtist { get; init; }

    /// <summary>
    /// Disc number.
    /// </summary>
    public int? DiscNo { get; init; }

    /// <summary>
    /// Track number.
    /// </summary>
    public int? TrackNo { get; init; }

    /// <summary>
    /// Normalised title.
    /// </summary>
    public string TitleNorm => NameNormalizer.Normalize(Title);

    /// <summary>
    /// Normalised album title.
    /// </summary>
    public string? AlbumNorm => Album is null ? null : NameNormalizer.Normalize(Album);

    /// <summary>
    /// Applies the assembly rules to a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="tags">
    /// Tags read from it.
    /// </param>
    /// <returns>
    /// The descriptor.
    /// </returns>
    public static TrackDescriptor From(string path, TagSnapshot tags)
    {
        var title = tags.Title;
        var trackNo = tags.TrackNumber;
        if (string.IsNullOrWhiteSpace(title))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var match = LeadingNumber().Match(stem);
            if (match.Success && match.Length < stem.Length)
            {
                title = stem[match.Length..].Trim();
                trackNo ??= int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                title = stem.Trim();
            }

            if (title.Length == 0)
            {
                title = Path.GetFileName(path);
            }
        }

        List<ArtistRef> artists = tags.Artists.Count switch
        {
            0 => [new ArtistRef(UnknownArtistName, ArtistKind.Unknown)],
            1 => [Credit(tags.Artists[0], tags.ArtistMbid, tags.CreditedArtists)],
            _ => tags.Artists.Select((name, i) => new ArtistRef(name, ArtistKind.Normal,
                tags.CreditedArtists.FirstOrDefault(c => c.Name == name)?.Mbid ?? (i == 0 ? tags.ArtistMbid : null))).ToList(),
        };

        var album = string.IsNullOrWhiteSpace(tags.Album) ? AlbumFromFolder(path) : tags.Album;
        var compilation = tags.IsCompilation
            || NameNormalizer.Normalize(tags.AlbumArtist) == NameNormalizer.Normalize(VariousArtistsName);
        ArtistRef albumArtist;
        if (compilation)
        {
            albumArtist = new ArtistRef(VariousArtistsName, ArtistKind.Various);
        }
        else if (!string.IsNullOrWhiteSpace(tags.AlbumArtist))
        {
            albumArtist = Credit(tags.AlbumArtist, tags.AlbumArtistMbid, tags.CreditedAlbumArtists);
        }
        else
        {
            albumArtist = artists[0];
        }

        return new TrackDescriptor
        {
            Title = title,
            Artists = artists,
            Album = album,
            AlbumArtist = albumArtist,
            DiscNo = tags.DiscNumber,
            TrackNo = trackNo,
        };
    }

    // The identifier of a joint credit is the one of its first artist, not of all of them together.
    private static ArtistRef Credit(string name, string? mbid, IReadOnlyList<CreditedArtist> parts) =>
        parts.Count > 1 ? new ArtistRef(name, ArtistKind.Normal) { Parts = parts } : new ArtistRef(name, ArtistKind.Normal, mbid);

    private static string? AlbumFromFolder(string path)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(path));
        if (string.IsNullOrWhiteSpace(folder)
            || folder.Equals(CollectionPaths.LibraryFolder, StringComparison.OrdinalIgnoreCase)
            || folder.Equals(Layout.LibraryLayout.SinglesFolder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return folder;
    }

    [GeneratedRegex(@"^(?<number>[0-9]{1,3})\s*[-._ ]\s*")]
    private static partial Regex LeadingNumber();
}
