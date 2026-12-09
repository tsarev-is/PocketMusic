namespace PocketMusic.ViewModels;

/// <summary>
/// Where «Открыть» of an import leads. The library screens provide the real one; until then nothing happens.
/// </summary>
public interface IImportNavigator
{
    /// <summary>
    /// Whether the host has a screen to open. While it does not, «Открыть» is not offered.
    /// </summary>
    bool CanOpen { get; }

    /// <summary>
    /// Opens the album when the tracks belong to one, otherwise «Недавно добавлено».
    /// </summary>
    /// <param name="trackIds">
    /// The tracks.
    /// </param>
    /// <param name="releaseIds">
    /// The editions the tracks belong to.
    /// </param>
    void OpenTracks(IReadOnlyList<long> trackIds, IReadOnlyList<long> releaseIds);
}

/// <summary>
/// The navigator of a host without library screens.
/// </summary>
public sealed class NoImportNavigator : IImportNavigator
{
    /// <inheritdoc />
    public bool CanOpen => false;

    /// <inheritdoc />
    public void OpenTracks(IReadOnlyList<long> trackIds, IReadOnlyList<long> releaseIds)
    {
    }
}
