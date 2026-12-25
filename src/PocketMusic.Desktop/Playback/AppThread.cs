using Avalonia.Threading;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The thread the queue lives on.
/// </summary>
internal interface IAppThread
{
    /// <summary>
    /// Whether the caller is on it.
    /// </summary>
    bool IsCurrent { get; }

    /// <summary>
    /// Runs an action on it later.
    /// </summary>
    /// <param name="action">
    /// The action.
    /// </param>
    void Post(Action action);

    /// <summary>
    /// Runs an action on it after a delay.
    /// </summary>
    /// <param name="delay">
    /// The delay.
    /// </param>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <returns>
    /// Cancels the action.
    /// </returns>
    IDisposable After(TimeSpan delay, Action action);
}

/// <summary>
/// The thread of the interface.
/// </summary>
internal sealed class InterfaceThread : IAppThread
{
    /// <inheritdoc />
    public bool IsCurrent => Dispatcher.UIThread.CheckAccess();

    /// <inheritdoc />
    public void Post(Action action) => Dispatcher.UIThread.Post(action);

    /// <inheritdoc />
    public IDisposable After(TimeSpan delay, Action action) => DispatcherTimer.RunOnce(action, delay);
}
