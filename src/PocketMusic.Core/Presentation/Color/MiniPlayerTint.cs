namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// The background of the mini player: the first surface tinted with the accent.
/// </summary>
public static class MiniPlayerTint
{
    /// <summary>
    /// The share of the accent.
    /// </summary>
    public const double AccentShare = .12;

    /// <summary>
    /// Mixes the surface with the accent.
    /// </summary>
    /// <param name="surface">
    /// The colour of <c>surface1</c>.
    /// </param>
    /// <param name="accent">
    /// The accent.
    /// </param>
    /// <returns>
    /// The background.
    /// </returns>
    public static Rgb Of(Rgb surface, Rgb accent) => surface.Mix(accent, AccentShare);
}
