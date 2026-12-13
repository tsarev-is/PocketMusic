using System.Globalization;
using PocketMusic.Core.Presentation;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// What a picture in Android Auto belongs to.
/// </summary>
public enum CarArtworkKind
{
    /// <summary>
    /// An album of the collection.
    /// </summary>
    Album,

    /// <summary>
    /// An artist.
    /// </summary>
    Artist,

    /// <summary>
    /// A playlist of the owner.
    /// </summary>
    Playlist,

    /// <summary>
    /// An edition of a generated list.
    /// </summary>
    Mix,

    /// <summary>
    /// A track.
    /// </summary>
    Track,
}

/// <summary>
/// The address of a picture: <c>content://com.pocketmusic.artwork/album/5</c>. The provider serves only addresses of this form.
/// </summary>
/// <param name="Kind">
/// What it belongs to.
/// </param>
/// <param name="Id">
/// The ID in the library.
/// </param>
public sealed record CarArtwork(CarArtworkKind Kind, long Id)
{
    /// <summary>
    /// The authority of the provider.
    /// </summary>
    public const string Authority = "com.pocketmusic.artwork";

    /// <summary>
    /// The address under which every picture stands.
    /// </summary>
    public const string Root = "content://" + Authority + "/";

    /// <summary>
    /// The longest side of a picture in pixels.
    /// </summary>
    public const int Pixels = 320;

    /// <summary>
    /// The whole address.
    /// </summary>
    public string Address => Root + Kind.ToString().ToLowerInvariant() + "/" + Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads the path of an address.
    /// </summary>
    /// <param name="segments">
    /// The segments of the path.
    /// </param>
    /// <returns>
    /// The picture, or <see langword="null"/> for any other path.
    /// </returns>
    public static CarArtwork? Parse(IReadOnlyList<string>? segments)
    {
        if (segments is not [var name, var number] || !long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        foreach (var kind in Enum.GetValues<CarArtworkKind>())
        {
            // Only a track can be outside the collection, with a number below zero.
            if (kind.ToString().ToLowerInvariant() == name && (id >= 0 || kind == CarArtworkKind.Track))
            {
                return new CarArtwork(kind, id);
            }
        }

        return null;
    }
}

/// <summary>
/// Where the picture of an object is taken from.
/// </summary>
/// <param name="Hash">
/// The cover in the thumbnail cache, or <see langword="null"/>.
/// </param>
/// <param name="File">
/// The cover the owner chose for a playlist, or <see langword="null"/>.
/// </param>
/// <param name="Placeholder">
/// The picture of the app shown without a cover.
/// </param>
public sealed record CarCover(string? Hash, string? File, PlaceholderArt Placeholder);
