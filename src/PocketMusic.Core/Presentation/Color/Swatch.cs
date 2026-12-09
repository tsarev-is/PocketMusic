namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Pairs a representative artwork color with the fraction of pixels it covers.
/// </summary>
public sealed record Swatch(Rgb Color, double Share);
