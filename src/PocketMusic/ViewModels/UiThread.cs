using Avalonia.Threading;

namespace PocketMusic.ViewModels;

/// <summary>
/// Runs view model updates on the UI thread: library events arrive on any thread.
/// </summary>
internal static class UiThread
{
    /// <summary>
    /// Runs <paramref name="action"/> now when already on the UI thread, otherwise posts it.
    /// </summary>
    /// <param name="action">
    /// The update.
    /// </param>
    public static void Run(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>
    /// Always posts <paramref name="action"/> to the end of the UI queue, even from the UI thread, so it runs after what was posted
    /// before it.
    /// </summary>
    /// <param name="action">
    /// The update.
    /// </param>
    public static void Post(Action action)
    {
        Dispatcher.UIThread.Post(action);
    }
}
