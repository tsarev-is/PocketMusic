using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem;

/// <summary>
/// The bundled placeholder pictures, decoded to the size of the slot like real covers: small slots get a thumbnail, large ones the
/// full picture. Each size of each picture is decoded once, off the UI thread, and shared by every view.
/// </summary>
public static class PlaceholderImages
{
    /// <summary>
    /// Side of the bundled pictures in pixels.
    /// </summary>
    public const int FullPixels = 512;

    private static readonly ConcurrentDictionary<(PlaceholderArt Art, int Pixels), Lazy<Task<Bitmap>>> Shared = new();

    /// <summary>
    /// Gets the asset address of a picture.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <returns>
    /// The <c>avares://</c> address.
    /// </returns>
    public static Uri Address(PlaceholderArt art) => new($"avares://PocketMusic/Assets/Placeholders/{ArtworkPlaceholders.FileName(art)}");

    /// <summary>
    /// Opens the encoded WebP file of a picture.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <returns>
    /// The stream; the caller disposes it.
    /// </returns>
    public static Stream Open(PlaceholderArt art) => AssetLoader.Open(Address(art));

    /// <summary>
    /// Chooses the decoded width for a slot, by the same rule as the covers: the small thumbnail up to 104 dp, the full picture above
    /// and for slots that take the width they are given.
    /// </summary>
    /// <param name="side">
    /// Side of the slot in dp, or <see cref="double.NaN"/> when it stretches.
    /// </param>
    /// <returns>
    /// The width in pixels.
    /// </returns>
    public static int PixelsFor(double side) => side is > 0 and <= 104 ? ThumbnailSizes.Small : FullPixels;

    /// <summary>
    /// Gets the shared bitmap of a picture when it is already decoded.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <param name="pixels">
    /// Decoded width, from <see cref="PixelsFor"/>.
    /// </param>
    /// <param name="bitmap">
    /// The bitmap; it lives as long as the app and must not be disposed.
    /// </param>
    /// <returns>
    /// <see langword="false"/> while the picture is not decoded yet.
    /// </returns>
    public static bool TryGet(PlaceholderArt art, int pixels, out Bitmap bitmap)
    {
        if (Shared.TryGetValue((art, pixels), out var pending) && pending.IsValueCreated && pending.Value.IsCompletedSuccessfully)
        {
            bitmap = pending.Value.Result;
            return true;
        }

        bitmap = null!;
        return false;
    }

    /// <summary>
    /// Gets the shared bitmap of a picture, decoding it on a background thread on first use; callers asking for the same picture and
    /// size at once share one decode.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <param name="pixels">
    /// Decoded width, from <see cref="PixelsFor"/>.
    /// </param>
    /// <returns>
    /// The bitmap; it lives as long as the app and must not be disposed.
    /// </returns>
    public static Task<Bitmap> GetAsync(PlaceholderArt art, int pixels)
    {
        var key = (art, pixels);
        var pending = Shared.GetOrAdd(key, k => new Lazy<Task<Bitmap>>(() => Task.Run(() => Decode(k.Art, k.Pixels))));
        if (pending.Value.IsFaulted)
        {
            // A failed decode is not kept: the next request tries again.
            Shared.TryRemove(new KeyValuePair<(PlaceholderArt, int), Lazy<Task<Bitmap>>>(key, pending));
        }

        return pending.Value;
    }

    /// <summary>
    /// Starts decoding the small size of every picture, so the first list shows them without waiting.
    /// </summary>
    public static void Warm()
    {
        foreach (var art in ArtworkPlaceholders.All)
        {
            _ = GetAsync(art, ThumbnailSizes.Small);
        }
    }

    /// <summary>
    /// Forgets the decoded pictures, so the next request decodes again; used by tests of the first decode.
    /// </summary>
    internal static void Forget() => Shared.Clear();

    /// <summary>
    /// Decodes a picture into a bitmap of the caller's own, which the caller disposes.
    /// </summary>
    /// <param name="art">
    /// The picture.
    /// </param>
    /// <param name="pixels">
    /// Decoded width.
    /// </param>
    /// <returns>
    /// The bitmap.
    /// </returns>
    public static Bitmap Decode(PlaceholderArt art, int pixels)
    {
        using var stream = Open(art);
        return pixels >= FullPixels ? new Bitmap(stream) : Bitmap.DecodeToWidth(stream, pixels);
    }
}
