namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Defines the chroma, coverage and contrast thresholds for artwork accents.
/// </summary>
public static class AccentTuning
{
    /// <summary>
    /// Perceptual chroma and pixel coverage limits for candidate swatches.
    /// </summary>
    public const double MaximumChroma = .14, GrayChroma = .03, MinimumShare = .05;
    // Leave room for display quantization and interpolation between adjacent keyframes.

    /// <summary>
    /// Target ratio including a margin for display quantization.
    /// </summary>
    public const double ContrastTarget = 4.60;
}
