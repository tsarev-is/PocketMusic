using PocketMusic.Shell;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Moves the task to the background, as the system does on «назад» from the root of «Главная»; the music keeps playing.
/// </summary>
public sealed class AndroidAppLifecycle : IAppLifecycle
{
    /// <inheritdoc />
    public void MoveToBack()
    {
        MainActivity.Current?.MoveTaskToBack(true);
    }
}
