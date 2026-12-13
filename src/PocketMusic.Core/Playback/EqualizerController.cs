using Microsoft.Extensions.Logging;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Keeps the effect of the equalizer playing the curve of the current output: follows the settings, the output and the control of the effect.
/// Every call and every posted update runs on the thread of the playback service.
/// </summary>
public sealed class EqualizerController : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IEqualizerEffect _effect;
    private readonly EqualizerStatus _status;
    private readonly Action<Action> _post;
    private readonly ILogger _logger;
    private OutputKind _output;
    private EqualizerCurve? _applied;
    private bool _open;
    private bool _started;
    private bool _unavailable;
    private bool _disposed;

    /// <summary>
    /// Creates the controller for the speaker; it touches the effect only after <see cref="Start"/>.
    /// </summary>
    /// <param name="settings">
    /// The settings <c>playback.eq.*</c>.
    /// </param>
    /// <param name="effect">
    /// The effect on the session of the player.
    /// </param>
    /// <param name="status">
    /// Where the screen «Эквалайзер» reads the availability and the output.
    /// </param>
    /// <param name="post">
    /// Runs an update on the thread of the playback service.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public EqualizerController(ISettingsStore settings, IEqualizerEffect effect, EqualizerStatus status, Action<Action> post, ILogger logger)
    {
        _settings = settings;
        _effect = effect;
        _status = status;
        _post = post;
        _logger = logger;
    }

    /// <summary>
    /// The curve the effect plays now, or <see langword="null"/> while it plays none.
    /// </summary>
    public EqualizerCurve? Applied => _applied;

    /// <summary>
    /// Tries the effect once for the player and applies the curve of the output when the equalizer is on.
    /// </summary>
    public void Start()
    {
        if (_started || _disposed)
            return;
        _started = true;
        _status.ReportOutput(_output);
        _settings.Changed += OnSettingChanged;
        _effect.ControlRegained += OnControlRegained;
        if (!Open(EqualizerEffectResult.Done))
            return;
        _status.Report(EqualizerAvailability.Available);
        // The effect is kept only while the equalizer is on: with the equalizer off the start only learns whether it is there.
        if (!_settings.Get(EqualizerSettings.Enabled))
            Release();
        else
            Refresh(force: false);
    }

    /// <summary>
    /// Switches to the curve of a new output; before <see cref="Start"/> only records it.
    /// </summary>
    /// <param name="output">
    /// The output the music goes to now.
    /// </param>
    public void SetOutput(OutputKind output)
    {
        _output = output;
        _status.ReportOutput(output);
        if (_started)
            Refresh(force: false);
    }

    /// <summary>
    /// Releases the effect.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settings.Changed -= OnSettingChanged;
        _effect.ControlRegained -= OnControlRegained;
        Release();
    }

    private void OnSettingChanged(string key)
    {
        if (EqualizerSettings.Names.Contains(key))
            _post(() => Refresh(force: false));
    }

    // Another app held the effect and may have changed its whole configuration (bands, stages): the effect is created again
    // with the configuration of the app and the curve of the owner.
    private void OnControlRegained() => _post(Reconfigure);

    private void Reconfigure()
    {
        if (_disposed || _unavailable || !_open)
            return;
        Release();
        if (EqualizerSettings.Effective(_settings, _output) is null || Open(EqualizerEffectResult.NoControl))
            Refresh(force: true);
    }

    private void Refresh(bool force)
    {
        if (_disposed || _unavailable)
            return;
        var curve = EqualizerSettings.Effective(_settings, _output);
        if (curve is null)
        {
            Release();
            return;
        }
        if (!_open && !Open(EqualizerEffectResult.Done))
            return;
        if (!force && curve.Equals(_applied))
            return;
        switch (_effect.Apply(curve))
        {
            case EqualizerEffectResult.Done:
                _applied = curve;
                break;
            case EqualizerEffectResult.NoControl:
                // For now another app holds the effect: the curve is set when control returns.
                _applied = null;
                break;
            default:
                MarkUnavailable("The equalizer effect refused the curve");
                break;
        }
    }

    // Opens the effect; «tolerated» is the result that still keeps it: control lost on a new player means unavailable,
    // control still held by another app after a return of control means waiting for the next return.
    private bool Open(EqualizerEffectResult tolerated)
    {
        var result = _effect.Open();
        if (result == EqualizerEffectResult.Done || result == tolerated)
        {
            _open = true;
            _applied = null;
            return result == EqualizerEffectResult.Done;
        }
        MarkUnavailable(result == EqualizerEffectResult.NoControl
            ? "Another app controls the equalizer effect" : "The equalizer effect is unavailable");
        return false;
    }

    private void Release()
    {
        if (!_open)
            return;
        _effect.Close();
        _open = false;
        _applied = null;
    }

    private void MarkUnavailable(string reason)
    {
        _logger.LogWarning("{Reason}; playback continues without it", reason);
        _effect.Close();
        _open = false;
        _applied = null;
        _unavailable = true;
        _status.Report(EqualizerAvailability.Unavailable);
    }
}
