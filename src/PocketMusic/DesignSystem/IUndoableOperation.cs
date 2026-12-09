namespace PocketMusic.DesignSystem;

/// <summary>
/// Reverses the operation associated with a transient message.
/// </summary>
public interface IUndoableOperation
{
    /// <summary>
    /// Restores the state before the associated operation.
    /// </summary>
    void Undo();
}
