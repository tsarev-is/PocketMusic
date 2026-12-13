namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Carries a blurred PNG thumbnail and the scrim opacities for its text zones.
/// </summary>
public sealed record BackgroundFrame(byte[] Png, double TopScrim, double BottomScrim);
