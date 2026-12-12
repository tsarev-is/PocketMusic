namespace PocketMusic.Core.Playback;

/// <summary>
/// Gathers the notices of one change of the audio route into one reading, at a fixed delay after the first notice: later notices
/// of the same burst never push the reading back, so a new output is applied within the delay.
/// </summary>
public sealed class RouteRefreshGate
{
    private bool _pending;

    /// <summary>
    /// The wait after the first notice of a burst.
    /// </summary>
    public static TimeSpan Delay { get; } = TimeSpan.FromMilliseconds(EqualizerTuning.RouteDelayMs);

    /// <summary>
    /// Records a notice.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the caller schedules the reading after <see cref="Delay"/>; <see langword="false"/> when one is already scheduled.
    /// </returns>
    public bool Notice()
    {
        if (_pending)
            return false;
        _pending = true;
        return true;
    }

    /// <summary>
    /// Records that the scheduled reading runs now; a later notice schedules a new one.
    /// </summary>
    public void Reading() => _pending = false;

    /// <summary>
    /// Forgets a scheduled reading that was cancelled.
    /// </summary>
    public void Cancel() => _pending = false;
}
