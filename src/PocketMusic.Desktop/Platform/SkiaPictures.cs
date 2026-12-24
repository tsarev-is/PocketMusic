using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation.Color;
using SkiaSharp;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Makes the small covers.
/// </summary>
internal sealed class SkiaThumbnailRenderer : IThumbnailRenderer
{
    private const int JpegQuality = 85;

    /// <inheritdoc />
    public bool TryRender(byte[] image, int longSide, string targetPath)
    {
        using var decoded = SkiaPictures.Decode(image, longSide);
        if (decoded is null)
            return false;
        using var picture = SKImage.FromBitmap(decoded);
        using var jpeg = picture.Encode(SKEncodedImageFormat.Jpeg, JpegQuality) ?? throw new IOException("The thumbnail could not be written.");
        using var file = File.Create(targetPath);
        jpeg.SaveTo(file);
        return true;
    }
}

/// <summary>
/// Reads the colours of a cover for the accent of the player.
/// </summary>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class SkiaArtworkPalette(ILogger<SkiaArtworkPalette> logger) : IArtworkPalette
{
    private const int Side = 96;
    private const int MostColours = 16;

    private ConcurrentDictionary<string, ArtworkPalette> _cache = new();

    /// <summary>
    /// Forgets the colours read so far.
    /// </summary>
    public void Clear() => Interlocked.Exchange(ref _cache, new());

    /// <inheritdoc />
    public Task<ArtworkPalette> ReadAsync(string artworkId, Func<Stream> openImage, CancellationToken cancellationToken) => Task.Run(() =>
    {
        try
        {
            return _cache.GetOrAdd(artworkId, _ => Read(openImage));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Artwork is unavailable for palette extraction.");
            return new ArtworkPalette();
        }
    }, cancellationToken);

    private static ArtworkPalette Read(Func<Stream> open)
    {
        using var stream = open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        using var bitmap = SkiaPictures.Decode(bytes.ToArray(), Side);
        return bitmap is null ? new() : Of(bitmap.Pixels);
    }

    /// <summary>
    /// Finds the main colours of a picture.
    /// </summary>
    /// <param name="pixels">
    /// Its pixels.
    /// </param>
    /// <returns>
    /// The colours with their shares.
    /// </returns>
    internal static ArtworkPalette Of(IReadOnlyCollection<SKColor> pixels)
    {
        // Pixels that differ only a little fall into one box; the colour of a box is the mean of its pixels.
        var boxes = pixels.GroupBy(pixel => (pixel.Red >> 4) << 8 | (pixel.Green >> 4) << 4 | pixel.Blue >> 4)
            .Select(box => (Red: box.Average(p => p.Red), Green: box.Average(p => p.Green), Blue: box.Average(p => p.Blue), Count: box.Count()))
            .OrderByDescending(box => box.Count).ToList();
        var merged = new List<(double Red, double Green, double Blue, int Count)>();
        foreach (var box in boxes)
        {
            var near = merged.FindIndex(other => Math.Abs(other.Red - box.Red) + Math.Abs(other.Green - box.Green) + Math.Abs(other.Blue - box.Blue) < 48);
            if (near >= 0)
                merged[near] = merged[near] with { Count = merged[near].Count + box.Count };
            else
                merged.Add(box);
        }

        var swatches = merged.OrderByDescending(colour => colour.Count).Take(MostColours)
            .Select(colour => (Swatch: new Swatch(new(colour.Red / 255, colour.Green / 255, colour.Blue / 255), (double)colour.Count / pixels.Count),
                Look: Look(colour.Red / 255, colour.Green / 255, colour.Blue / 255))).ToList();
        // The same bounds as in the palette of the phone: a middle lightness, and a strong or a weak saturation.
        Swatch? Best(Func<double, bool> saturation) => swatches.Where(s => s.Look.Lightness is >= 0.3 and <= 0.7 && saturation(s.Look.Saturation))
            .OrderByDescending(s => s.Swatch.Share * (0.5 + s.Look.Saturation)).Select(s => s.Swatch).FirstOrDefault();
        return new(Best(value => value >= 0.35), Best(value => value <= 0.4), swatches.FirstOrDefault().Swatch) { Swatches = [.. swatches.Select(s => s.Swatch)] };
    }

    private static (double Saturation, double Lightness) Look(double red, double green, double blue)
    {
        var most = Math.Max(red, Math.Max(green, blue));
        var least = Math.Min(red, Math.Min(green, blue));
        var lightness = (most + least) / 2;
        return (most - least < 0.0001 ? 0 : (most - least) / (1 - Math.Abs(2 * lightness - 1)), lightness);
    }
}

/// <summary>
/// The decoding both share.
/// </summary>
internal static class SkiaPictures
{
    /// <summary>
    /// Decodes a picture no larger than asked.
    /// </summary>
    /// <param name="image">
    /// The bytes of the file.
    /// </param>
    /// <param name="longSide">
    /// The longest side of the result; a smaller picture is not enlarged.
    /// </param>
    /// <returns>
    /// The picture, or <c>null</c> when it cannot be decoded.
    /// </returns>
    public static SKBitmap? Decode(byte[] image, int longSide)
    {
        var decoded = SKBitmap.Decode(image);
        if (decoded is null)
            return null;
        var scale = (double)longSide / Math.Max(decoded.Width, decoded.Height);
        if (scale >= 1)
            return decoded;
        using (decoded)
        {
            return decoded.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(decoded.Width * scale)), Math.Max(1, (int)Math.Round(decoded.Height * scale))),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
    }
}
