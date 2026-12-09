namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Contains the vibrant, muted and dominant candidates extracted from an image.
/// </summary>
public sealed record ArtworkPalette(Swatch? Vibrant = null, Swatch? Muted = null, Swatch? Dominant = null);
