using Android.Media.Audiofx;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The equalizer on <see cref="DynamicsProcessing"/> of the audio session of the player: ten bands before the limiter, no offload.
/// Created, changed and released on the main thread of the playback service.
/// </summary>
/// <remarks>
/// Enabling or releasing the effect changes the delay of the output by its frame: during playback the output fades out first,
/// switches while silent and fades back in once the effect has filled its frame.
/// </remarks>
internal sealed class EqualizerEffect : IEqualizerEffect, IDisposable
{
    private const int Channels = 2;
    private const int Priority = 0;
    private readonly int _audioSession;
    private readonly Handler _handler;
    private readonly Func<bool> _isPlaying;
    private readonly Action<float> _fade;
    private readonly Action<double> _sourceCeiling;
    private readonly ILogger _log;
    private readonly List<Java.Lang.Runnable> _steps = [];
    private DynamicsProcessing? _effect;
    private ControlListener? _control;
    private float[]? _bands;
    private decimal _inputGain;
    private bool _enabled;

    /// <summary>
    /// Creates the effect for a session; nothing is created before <see cref="Open"/>.
    /// </summary>
    /// <param name="audioSession">
    /// The audio session of the player; 0 or less when the system gave none.
    /// </param>
    /// <param name="handler">
    /// The main thread of the service, for the steps of a switch.
    /// </param>
    /// <param name="isPlaying">
    /// Whether the music plays, so that a switch fades.
    /// </param>
    /// <param name="fade">
    /// Sets the transition gain of the player, from 0 to 1.
    /// </param>
    /// <param name="sourceCeiling">
    /// Sets the sample-peak ceiling of the source, dBFS, or NaN to switch it off.
    /// </param>
    /// <param name="log">
    /// Logger.
    /// </param>
    public EqualizerEffect(int audioSession, Handler handler, Func<bool> isPlaying, Action<float> fade, Action<double> sourceCeiling, ILogger log)
    {
        _audioSession = audioSession;
        _handler = handler;
        _isPlaying = isPlaying;
        _fade = fade;
        _sourceCeiling = sourceCeiling;
        _log = log;
    }

    /// <inheritdoc />
    public event Action? ControlRegained;

    /// <inheritdoc />
    public EqualizerEffectResult Open()
    {
        // A release that still fades out goes on: the new effect fades in over it.
        if (_effect is not null)
            Close();
        // Session 0 is the global output mix: the equalizer never goes there.
        if (_audioSession <= 0)
        {
            _log.LogWarning("The player has no audio session of its own; the equalizer is unavailable");
            return EqualizerEffectResult.Failed;
        }
        DynamicsProcessing? effect = null;
        try
        {
            using var builder = new DynamicsProcessing.Config.Builder((int)VariantType.FavorFrequencyResolution, Channels,
                true, EqualizerCurve.BandCount, false, 0, false, 0, true);
            builder.SetPreferredFrameDuration(EqualizerTuning.FrameDurationMs);
            using var eq = new DynamicsProcessing.Eq(true, true, EqualizerCurve.BandCount);
            for (var i = 0; i < EqualizerCurve.BandCount; i++)
            {
                using var band = Band(i, 0);
                eq.SetBand(i, band);
            }
            using var limiter = Limiter();
            builder.SetPreEqAllChannelsTo(eq);
            builder.SetLimiterAllChannelsTo(limiter);
            builder.SetInputGainAllChannelsTo(0);
            using var config = builder.Build();
            effect = new DynamicsProcessing(Priority, _audioSession, config);
            effect.SetControlStatusListener(_control ??= new ControlListener(this));
            _effect = effect;
            _bands = null;
            _inputGain = 0;
            _enabled = false;
            if (effect.HasControl)
                return EqualizerEffectResult.Done;
            _log.LogWarning("Another app controls the dynamics processing of session {Session}", _audioSession);
            return EqualizerEffectResult.NoControl;
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogWarning(exception, "Dynamics processing is unavailable for session {Session}", _audioSession);
            if (effect is not null && _effect is null)
            {
                effect.Release();
                effect.Dispose();
            }
            return EqualizerEffectResult.Failed;
        }
    }

    /// <inheritdoc />
    public EqualizerEffectResult Apply(EqualizerCurve curve)
    {
        if (_effect is not { } effect)
            return EqualizerEffectResult.Failed;
        if (!effect.HasControl)
            return EqualizerEffectResult.NoControl;
        try
        {
            // The level goes down before a band goes up and up only after the bands went down: no step of the change clips.
            // Only the bands that changed are sent, so a dragged slider costs one call.
            var lowerFirst = curve.InputGain < _inputGain;
            if (lowerFirst)
                effect.SetInputGainAllChannelsTo((float)curve.InputGain);
            var bands = _bands ?? new float[EqualizerCurve.BandCount];
            for (var i = 0; i < EqualizerCurve.BandCount; i++)
            {
                var gain = (float)curve.Bands[i];
                if (_bands is not null && bands[i] == gain)
                    continue;
                using var band = Band(i, curve.Bands[i]);
                effect.SetPreEqBandAllChannelsTo(i, band);
                bands[i] = gain;
            }
            _bands = bands;
            if (!lowerFirst && curve.InputGain != _inputGain)
                effect.SetInputGainAllChannelsTo((float)curve.InputGain);
            _inputGain = curve.InputGain;
            _sourceCeiling(EqualizerTuning.SourceCeilingDb);
            if (!_enabled)
            {
                _enabled = true;
                if (!Switch(() => Enable(effect)))
                    return Enable(effect) ? EqualizerEffectResult.Done : EqualizerEffectResult.Failed;
            }
            return EqualizerEffectResult.Done;
        }
        catch (Java.Lang.RuntimeException exception)
        {
            // Control lost between the check and the write is temporary: the configuration is sent again when it returns.
            if (!effect.HasControl)
            {
                _bands = null;
                return EqualizerEffectResult.NoControl;
            }
            _log.LogWarning(exception, "Dynamics processing refused the curve for session {Session}", _audioSession);
            return EqualizerEffectResult.Failed;
        }
    }

    /// <inheritdoc />
    public void Close()
    {
        FinishSteps();
        if (_effect is not { } effect)
            return;
        _effect = null;
        _sourceCeiling(double.NaN);
        effect.SetControlStatusListener(null);
        if (!_enabled || !Switch(() => Release(effect)))
            Release(effect);
        _enabled = false;
    }

    /// <summary>
    /// Releases the effect at once and its listener.
    /// </summary>
    public void Dispose()
    {
        FinishSteps();
        if (_effect is { } effect)
        {
            _effect = null;
            _sourceCeiling(double.NaN);
            effect.SetControlStatusListener(null);
            Release(effect);
        }
        _fade(1);
        _control?.Dispose();
        _control = null;
    }

    // Fades out, switches while silent, fades back in after the effect has filled its frame. False when the music does not play
    // and the caller switches at once.
    private bool Switch(Action change)
    {
        if (!_isPlaying())
            return false;
        _fade(0);
        Step(EqualizerTuning.FadeOutMs, change);
        Step(EqualizerTuning.FadeOutMs + EqualizerTuning.SettleMs, () => _fade(1));
        return true;
    }

    private void Step(int delayMs, Action step)
    {
        Java.Lang.Runnable? runnable = null;
        runnable = new Java.Lang.Runnable(() =>
        {
            _steps.Remove(runnable!);
            runnable!.Dispose();
            step();
        });
        _steps.Add(runnable);
        _handler.PostDelayed(runnable, delayMs);
    }

    // A new request comes while a switch fades: the switch is finished at once, in its order.
    private void FinishSteps()
    {
        foreach (var step in _steps.ToArray())
        {
            _handler.RemoveCallbacks(step);
            step.Run();
        }
    }

    private bool Enable(DynamicsProcessing effect)
    {
        try
        {
            if (effect.SetEnabled(true) == AudioEffectStatus.Success)
                return true;
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogWarning(exception, "Dynamics processing could not be enabled for session {Session}", _audioSession);
            return false;
        }
        _log.LogWarning("Dynamics processing could not be enabled for session {Session}", _audioSession);
        return false;
    }

    private void Release(DynamicsProcessing effect)
    {
        try
        {
            effect.SetEnabled(false);
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogDebug(exception, "Dynamics processing could not be disabled before release");
        }
        effect.Release();
        effect.Dispose();
    }

    private void OnControlStatusChange(bool granted)
    {
        if (granted)
            ControlRegained?.Invoke();
        else
            _log.LogInformation("Another app took control of the equalizer of session {Session}", _audioSession);
    }

    private sealed class ControlListener(EqualizerEffect owner) : Java.Lang.Object, AudioEffect.IOnControlStatusChangeListener
    {
        public void OnControlStatusChange(AudioEffect? effect, bool controlGranted) => owner.OnControlStatusChange(controlGranted);
    }

    private static DynamicsProcessing.EqBand Band(int index, decimal gain) =>
        new(true, (float)EqualizerCurve.CutoffFrequencies[index], (float)gain);

    private static DynamicsProcessing.Limiter Limiter() =>
        new(true, true, 0, EqualizerLimiter.AttackMs, EqualizerLimiter.ReleaseMs, EqualizerLimiter.Ratio,
            EqualizerLimiter.ThresholdDb, EqualizerLimiter.PostGainDb);
}
