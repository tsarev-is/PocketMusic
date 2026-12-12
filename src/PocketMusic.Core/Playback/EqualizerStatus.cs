namespace PocketMusic.Core.Playback;

/// <summary>
/// Whether the system gives the app the effect of the equalizer.
/// </summary>
public enum EqualizerAvailability
{
    /// <summary>
    /// The playback service has not tried the effect yet.
    /// </summary>
    Unknown,

    /// <summary>
    /// The effect was created on the session of the player.
    /// </summary>
    Available,

    /// <summary>
    /// The effect could not be created or controlled: the music plays without it.
    /// </summary>
    Unavailable,
}

/// <summary>
/// What the effect did with a request.
/// </summary>
public enum EqualizerEffectResult
{
    /// <summary>
    /// The request took effect.
    /// </summary>
    Done,

    /// <summary>
    /// Another app holds the effect for now; the effect is kept and announces when control returns.
    /// </summary>
    NoControl,

    /// <summary>
    /// The system gives no effect, or the effect refused the request.
    /// </summary>
    Failed,
}

/// <summary>
/// The effect of the equalizer on the audio session of the player.
/// </summary>
public interface IEqualizerEffect
{
    /// <summary>
    /// Raised when control of the effect returns to the app after another app held it.
    /// </summary>
    event Action? ControlRegained;

    /// <summary>
    /// Creates the effect on the audio session of the player with its whole configuration, still without a curve.
    /// </summary>
    /// <returns>
    /// Whether the effect was created and is controlled by the app.
    /// </returns>
    EqualizerEffectResult Open();

    /// <summary>
    /// Plays with a curve: its bands, its input gain and the limiter, and enables the effect.
    /// </summary>
    /// <param name="curve">
    /// The curve.
    /// </param>
    /// <returns>
    /// Whether the curve took effect.
    /// </returns>
    EqualizerEffectResult Apply(EqualizerCurve curve);

    /// <summary>
    /// Releases the effect; the music plays without it.
    /// </summary>
    void Close();
}

/// <summary>
/// What the playback service knows of the equalizer, for the screen «Эквалайзер»: whether the effect is there and the current output.
/// </summary>
public sealed class EqualizerStatus
{
    private readonly Lock _lock = new();
    private EqualizerAvailability _availability;
    private OutputKind _output = OutputKind.Speaker;

    /// <summary>
    /// Raised after the availability or the output changed, on the thread that reported it.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether the effect is there.
    /// </summary>
    public EqualizerAvailability Availability
    {
        get
        {
            lock (_lock)
                return _availability;
        }
    }

    /// <summary>
    /// The output the music goes to now.
    /// </summary>
    public OutputKind Output
    {
        get
        {
            lock (_lock)
                return _output;
        }
    }

    /// <summary>
    /// Records whether the effect is there.
    /// </summary>
    /// <param name="availability">
    /// The availability.
    /// </param>
    public void Report(EqualizerAvailability availability)
    {
        lock (_lock)
        {
            if (_availability == availability)
                return;
            _availability = availability;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Records the current output.
    /// </summary>
    /// <param name="output">
    /// The output.
    /// </param>
    public void ReportOutput(OutputKind output)
    {
        lock (_lock)
        {
            if (_output == output)
                return;
            _output = output;
        }
        Changed?.Invoke();
    }
}
