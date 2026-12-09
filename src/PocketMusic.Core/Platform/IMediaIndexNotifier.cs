namespace PocketMusic.Core.Platform;

/// <summary>
/// Tells the system media index about files the app removed or added, so that other players see the change.
/// </summary>
public interface IMediaIndexNotifier
{
    /// <summary>
    /// Asks the system to rescan the given paths.
    /// </summary>
    /// <param name="paths">
    /// Absolute paths of changed or deleted files.
    /// </param>
    void NotifyChanged(IReadOnlyList<string> paths);
}
