using Avalonia;

namespace PocketMusic.ViewModels;

/// <summary>
/// Runs view model updates on the UI thread: library events arrive on any thread.
/// </summary>
internal static class UiThread
{
    private static readonly List<Action> Pending = [];

    private static int _ready = 1;

    /// <summary>
    /// Holds UI updates until <see cref="MarkReady"/>. Android starts library reads before Avalonia has chosen its UI thread;
    /// touching the dispatcher from those reads would bind it to a worker.
    /// </summary>
    public static void HoldUntilReady()
    {
        Volatile.Write(ref _ready, 0);
    }

    /// <summary>
    /// Runs the updates that waited, on the caller. The caller is the UI thread, after Avalonia has claimed it.
    /// </summary>
    public static void MarkReady()
    {
        Action[] pending;
        lock (Pending)
        {
            Volatile.Write(ref _ready, 1);
            pending = Pending.ToArray();
            Pending.Clear();
        }

        foreach (var action in pending)
        {
            Run(action);
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> now when already on the UI thread, otherwise posts it.
    /// </summary>
    /// <param name="action">
    /// The update.
    /// </param>
    public static void Run(Action action)
    {
        if (QueueUntilReady(action))
        {
            return;
        }

        // The global dispatcher is lazily created by its first caller. Use the dispatcher
        // owned by the application, including when a headless application is being reset.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Post(action);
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
        if (QueueUntilReady(action))
        {
            return;
        }

        if (Application.Current?.Dispatcher is { } dispatcher)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private static bool QueueUntilReady(Action action)
    {
        if (Volatile.Read(ref _ready) != 0)
        {
            return false;
        }

        lock (Pending)
        {
            if (Volatile.Read(ref _ready) != 0)
            {
                return false;
            }

            Pending.Add(action);
            return true;
        }
    }
}
