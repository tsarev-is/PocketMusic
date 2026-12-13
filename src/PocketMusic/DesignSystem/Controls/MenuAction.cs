namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Describes a contextual command, its availability and its optional result message.
/// </summary>
/// <param name="Label">
/// The text of the row.
/// </param>
/// <param name="Glyph">
/// The icon of the row.
/// </param>
/// <param name="Execute">
/// The command; a message it returns is shown in the snackbar.
/// </param>
/// <param name="IsApplicable">
/// Whether the row is shown.
/// </param>
/// <param name="IsDestructive">
/// Whether the row stands last and in the error colour.
/// </param>
/// <param name="State">
/// The state of a command that switches something, spoken after its label.
/// </param>
/// <param name="IsMuted">
/// Whether the row looks unavailable and yet can be pressed: the press tells why, and <paramref name="State"/> says it to TalkBack.
/// </param>
public sealed record MenuAction(string Label, string Glyph, Func<SnackbarMessage?> Execute,
    bool IsApplicable = true, bool IsDestructive = false, string? State = null, bool IsMuted = false);
