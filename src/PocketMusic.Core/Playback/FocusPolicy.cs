namespace PocketMusic.Core.Playback;

/// <summary>
/// Tracks the time allowed for automatic resumption after transient focus loss.
/// </summary>
public sealed class FocusPolicy(TimeProvider clock)
{
    private long? _suppressedAt;

    public void Observe(bool wantsPlayback, bool transientLoss)
    {
        if (!wantsPlayback)
            _suppressedAt = null;
        else if (transientLoss)
            _suppressedAt ??= clock.GetTimestamp();
        else
            _suppressedAt = null;
    }

    public bool MustPause => _suppressedAt is { } start &&
        clock.GetElapsedTime(start) > PlaybackTuning.FocusTimeout;
}
