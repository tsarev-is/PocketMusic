namespace PocketMusic.Core.Platform;

/// <summary>
/// Scales a cover image down to a JPEG thumbnail.
/// </summary>
public interface IThumbnailRenderer
{
    /// <summary>
    /// Decodes <paramref name="image"/>, scales it so that its longer side is <paramref name="longSide"/> pixels and writes a JPEG.
    /// </summary>
    /// <param name="image">
    /// Encoded image bytes (JPEG or PNG).
    /// </param>
    /// <param name="longSide">
    /// Length of the longer side of the thumbnail in pixels.
    /// </param>
    /// <param name="targetPath">
    /// File the thumbnail is written to.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the image does not decode; nothing is written then.
    /// </returns>
    bool TryRender(byte[] image, int longSide, string targetPath);
}
