namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Describes a contextual command, its availability and its optional result message.
/// </summary>
public sealed record MenuAction(string Label, string Glyph, Func<SnackbarMessage?> Execute,
    bool IsApplicable = true, bool IsDestructive = false);
