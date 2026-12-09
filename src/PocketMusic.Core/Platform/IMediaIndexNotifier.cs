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

/// <summary>
/// A notifier that reports whether the system finished the scan, so that a lost request can be repeated.
/// </summary>
public interface IAcknowledgedMediaIndexNotifier : IMediaIndexNotifier
{
    /// <summary>
    /// Asks the system to rescan the paths and waits for its answer.
    /// </summary>
    /// <param name="paths">
    /// Absolute paths of changed files.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the system reported the scan as done, <see langword="false"/> when it did not in time.
    /// </returns>
    Task<bool> NotifyChangedAsync(IReadOnlyList<string> paths);
}
