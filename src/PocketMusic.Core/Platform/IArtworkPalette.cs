using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Extracts representative colors and their coverage from an artwork stream.
/// </summary>
public interface IArtworkPalette
{
    /// <summary>
    /// Reads or retrieves the cached palette for the given artwork identifier.
    /// </summary>
    Task<ArtworkPalette> ReadAsync(string artworkId, Func<Stream> openImage, CancellationToken cancellationToken);
}
