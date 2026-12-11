namespace PocketMusic.Settings;

/// <summary>
/// Coalesces library notifications on the UI thread until the current burst settles.
/// </summary>
internal sealed class SettingsRefreshDelay(TimeProvider clock)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
    private CancellationTokenSource? _pending;

    /// <summary>
    /// Whether a refresh waits for the burst to settle.
    /// </summary>
    internal bool Pending => _pending is not null;

    internal void Schedule(Action refresh)
    {
        Cancel();
        _pending = new CancellationTokenSource();
        _ = RunAsync(_pending, refresh);
    }

    internal void Cancel()
    {
        var pending = _pending;
        _pending = null;
        if (pending is null) return;
        pending.Cancel();
        pending.Dispose();
    }

    private async Task RunAsync(CancellationTokenSource pending, Action refresh)
    {
        try { await Task.Delay(Interval, clock, pending.Token); }
        catch (OperationCanceledException) { return; }
        if (_pending != pending) return;
        _pending = null;
        pending.Dispose();
        refresh();
    }
}
