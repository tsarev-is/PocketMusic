namespace PocketMusic.DesignSystem;

/// <summary>
/// Describes an informational, actionable or undoable transient message. An undoable one may offer an action too, on a row of its own.
/// </summary>
public sealed record SnackbarMessage(string Text, IUndoableOperation? Operation = null,
    string? ActionLabel = null, Action? Action = null)
{
    /// <summary>
    /// Whether it asks for a decision and stays long enough to be read and thought over.
    /// </summary>
    public bool IsLong { get; init; }
}
