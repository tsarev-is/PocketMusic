namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// The mode «Не учитывать эту сессию»: listens stay in the history, but do not change the taste and the metrics. It lasts until the
/// playback stops (also when the queue ends) or no music sounds for two hours, and lives in memory only: the end of the process ends it.
/// </summary>
/// <param name="clock">
/// The clock of the journal.
/// </param>
public sealed class ExcludedSession(TimeProvider clock) : IDisposable
{
    /// <summary>
    /// The mode ends after this time without music.
    /// </summary>
    public static readonly TimeSpan Silence = TimeSpan.FromHours(2);

    private readonly Lock _gate = new();
    private ITimer? _timer;
    private long _lastSound;
    private bool _active;

    /// <summary>
    /// Raised when the mode is switched on or off, on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether the mode is on.
    /// </summary>
    public bool IsActive
    {
        get
        {
            CheckSilence();
            lock (_gate)
            {
                return _active;
            }
        }
    }

    /// <summary>
    /// Switches the mode by the owner's choice.
    /// </summary>
    /// <param name="on">
    /// The new state.
    /// </param>
    public void Set(bool on)
    {
        lock (_gate)
        {
            if (_active == on)
            {
                return;
            }

            _active = on;
            _lastSound = clock.GetTimestamp();
            _timer?.Dispose();

            // The label on the screen goes away on time even when nothing else asks for the state.
            _timer = on ? clock.CreateTimer(_ => CheckSilence(), null, Silence, TimeSpan.FromMinutes(1)) : null;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Music sounds now.
    /// </summary>
    internal void Sounded()
    {
        CheckSilence();
        lock (_gate)
        {
            _lastSound = clock.GetTimestamp();
        }
    }

    /// <summary>
    /// The playback stopped: the owner or the sleep timer stopped it, the queue ended, or the system took the player away.
    /// </summary>
    public void Stopped() => Set(false);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void CheckSilence()
    {
        bool over;
        lock (_gate)
        {
            over = _active && clock.GetElapsedTime(_lastSound) >= Silence;
        }

        if (over)
        {
            Set(false);
        }
    }
}
