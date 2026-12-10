using System.Numerics;
using System.Security.Cryptography;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using SkiaSharp;

namespace PocketMusic.Core.Metadata.CoverArt;

internal sealed record CoverImageFacts(string Sha256, string PerceptualHash, string Mime, int Width, int Height)
{
    internal int Side => Math.Min(Width, Height);
    internal string Extension => Mime switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => ".jpg",
    };

    internal static CoverImageFacts? Read(byte[] bytes, int minimumSide, bool requireSquare = true)
    {
        if (bytes.LongLength > AlbumCoverPublisher.MaxCoverBytes ||
            ImageProbe.TryRead(bytes) is not { } image ||
            (long)image.Width * image.Height > AlbumCoverPublisher.MaxCoverPixels ||
            Math.Min(image.Width, image.Height) < minimumSide ||
            requireSquare && Math.Abs(image.Width - image.Height) * 100L > Math.Max(image.Width, image.Height) * 3L ||
            !CoverArtClient.IsComplete(bytes, image.Mime))
            return null;

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width != image.Width || codec.Info.Height != image.Height)
            return null;

        using var sample = new SKBitmap(32, 32);
        var decoded = image.Mime == "image/png" ? SamplePng(codec, sample) : SampleScaled(codec, sample);
        return decoded ? new(ContentHash(bytes), Hash(sample), image.Mime, image.Width, image.Height) : null;
    }

    internal static string ContentHash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool SampleScaled(SKCodec codec, SKBitmap sample)
    {
        var scale = Math.Min(1f, 64f / Math.Max(codec.Info.Width, codec.Info.Height));
        var size = codec.GetScaledDimensions(scale);
        using var decoded = new SKBitmap(codec.Info.WithSize(size.Width, size.Height));
        return codec.GetPixels(decoded.Info, decoded.GetPixels()) == SKCodecResult.Success &&
            decoded.ScalePixels(sample, new SKSamplingOptions(SKFilterMode.Linear));
    }

    private static bool SamplePng(SKCodec codec, SKBitmap sample)
    {
        // PNG has no native scaled decode. Decode vertical subsets into a bounded buffer and keep only sample pixels.
        var info = codec.Info.WithColorType(SKColorType.Bgra8888).WithAlphaType(SKAlphaType.Premul);
        var rowsPerPass = Math.Max(1, Math.Min((info.Height + 3) / 4, (16 * 1024 * 1024) / info.RowBytes));
        using var stripe = new SKBitmap(info.WithSize(info.Width, rowsPerPass));
        for (var y = 0; y < sample.Height;)
        {
            var top = SampleCoordinate(y, info.Height);
            var bottom = Math.Min(top + rowsPerPass, info.Height);
            var subset = new SKRectI(0, top, info.Width, bottom);
            if (codec.StartIncrementalDecode(info, stripe.GetPixels(), stripe.RowBytes, new SKCodecOptions(subset)) != SKCodecResult.Success ||
                codec.IncrementalDecode(out _) != SKCodecResult.Success)
                return false;

            for (; y < sample.Height && SampleCoordinate(y, info.Height) < bottom; y++)
            for (var x = 0; x < sample.Width; x++)
                sample.SetPixel(x, y, stripe.GetPixel(SampleCoordinate(x, info.Width), SampleCoordinate(y, info.Height) - top));
        }

        return true;
    }

    private static int SampleCoordinate(int sample, int length) => (int)((2L * sample + 1) * length / 64);

    internal static bool Similar(string? first, string? second) =>
        first is not null && second is not null &&
        BitOperations.PopCount(Convert.ToUInt64(first, 16) ^ Convert.ToUInt64(second, 16)) <= 6;

    private static string Hash(SKBitmap image)
    {
        // Low-frequency DCT coefficients describe the image independently of its resolution.
        var coefficients = new double[64];
        var pixels = image.Pixels;
        for (var v = 0; v < 8; v++)
        for (var u = 0; u < 8; u++)
        {
            double coefficient = 0;
            for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
            {
                var pixel = pixels[y * 32 + x];
                var luminance = .299 * pixel.Red + .587 * pixel.Green + .114 * pixel.Blue;
                coefficient += luminance * Cosines[u, x] * Cosines[v, y];
            }

            coefficients[v * 8 + u] = Math.Round(coefficient, 3);
        }

        var median = coefficients.Skip(1).Order().ElementAt(31);
        ulong hash = 0;
        for (var i = 1; i < coefficients.Length; i++)
            if (coefficients[i] > median)
                hash |= 1UL << i;
        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static readonly double[,] Cosines = BuildCosines();

    private static double[,] BuildCosines()
    {
        var result = new double[8, 32];
        for (var frequency = 0; frequency < 8; frequency++)
        for (var i = 0; i < 32; i++)
            result[frequency, i] = Math.Cos((2 * i + 1) * frequency * Math.PI / 64);
        return result;
    }
}
