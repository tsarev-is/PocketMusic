using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// The pictures that the app shows in place of a missing cover or photo.
/// </summary>
public enum PlaceholderArt
{
    /// <summary>
    /// Blue ribbons, for an album.
    /// </summary>
    CoverBlue,

    /// <summary>
    /// Teal ribbons, for an album.
    /// </summary>
    CoverTeal,

    /// <summary>
    /// Plum ribbons, for an album.
    /// </summary>
    CoverPlum,

    /// <summary>
    /// Amber ribbons, for an album.
    /// </summary>
    CoverAmber,

    /// <summary>
    /// Rose ribbons, for an album.
    /// </summary>
    CoverRose,

    /// <summary>
    /// Sage ribbons, for an album.
    /// </summary>
    CoverSage,

    /// <summary>
    /// An artist without a picture; shown cropped to a circle.
    /// </summary>
    Artist,

    /// <summary>
    /// A playlist without its own cover and without a mosaic.
    /// </summary>
    Playlist,
}

/// <summary>
/// Chooses the placeholder picture of an album, artist or playlist. An album gets one of the six cover pictures by a stable hash of
/// its identity, so it keeps the same picture on every screen and after a restart.
/// </summary>
public static class ArtworkPlaceholders
{
    /// <summary>
    /// Gets the six album pictures in the order the hash indexes them.
    /// </summary>
    public static IReadOnlyList<PlaceholderArt> Covers { get; } =
    [
        PlaceholderArt.CoverBlue, PlaceholderArt.CoverTeal, PlaceholderArt.CoverPlum,
        PlaceholderArt.CoverAmber, PlaceholderArt.CoverRose, PlaceholderArt.CoverSage,
    ];

    /// <summary>
    /// Gets every placeholder picture.
    /// </summary>
    public static IReadOnlyList<PlaceholderArt> All { get; } = [.. Covers, PlaceholderArt.Artist, PlaceholderArt.Playlist];

    /// <summary>
    /// Gets the file name of a picture in the app's assets.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <returns>
    /// The file name, for example <c>cover-blue.webp</c>.
    /// </returns>
    public static string FileName(PlaceholderArt art) => art switch
    {
        PlaceholderArt.CoverBlue => "cover-blue.webp",
        PlaceholderArt.CoverTeal => "cover-teal.webp",
        PlaceholderArt.CoverPlum => "cover-plum.webp",
        PlaceholderArt.CoverAmber => "cover-amber.webp",
        PlaceholderArt.CoverRose => "cover-rose.webp",
        PlaceholderArt.CoverSage => "cover-sage.webp",
        PlaceholderArt.Artist => "artist.webp",
        PlaceholderArt.Playlist => "playlist.webp",
        _ => throw new ArgumentOutOfRangeException(nameof(art), art, null),
    };

    /// <summary>
    /// Picks the picture of a library album.
    /// </summary>
    /// <param name="releaseId">
    /// ID of the release.
    /// </param>
    /// <returns>
    /// One of <see cref="Covers"/>.
    /// </returns>
    public static PlaceholderArt ForRelease(long releaseId) =>
        Pick("release:" + releaseId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Picks the picture of an album known only by its names (an album from the network).
    /// </summary>
    /// <param name="artist">
    /// The album artist.
    /// </param>
    /// <param name="title">
    /// The album title.
    /// </param>
    /// <returns>
    /// One of <see cref="Covers"/>; names that differ only in case, spaces, dashes or quotes get the same picture.
    /// </returns>
    public static PlaceholderArt ForAlbum(string? artist, string? title) =>
        Pick("album:" + NameNormalizer.Normalize(artist) + "\n" + NameNormalizer.Normalize(title));

    /// <summary>
    /// Picks the picture of a release from the network: a playlist (a SoundCloud set that is not an album) gets the playlist picture,
    /// any other release the picture of its album.
    /// </summary>
    /// <param name="artist">
    /// The artist or owner of the release.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="releaseType">
    /// The kind the source gave (<c>Album</c>, <c>EP</c>, <c>Single</c>, <c>Playlist</c>), when it gave one.
    /// </param>
    /// <returns>
    /// <see cref="PlaceholderArt.Playlist"/> or one of <see cref="Covers"/>.
    /// </returns>
    public static PlaceholderArt ForNetworkRelease(string? artist, string? title, string? releaseType) =>
        string.Equals(releaseType, "Playlist", StringComparison.OrdinalIgnoreCase) ? PlaceholderArt.Playlist : ForAlbum(artist, title);

    /// <summary>
    /// Picks the picture of a library track: the picture of its album, or one of its own when it has no album.
    /// </summary>
    /// <param name="trackId">
    /// ID of the track.
    /// </param>
    /// <param name="releaseId">
    /// ID of its release, when it has one.
    /// </param>
    /// <returns>
    /// One of <see cref="Covers"/>.
    /// </returns>
    public static PlaceholderArt ForTrack(long trackId, long? releaseId) => releaseId is { } release
        ? ForRelease(release)
        : Pick("track:" + trackId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets the colors of a picture as the accent reads them: the ribbons as the vibrant swatch, the whole picture as the dominant one.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <returns>
    /// The palette measured from the bundled file.
    /// </returns>
    public static ArtworkPalette Palette(PlaceholderArt art)
    {
        var (ribbons, share, whole) = art switch
        {
            PlaceholderArt.CoverBlue => (Rgb.FromBytes(88, 101, 134), .342, Rgb.FromBytes(42, 49, 66)),
            PlaceholderArt.CoverTeal => (Rgb.FromBytes(74, 119, 113), .275, Rgb.FromBytes(32, 54, 55)),
            PlaceholderArt.CoverPlum => (Rgb.FromBytes(115, 79, 104), .291, Rgb.FromBytes(56, 41, 56)),
            PlaceholderArt.CoverAmber => (Rgb.FromBytes(143, 96, 64), .315, Rgb.FromBytes(62, 44, 35)),
            PlaceholderArt.CoverRose => (Rgb.FromBytes(140, 80, 83), .395, Rgb.FromBytes(76, 46, 50)),
            PlaceholderArt.CoverSage => (Rgb.FromBytes(90, 105, 78), .272, Rgb.FromBytes(40, 48, 40)),
            PlaceholderArt.Artist => (Rgb.FromBytes(102, 121, 168), .354, Rgb.FromBytes(47, 57, 80)),
            PlaceholderArt.Playlist => (Rgb.FromBytes(107, 128, 158), .631, Rgb.FromBytes(80, 91, 114)),
            _ => throw new ArgumentOutOfRangeException(nameof(art), art, null),
        };
        return new ArtworkPalette(new Swatch(ribbons, share), Dominant: new Swatch(whole, 1));
    }

    /// <summary>
    /// Maps an identity to a cover picture through SHA-256, which, unlike <see cref="string.GetHashCode()"/>, is the same in every run.
    /// </summary>
    private static PlaceholderArt Pick(string identity)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(identity), hash);
        var value = BinaryPrimitives.ReadUInt64BigEndian(hash);
        return Covers[(int)(value % (ulong)Covers.Count)];
    }
}
