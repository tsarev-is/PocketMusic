namespace PocketMusic.Core.Platform;

/// <summary>
/// Converts scalable text sizes to device-independent pixels using the platform font settings.
/// </summary>
public interface IFontScale
{
    /// <summary>
    /// Gets the platform font scale used for layout breakpoints.
    /// </summary>
    double Scale { get; }

    /// <summary>
    /// Converts scaled pixels with the platform font scaling curve.
    /// </summary>
    double ToDip(float sp);
}
