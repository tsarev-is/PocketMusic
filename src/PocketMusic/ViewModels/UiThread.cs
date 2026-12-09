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
}
