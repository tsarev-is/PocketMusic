namespace PocketMusic.DesignSystem;

/// <summary>
/// Describes an informational, actionable or undoable transient message.
/// </summary>
public sealed record SnackbarMessage(string Text, IUndoableOperation? Operation = null,
    string? ActionLabel = null, Action? Action = null);
