using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Schedules transient messages and gives the latest undoable operation priority.
/// </summary>
public sealed class SnackbarQueue(TimeProvider clock, IAccessibilityTimeouts timeouts) : IDisposable
{
    private readonly object gate = new();
    private readonly LinkedList<SnackbarMessage> waiting = new();
    private ITimer? timer;
    private long generation;
    private SnackbarMessage? current;

    /// <summary>
    /// Gets the message currently available for display and activation.
    /// </summary>
    public SnackbarMessage? Current { get { lock (gate) return current; } }

    /// <summary>
    /// Raised when the visible message changes, including when its timer expires.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Displays or queues a message, suspending visible information for an undo operation.
    /// </summary>
    public void Show(SnackbarMessage message)
    {
        lock (gate)
        {
            if (current != null && message.Operation == null)
            {
                // The same words again (a button that fails, pressed several times) would stand in line behind themselves.
                if (message.Action == null && (waiting.Last?.Value ?? current) is { Operation: null, Action: null } last && last.Text == message.Text)
                    return;
                waiting.AddLast(message);
                return;
            }
            if (current is { Operation: null }) waiting.AddFirst(current);
            (current?.Operation as IDisposable)?.Dispose();
            Display(message);
        }
        Changed?.Invoke();
    }

    private void Display(SnackbarMessage? message)
    {
        long version = ++generation;
        timer?.Dispose();
        timer = null;
        current = message;
        if (message == null) return;
        var normal = TimeSpan.FromSeconds(message.IsLong ? 8 : message.Operation == null ? 3 : message.Action == null ? 5 : 8);
        var extended = timeouts.Recommended(normal);
        timer = clock.CreateTimer(_ =>
        {
            lock (gate)
            {
                if (generation != version) return;
                (current?.Operation as IDisposable)?.Dispose();
                DisplayNext();
            }
            Changed?.Invoke();
        }, null, extended > normal ? extended : normal, Timeout.InfiniteTimeSpan);
    }

    private void DisplayNext()
    {
        var next = waiting.First;
        if (next != null) waiting.RemoveFirst();
        Display(next?.Value);
    }

    /// <summary>
    /// Advances the queue if the supplied message is still current.
    /// </summary>
    public void Dismiss(SnackbarMessage message) => Finish(message, false);

    /// <summary>
    /// Runs the current message's action once and advances the queue; of an undoable message it is the undo.
    /// </summary>
    public void Activate(SnackbarMessage message) => Finish(message, true);

    /// <summary>
    /// Runs the action an undoable message offers beside its undo, and advances the queue.
    /// </summary>
    public void ActivateOffer(SnackbarMessage message)
    {
        if (Finish(message, false)) message.Action?.Invoke();
    }

    // Whether the message was still the current one.
    private bool Finish(SnackbarMessage message, bool activate)
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, message)) return false;
            if (!activate) (message.Operation as IDisposable)?.Dispose();
            DisplayNext();
        }
        Changed?.Invoke();
        if (!activate) return true;
        if (message.Operation != null) message.Operation.Undo();
        else message.Action?.Invoke();
        return true;
    }

    /// <summary>
    /// Clears pending messages and cancels the active deadline.
    /// </summary>
    public void Dispose()
    {
        lock (gate) { (current?.Operation as IDisposable)?.Dispose(); waiting.Clear(); Display(null); }
    }
}
