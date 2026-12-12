using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;

namespace PocketMusic.Shell;

/// <summary>
/// The connected Bluetooth output, updated on the main thread even when playback is in the background.
/// </summary>
public interface ICarMonitor
{
    CarDevice? Connected { get; }
    event Action? Changed;
    void Refresh();
}

/// <summary>
/// The Android permission and the current activity's window. Only an explicit toggle can request access.
/// </summary>
public interface ICarAccess
{
    bool Granted { get; }
    Task<bool> RequestAsync();
    void OpenSettings();
    void KeepScreenOn(bool keep);
}

/// <summary>
/// Follows the connection independently of the visible shell. Suppression lasts for one connection only.
/// </summary>
public sealed class CarModeController : ObservableObject, IDisposable
{
    private readonly CarDevices _devices;
    private readonly ICarMonitor _monitor;
    private readonly ICarAccess _access;
    private readonly ILogger<CarModeController> _logger;
    private readonly SnackbarQueue _messages;
    private readonly SemaphoreSlim _edits = new(1, 1);
    private bool _visible;
    private bool _manual;
    private bool _toggling;
    private string? _suppressed;
    private bool _awake;

    public CarModeController(CarDevices devices, ICarMonitor monitor, ICarAccess access, ILogger<CarModeController> logger, SnackbarQueue messages)
    {
        _devices = devices;
        _monitor = monitor;
        _access = access;
        _logger = logger;
        _messages = messages;
        _monitor.Changed += Update;
    }

    public bool Enabled => _access.Granted && _devices.Enabled;
    public bool Denied { get; private set; }
    public bool IsOpen { get; private set; }
    public CarDevice? Question { get; private set; }
    public CarDevice? Connected => _access.Granted ? _monitor.Connected : null;
    public IReadOnlyList<CarDevice> Cars => _devices.Cars;

    public void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        if (visible) _monitor.Refresh();
        Update();
    }

    public void OpenManually()
    {
        _manual = true;
        Update();
    }

    public void Exit()
    {
        // Leaving manual controls releases a deferred question. Dismissing that question suppresses it for this trip.
        var device = Connected;
        if (!_manual || device is not { Candidate: true, IsCar: null })
            _suppressed = device?.Id;
        _manual = false;
        Update();
    }

    public void OpenSettings() => _access.OpenSettings();

    /// <summary>
    /// Reads the permission again: the owner may revoke it in the system settings while the app stays in memory.
    /// </summary>
    public void RefreshAccess()
    {
        if (!_edits.Wait(0))
        {
            // An edit in progress updates the state when it ends.
            return;
        }

        try
        {
            Update();
        }
        finally
        {
            _edits.Release();
        }
    }

    public async Task ToggleAsync()
    {
        if (_toggling) return;
        _toggling = true;
        try
        {
            await EditAsync(async () =>
            {
                var enable = !Enabled;
                if (enable && !_access.Granted && !await _access.RequestAsync())
                {
                    Denied = true;
                    enable = false;
                }
                await _devices.SetEnabledAsync(enable);
            });
        }
        finally
        {
            _toggling = false;
        }
    }

    public Task AnswerAsync(CarDevice device, bool isCar) => EditAsync(async () =>
    {
        if (Connected?.Id != device.Id) return;
        await _devices.AnswerAsync(device, isCar);
        if (isCar && Connected?.Id == device.Id)
        {
            _suppressed = null;
            if (!Enabled) _manual = true;
        }
    });

    public Task RemoveAsync(string id) => EditAsync(async () =>
    {
        await _devices.RemoveAsync(id);
        if (Connected?.Id == id) _suppressed = id;
    });

    private async Task EditAsync(Func<Task> edit)
    {
        await _edits.WaitAsync();
        try
        {
            await edit();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Could not update car mode settings.");
            _messages.Show(new(Strings.SettingsFailed));
        }
        finally
        {
            try
            {
                _monitor.Refresh();
                Update();
            }
            finally
            {
                _edits.Release();
            }
        }
    }

    private void Update()
    {
        if (_access.Granted) Denied = false;
        else if (_devices.Enabled && !Denied)
        {
            Denied = true;
            _ = EditAsync(() => _access.Granted ? Task.CompletedTask : _devices.SetEnabledAsync(false));
        }

        var device = Connected;
        if (_suppressed != device?.Id) _suppressed = null;
        var automatic = Enabled && _suppressed is null ? device : null;
        IsOpen = _manual || (automatic?.IsCar == true && (_visible || IsOpen));
        Question = !IsOpen && _visible && automatic is { Candidate: true, IsCar: null } ? automatic : null;
        var awake = IsOpen && _visible;
        if (awake != _awake)
        {
            _awake = awake;
            _access.KeepScreenOn(awake);
        }
        OnPropertyChanged(string.Empty);
    }

    public void Dispose()
    {
        _monitor.Changed -= Update;
        if (_awake) _access.KeepScreenOn(false);
    }
}
