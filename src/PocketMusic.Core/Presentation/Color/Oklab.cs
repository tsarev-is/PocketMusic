namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Represents Cartesian OKLab coordinates for perceptual interpolation.
/// </summary>
public readonly record struct Oklab(double L, double A, double B)
{
    /// <summary>
    /// Converts the perceptual coordinates to sRGB channels.
    /// </summary>
    public Rgb ToRgb() => Rgb.FromLab(this);

    /// <summary>
    /// Gets the equivalent cylindrical coordinates with hue in radians.
    /// </summary>
    public Oklch Polar => new(L, Math.Sqrt(A * A + B * B), Math.Atan2(B, A));

    /// <summary>
    /// Interpolates perceptual lightness and chromatic coordinates.
    /// </summary>
    public Oklab Mix(Oklab other, double t) => new(L + (other.L - L) * t, A + (other.A - A) * t, B + (other.B - B) * t);
}
