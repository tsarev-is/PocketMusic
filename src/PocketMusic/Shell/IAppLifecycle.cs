namespace PocketMusic.Shell;

/// <summary>
/// The app's place among the phone's tasks.
/// </summary>
public interface IAppLifecycle
{
    /// <summary>
    /// Moves the app to the background; the process and the playback service live on.
    /// </summary>
    void MoveToBack();
}
