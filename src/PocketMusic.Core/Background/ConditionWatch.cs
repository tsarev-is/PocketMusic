namespace PocketMusic.Core.Background;

/// <summary>
/// A condition during one piece of work: its token is cancelled as soon as the condition ends, and stays cancelled when it comes back.
/// </summary>
public sealed class ConditionWatch : IDisposable
{
    private readonly Func<bool> _holds;
    private readonly Action<Action> _leave;
    private readonly CancellationTokenSource _stop;

    /// <summary>
    /// Begins to watch.
    /// </summary>
    /// <param name="holds">
    /// Reads the condition. Any thread may ask.
    /// </param>
    /// <param name="follow">
    /// Subscribes to the changes of the condition.
    /// </param>
    /// <param name="leave">
    /// Takes the subscription back.
    /// </param>
    /// <param name="token">
    /// Ends the work for another reason.
    /// </param>
    internal ConditionWatch(Func<bool> holds, Action<Action> follow, Action<Action> leave, CancellationToken token)
    {
        (_holds, _leave) = (holds, leave);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        follow(Look);

        // What changed before the subscription is seen here.
        Look();
    }

    /// <summary>
    /// Cancelled when the condition has ended.
    /// </summary>
    public CancellationToken Token => _stop.Token;

    /// <summary>
    /// Whether the condition holds at this moment: a change may not have been told yet. One that has ended cancels the token. Any thread may ask.
    /// </summary>
    public bool Holds
    {
        get
        {
            Look();
            return !_stop.IsCancellationRequested;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _leave(Look);
        _stop.Dispose();
    }

    private void Look()
    {
        if (_holds())
        {
            return;
        }

        try
        {
            // Away from the caller: it may be the thread of the screen, and what is cancelled closes connections.
            _ = _stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The work has ended at the same moment.
        }
    }
}
