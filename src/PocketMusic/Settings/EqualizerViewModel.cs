using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// The screen «Эквалайзер»: the switch, the presets, the segments of the outputs and the ten bands of the selected segment.
/// </summary>
public sealed class EqualizerViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private readonly EqualizerStatus _status;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly SnackbarQueue? _messages;
    private readonly TimeProvider _clock;
    private readonly ILogger<EqualizerViewModel> _logger;
    private int _observers;
    private EqualizerCurve? _drag;
    private long? _lastDragSave;
    private ITimer? _dragTimer;

    /// <summary>
    /// Creates the screen with the segment of the current output selected.
    /// </summary>
    /// <param name="settings">
    /// The settings <c>playback.eq.*</c>.
    /// </param>
    /// <param name="status">
    /// Whether the effect is there and the current output.
    /// </param>
    /// <param name="announcer">
    /// Says the new value of a band changed by its buttons.
    /// </param>
    /// <param name="messages">
    /// Tells the owner that a change could not be saved.
    /// </param>
    /// <param name="clock">
    /// Paces the saves of a dragged slider.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public EqualizerViewModel(ISettingsStore settings, EqualizerStatus status, IAccessibilityAnnouncer? announcer = null,
        SnackbarQueue? messages = null, TimeProvider? clock = null, ILogger<EqualizerViewModel>? logger = null)
    {
        _settings = settings;
        _status = status;
        _announcer = announcer;
        _messages = messages;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<EqualizerViewModel>.Instance;
        Selected = Output;
    }

    /// <summary>
    /// Whether the equalizer is on.
    /// </summary>
    public bool IsEnabled => _settings.Get(EqualizerSettings.Enabled);

    /// <summary>
    /// Whether the system gives the effect; until the playback service tried it, it is taken as given.
    /// </summary>
    public bool IsAvailable => _status.Availability != EqualizerAvailability.Unavailable;

    /// <summary>
    /// Whether the presets and the bands can be changed: the equalizer is on and the effect is there.
    /// </summary>
    public bool CanEdit => IsEnabled && IsAvailable;

    /// <summary>
    /// «Одна настройка для всех».
    /// </summary>
    public bool IsShared => _settings.Get(EqualizerSettings.Shared) is not null;

    /// <summary>
    /// The segment of the output the music goes to now, marked «сейчас».
    /// </summary>
    public EqualizerProfile Output => EqualizerSettings.ProfileOf(_status.Output);

    /// <summary>
    /// The segment the presets and the bands belong to.
    /// </summary>
    public EqualizerProfile Selected { get; private set; }

    /// <summary>
    /// The curve of the selected segment, or the one for all outputs.
    /// </summary>
    public EqualizerCurve Curve => _drag ?? EqualizerSettings.CurveOf(_settings, Selected);

    internal EqualizerCurve OutputCurve => EqualizerSettings.CurveOf(_settings, Output);

    /// <summary>
    /// The value of the row «Эквалайзер» in the settings: «Выключен» or the preset of the current output.
    /// </summary>
    public string Summary => !IsEnabled || !IsAvailable
        ? EqualizerTexts.Off
        : EqualizerTexts.Preset(OutputCurve.Preset);

    /// <summary>
    /// Selects a segment.
    /// </summary>
    /// <param name="profile">
    /// The segment.
    /// </param>
    public void Select(EqualizerProfile profile)
    {
        if (Selected == profile)
            return;
        EndDrag();
        Selected = profile;
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(Curve));
    }

    /// <summary>
    /// Selects the segment of the current output (the sheet from «Сейчас играет»).
    /// </summary>
    public void SelectOutput() => Select(Output);

    /// <summary>
    /// Switches the equalizer on or off.
    /// </summary>
    /// <param name="enabled">
    /// Whether it is on.
    /// </param>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public Task SetEnabledAsync(bool enabled) => SaveAsync(EqualizerSettings.Enabled, enabled && IsAvailable);

    /// <summary>
    /// Switches «Одна настройка для всех». Switched on, it starts from the curve of the current output, so the sound does not change.
    /// </summary>
    /// <param name="shared">
    /// Whether one curve serves every output.
    /// </param>
    /// <returns>
    /// A task that completes when the settings are saved.
    /// </returns>
    public Task SetSharedAsync(bool shared)
    {
        if (shared == IsShared)
            return Task.CompletedTask;
        EndDrag();
        // The switch and its curve are one value: one write, nothing in between can go to another curve.
        return SaveAsync(EqualizerSettings.Shared, shared ? _settings.Get(EqualizerSettings.KeyOf(Output)) : null);
    }

    /// <summary>
    /// Chooses a preset for the selected segment.
    /// </summary>
    /// <param name="preset">
    /// The preset.
    /// </param>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public Task ChoosePresetAsync(EqualizerPreset preset)
    {
        EndDrag();
        return preset == EqualizerPreset.Custom ? Task.CompletedTask : SaveCurveAsync(EqualizerCurve.Of(preset));
    }

    /// <summary>
    /// Sets one band of the selected segment; the preset becomes «Своя» unless the bands match another one.
    /// </summary>
    /// <param name="index">
    /// The band, from 0 for 31 Hz.
    /// </param>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public Task SetBandAsync(int index, decimal gain)
    {
        EndDrag();
        return SaveCurveAsync(Curve.WithBand(index, gain));
    }

    /// <summary>
    /// Moves one band with its slider. The screen follows at once; the setting, and so the sound, at most every 50 ms
    /// while the slider moves and at once when it is let go.
    /// </summary>
    /// <param name="index">
    /// The band, from 0 for 31 Hz.
    /// </param>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    public void DragBand(int index, decimal gain)
    {
        if (!CanEdit)
            return;
        var curve = Curve.WithBand(index, gain);
        if (curve.Equals(Curve))
            return;
        _drag = curve;
        OnPropertyChanged(nameof(Curve));
        var interval = TimeSpan.FromMilliseconds(EqualizerTuning.DragSaveIntervalMs);
        var remaining = _lastDragSave is { } last ? interval - _clock.GetElapsedTime(last) : TimeSpan.Zero;
        if (remaining <= TimeSpan.Zero)
        {
            FlushDrag();
            return;
        }
        _dragTimer ??= _clock.CreateTimer(_ => UiThread.Run(FlushDrag), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _dragTimer.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Saves the last position of a slider that was let go.
    /// </summary>
    public void EndDrag()
    {
        FlushDrag();
        _lastDragSave = null;
    }

    /// <summary>
    /// Moves one band by a step of 0.5 dB and says its new value.
    /// </summary>
    /// <param name="index">
    /// The band, from 0 for 31 Hz.
    /// </param>
    /// <param name="up">
    /// Whether the band goes up.
    /// </param>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public async Task StepAsync(int index, bool up)
    {
        EndDrag();
        var curve = Curve.WithBand(index, Curve.Bands[index] + (up ? EqualizerCurve.Step : -EqualizerCurve.Step));
        var save = SaveCurveAsync(curve);
        _announcer?.Announce(EqualizerTexts.SpokenBand(EqualizerCurve.Frequencies[index], curve.Bands[index]));
        await save.ConfigureAwait(true);
    }

    /// <summary>
    /// «Сбросить»: «Ровно» for the selected segment; the other segments keep theirs.
    /// </summary>
    /// <returns>
    /// A task that completes when the setting is saved.
    /// </returns>
    public Task ResetAsync()
    {
        EndDrag();
        return SaveCurveAsync(EqualizerCurve.Flat);
    }

    /// <summary>
    /// Starts following the settings and the playback service while a view shows the screen.
    /// </summary>
    public void StartObserving()
    {
        if (_observers++ > 0)
            return;
        _settings.Changed += OnSettingChanged;
        _status.Changed += OnStatusChanged;
    }

    /// <summary>
    /// Stops following them.
    /// </summary>
    public void StopObserving()
    {
        if (_observers == 0 || --_observers > 0)
            return;
        EndDrag();
        _settings.Changed -= OnSettingChanged;
        _status.Changed -= OnStatusChanged;
    }

    private void FlushDrag()
    {
        _dragTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (_drag is not { } curve)
            return;
        _drag = null;
        _lastDragSave = _clock.GetTimestamp();
        _ = SaveCurveAsync(curve);
    }

    private Task SaveCurveAsync(EqualizerCurve curve)
    {
        if (!CanEdit)
            return Task.CompletedTask;
        return IsShared
            ? SaveAsync(EqualizerSettings.Shared, curve)
            : SaveAsync(EqualizerSettings.KeyOf(Selected), curve);
    }

    // A write that failed is taken back, so the screen, the sound and the next start agree, and the owner is told.
    private async Task SaveAsync<T>(SettingKey<T> key, T value)
    {
        var previous = _settings.Get(key);
        try
        {
            await _settings.SetAsync(key, value).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The equalizer setting {Key} could not be saved", key.Name);
            try
            {
                await _settings.SetAsync(key, previous).ConfigureAwait(true);
            }
            catch (Exception again) when (again is not OutOfMemoryException)
            {
                _logger.LogWarning(again, "The equalizer setting {Key} could not be restored", key.Name);
            }
            UiThread.Run(() => _messages?.Show(new(Strings.SettingsFailed)));
        }
    }

    private void OnSettingChanged(string key)
    {
        if (EqualizerSettings.Names.Contains(key))
            UiThread.Run(() => OnPropertyChanged(string.Empty));
    }

    private void OnStatusChanged() => UiThread.Run(() => OnPropertyChanged(string.Empty));
}
