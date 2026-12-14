namespace PocketMusic.Core.Playback;

/// <summary>
/// Coalesces changes for 250 ms from the first request and serializes renders. No timer runs while idle.
/// </summary>
/// <param name="clock">
/// Time source for the coalescing interval.
/// </param>
/// <param name="render">
/// Draws the latest live state, or reads the saved queue when given null.
/// </param>
/// <param name="reportFailure">
/// Reports failures even when a background update has no caller waiting for it.
/// </param>
public sealed class WidgetUpdates(TimeProvider clock, Func<WidgetState?, Task> render, Action<Exception>? reportFailure = null)
{
    private readonly Lock _gate = new();
    private WidgetState? _live;
    private Task _running = Task.CompletedTask;
    private bool _scheduled;

    /// <summary>
    /// Schedules a render when the visible selection changes. A failed render may be retried with the same state.
    /// </summary>
    /// <param name="state">
    /// The latest live selection, or null when the playback service stops.
    /// </param>
    /// <returns>
    /// The task for the batch containing this update.
    /// </returns>
    public Task UpdateAsync(WidgetState? state)
    {
        lock (_gate)
        {
            if (_live == state && !_running.IsFaulted && !_running.IsCanceled)
                return _running;
            _live = state;
            return Schedule();
        }
    }

    /// <summary>
    /// Requests a render even when the selection has not changed, for example when a widget is added.
    /// </summary>
    /// <returns>
    /// The task for the batch containing this refresh.
    /// </returns>
    public Task RefreshAsync()
    {
        lock (_gate)
            return Schedule();
    }

    private Task Schedule()
    {
        if (!_scheduled)
        {
            _scheduled = true;
            _running = RunAsync(_running);
            // Observe each batch once, leaving the task faulted so an identical update can retry it.
            if (reportFailure is not null)
                _ = _running.ContinueWith(t => reportFailure(t.Exception!.GetBaseException()),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        return _running;
    }

    private async Task RunAsync(Task previous)
    {
        // Each batch reports its own failure to its callers. A later batch only waits for it to finish.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Delay(TimeSpan.FromMilliseconds(250), clock).ConfigureAwait(false);
        WidgetState? state;
        lock (_gate)
        {
            _scheduled = false;
            state = _live;
        }

        await render(state).ConfigureAwait(false);
    }
}
