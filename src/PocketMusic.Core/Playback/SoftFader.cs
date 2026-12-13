namespace PocketMusic.Core.Playback;

/// <summary>
/// A transport command that «Мягкая пауза и перемотка» softens.
/// </summary>
public enum SoftFadeKind
{
    /// <summary>
    /// The pause button: the sound fades out over <see cref="FadeCurve.PauseMs"/>, then playback pauses.
    /// </summary>
    Pause,

    /// <summary>
    /// The play button: playback starts silent and fades in over <see cref="FadeCurve.PauseMs"/>.
    /// </summary>
    Resume,

    /// <summary>
    /// The next or the previous track: fade out, the skip, fade in, <see cref="FadeCurve.SkipMs"/> each.
    /// </summary>
    Skip,

    /// <summary>
    /// A seek in the track: fade out, the seek, fade in, <see cref="FadeCurve.SkipMs"/> each.
    /// </summary>
    Seek,
}

/// <summary>
/// Runs transport commands with short fades around them («Мягкая пауза и перемотка»). The host calls <see cref="Step"/> every
/// <see cref="FadeCurve.StepMs"/> while <see cref="IsActive"/>; everything runs on the thread of the player.
/// </summary>
/// <remarks>
/// A pause caused by the system (lost audio focus, unplugged headphones) does not come here: it stops the sound at once.
/// </remarks>
public sealed class SoftFader
{
    private enum Phase { Idle, Out, In }

    private readonly TimeProvider _clock;
    private readonly Func<bool> _audible;
    private readonly Func<bool> _wantsPlayback;
    private readonly Action<float> _setGain;
    private readonly Func<long?> _currentEntry;
    private readonly List<(Action Action, SoftFadeKind Kind, long? Entry)> _pending = [];
    private Phase _phase;
    private long _start;
    private int _durationMs;
    private bool _fadeInAfter;

    /// <summary>
    /// Creates a fader for one player.
    /// </summary>
    /// <param name="clock">
    /// The clock of the fades.
    /// </param>
    /// <param name="audible">
    /// Whether the player outputs sound now.
    /// </param>
    /// <param name="wantsPlayback">
    /// Whether the player is asked to play.
    /// </param>
    /// <param name="setGain">
    /// Sets the gain of the fades on the player, from 0 to 1.
    /// </param>
    /// <param name="currentEntry">
    /// The queue entry that plays; a skip or a seek that waits for its fade is dropped when another one plays by then.
    /// </param>
    public SoftFader(TimeProvider clock, Func<bool> audible, Func<bool> wantsPlayback, Action<float> setGain, Func<long?>? currentEntry = null)
    {
        _clock = clock;
        _audible = audible;
        _wantsPlayback = wantsPlayback;
        _setGain = setGain;
        _currentEntry = currentEntry ?? (() => null);
    }

    /// <summary>
    /// Whether the commands fade («Мягкая пауза и перемотка»); when off, every command runs at once.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether a fade runs and <see cref="Step"/> is needed.
    /// </summary>
    public bool IsActive => _phase != Phase.Idle;

    /// <summary>
    /// The gain of the fade now.
    /// </summary>
    public float Gain { get; private set; } = 1;

    /// <summary>
    /// Runs a transport command, with fades when they are on and the music sounds.
    /// </summary>
    /// <param name="kind">
    /// The kind of the command.
    /// </param>
    /// <param name="action">
    /// The command itself.
    /// </param>
    public void Run(SoftFadeKind kind, Action action)
    {
        if (!Enabled)
        {
            Flush();
            action();
            return;
        }

        if (kind == SoftFadeKind.Resume)
        {
            Resume(action);
            return;
        }

        if (!_audible())
        {
            Flush();
            action();
            return;
        }

        _pending.Add((action, kind, _currentEntry()));
        _fadeInAfter = kind != SoftFadeKind.Pause;
        if (_phase == Phase.Out)
            return;

        // A fade-in that is still running turns into a fade-out from the gain it reached.
        StartPhase(Phase.Out, kind == SoftFadeKind.Pause ? FadeCurve.PauseMs : FadeCurve.SkipMs, FadeCurve.FadeOutFraction(Gain));
    }

    /// <summary>
    /// Advances the fade and runs the commands waiting for its end.
    /// </summary>
    /// <returns>
    /// Whether the fade goes on.
    /// </returns>
    public bool Step()
    {
        switch (_phase)
        {
            case Phase.Out:
                var fraction = Fraction();
                if (fraction < 1)
                {
                    SetGain(FadeCurve.FadeOut(fraction));
                    break;
                }

                SetGain(0);
                _phase = Phase.Idle;
                var fadeIn = _fadeInAfter;
                RunPending();
                if (fadeIn && _wantsPlayback())
                    StartPhase(Phase.In, FadeCurve.SkipMs, 0);
                else
                    SetGain(1);
                break;
            case Phase.In:
                if (!_wantsPlayback())
                {
                    Stop();
                    break;
                }

                // The fade-in waits for the sound: a track that still buffers is not faded in silence.
                if (!_audible())
                {
                    _start = _clock.GetTimestamp() - Ticks(FadeCurve.FadeInFraction(Gain) * _durationMs);
                    break;
                }

                var progress = Fraction();
                if (progress >= 1)
                    Stop();
                else
                    SetGain(FadeCurve.FadeIn(progress));
                break;
        }

        return IsActive;
    }

    /// <summary>
    /// Ends any fade at once: the waiting commands run and the gain returns to 1.
    /// </summary>
    public void Flush()
    {
        if (_phase == Phase.Idle && _pending.Count == 0)
            return;
        _phase = Phase.Idle;
        RunPending();
        SetGain(1);
    }

    /// <summary>
    /// Forgets the commands that wait for a fade: the queue was replaced, reset or left for a preview, and they belong to what played
    /// before. A fade-out turns back into a fade-in from the gain it reached.
    /// </summary>
    public void Drop()
    {
        _pending.Clear();
        _fadeInAfter = false;
        if (_phase != Phase.Out)
            return;
        if (_wantsPlayback())
            StartPhase(Phase.In, FadeCurve.SkipMs, FadeCurve.FadeInFraction(Gain));
        else
            Stop();
    }

    private void Resume(Action action)
    {
        // Play pressed while a pause still fades: the pause is cancelled and the sound comes back from where it is.
        if (_phase == Phase.Out && _pending.RemoveAll(command => command.Kind == SoftFadeKind.Pause) > 0)
        {
            action();
            if (_pending.Count > 0)
            {
                _fadeInAfter = true;
                return;
            }

            StartPhase(Phase.In, FadeCurve.PauseMs, FadeCurve.FadeInFraction(Gain));
            return;
        }

        if (_audible())
        {
            action();
            return;
        }

        Flush();
        SetGain(0);
        action();
        if (_wantsPlayback())
            StartPhase(Phase.In, FadeCurve.PauseMs, 0);
        else
            SetGain(1);
    }

    private void Stop()
    {
        _phase = Phase.Idle;
        SetGain(1);
    }

    private void StartPhase(Phase phase, int durationMs, double fraction)
    {
        _phase = phase;
        _durationMs = durationMs;
        _start = _clock.GetTimestamp() - Ticks(fraction * durationMs);
    }

    private void RunPending()
    {
        var pending = _pending.ToArray();
        _pending.Clear();
        _fadeInAfter = false;
        // A skip or a seek was meant for the track that played when it was pressed: after an automatic transition or a crossfade
        // to the next one during the fade, it would skip or seek a track the listener did not choose. Two skips pressed during
        // one fade both count, so the entry is read once, before any of them runs.
        var entry = _currentEntry();
        foreach (var (action, kind, pressedOn) in pending)
        {
            if (kind is SoftFadeKind.Skip or SoftFadeKind.Seek && pressedOn != entry)
                continue;
            action();
        }
    }

    private double Fraction() => _clock.GetElapsedTime(_start).TotalMilliseconds / _durationMs;

    private long Ticks(double milliseconds) => (long)(milliseconds * _clock.TimestampFrequency / 1000);

    private void SetGain(float gain)
    {
        if (Gain.Equals(gain))
            return;
        Gain = gain;
        _setGain(gain);
    }
}
