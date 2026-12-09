using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Settings;

/// <summary>
/// Applies mode changes immediately and coalesces rapid preamp changes, keeping the final value.
/// </summary>
public sealed class PlaybackSettingsBridge : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private readonly ISettingsStore _settings;
    private readonly IPlaybackService _playback;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlaybackSettingsBridge> _logger;
    private readonly Lock _lock = new();
    private readonly ITimer _timer;
    private (LoudnessMode Mode, double Preamp)? _pending;
    private long? _lastSent;
    private bool _disposed;

    public PlaybackSettingsBridge(ISettingsStore settings, IPlaybackService playback, TimeProvider clock,
        ILogger<PlaybackSettingsBridge> logger)
    {
        _settings = settings;
        _playback = playback;
        _clock = clock;
        _logger = logger;
        _timer = clock.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        settings.Changed += OnChanged;
    }

    private void OnChanged(string key)
    {
        var modeChanged = key == SettingsKeys.LoudnessMode.Name;
        if (!modeChanged && key != SettingsKeys.Preamp.Name) return;
        var current = (_settings.Get(SettingsKeys.LoudnessMode), (double)_settings.Get(SettingsKeys.Preamp));
        lock (_lock)
        {
            if (_disposed) return;
            _pending = current;
            if (modeChanged) SendPending();
            else Flush();
        }
    }

    private void Flush()
    {
        lock (_lock)
        {
            if (_disposed || _pending is null) return;
            var remaining = _lastSent is { } last ? Interval - _clock.GetElapsedTime(last) : TimeSpan.Zero;
            if (remaining > TimeSpan.Zero) _timer.Change(remaining, Timeout.InfiniteTimeSpan);
            else SendPending();
        }
    }

    private void SendPending()
    {
        if (_pending is not { } pair) return;
        _pending = null;
        _lastSent = _clock.GetTimestamp();
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _ = ApplyAsync(pair.Mode, pair.Preamp);
    }

    private async Task ApplyAsync(LoudnessMode mode, double preamp)
    {
        try
        {
            await _playback.SetLoudness(mode, preamp).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The playback settings could not be applied.");
        }
    }

    public void Dispose()
    {
        _settings.Changed -= OnChanged;
        lock (_lock)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }
}
