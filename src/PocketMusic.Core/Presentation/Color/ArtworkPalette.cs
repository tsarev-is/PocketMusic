namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Contains the vibrant, muted and dominant candidates extracted from an image.
/// </summary>
public sealed record ArtworkPalette(Swatch? Vibrant = null, Swatch? Muted = null, Swatch? Dominant = null)
{
    /// <summary>
    /// Gets every color found in the image, also the dark ones that make no accent; empty when the source knows only the three candidates.
    /// </summary>
    public IReadOnlyList<Swatch> Swatches { get; init; } = [];
}
