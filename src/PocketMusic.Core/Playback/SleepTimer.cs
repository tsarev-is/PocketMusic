namespace PocketMusic.Core.Playback;

/// <summary>
/// Computes sleep timer expiry and player volume without depending on Android.
/// </summary>
public sealed class SleepTimer(TimeProvider clock)
{
    private long _setAt;
    private TimeSpan? _duration;
    private long? _entry;
    private long _fadeLengthMs;

    public SleepChoice Choice { get; private set; }

    public void Set(SleepChoice choice)
    {
        TimeSpan? duration = choice switch
        {
            SleepChoice.Minutes15 => TimeSpan.FromMinutes(15),
            SleepChoice.Minutes30 => TimeSpan.FromMinutes(30),
            SleepChoice.Minutes45 => TimeSpan.FromMinutes(45),
            SleepChoice.Minutes60 => TimeSpan.FromMinutes(60),
            SleepChoice.Off or SleepChoice.EndOfTrack => null,
            _ => throw new ArgumentOutOfRangeException(nameof(choice))
        };
        Set(choice, duration);
    }

    internal void Set(SleepChoice choice, TimeSpan? duration)
    {
        Choice = choice;
        _setAt = clock.GetTimestamp();
        _duration = duration;
        _entry = null;
        _fadeLengthMs = (long)PlaybackTuning.FadeDuration.TotalMilliseconds;
    }

    public SleepUpdate Update(long? currentEntry, long positionMs, long? durationMs, bool playing, bool trackEnded = false)
    {
        if (Choice == SleepChoice.Off)
            return new(SleepState.Off, 1, false);

        if (Choice == SleepChoice.EndOfTrack)
        {
            var left = durationMs is { } duration ? Math.Max(0, duration - positionMs) : (long?)null;
            if (currentEntry != _entry)
            {
                _entry = currentEntry;
                _fadeLengthMs = Math.Clamp(left ?? _fadeLengthMs, 1, 10_000);
            }

            return trackEnded ? Expire() : new(new(Choice, null), playing && left is { } ms ? Fade(ms, _fadeLengthMs) : 1, false);
        }

        var remaining = _duration.GetValueOrDefault() - clock.GetElapsedTime(_setAt);
        return remaining <= TimeSpan.Zero
            ? Expire()
            : new(new(Choice, remaining), playing ? Fade(remaining.TotalMilliseconds, _fadeLengthMs) : 1, false);
    }

    private SleepUpdate Expire()
    {
        Set(SleepChoice.Off);
        return new(SleepState.Off, 1, true);
    }

    private static float Fade(double remainingMs, long lengthMs)
        => (float)Math.Pow(10, -3 * (1 - Math.Clamp(remainingMs / lengthMs, 0, 1)));
}
