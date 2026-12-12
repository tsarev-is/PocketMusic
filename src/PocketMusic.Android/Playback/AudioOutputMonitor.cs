using Android.Bluetooth;
using Android.Content;
using Android.Media;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Shell;

namespace PocketMusic.Android.Playback;

internal sealed class AudioOutputMonitor : AudioDeviceCallback, ICarMonitor
{
    private readonly Context _context;
    private readonly AudioManager _audio;
    private readonly MediaRouter2? _router;
    private readonly RouteChanges _routeChanges;
    private readonly AudioAttributes _attributes;
    private readonly A2dpChanges _a2dp;
    private readonly CarDevices _cars;
    private readonly ICarAccess _access;
    private readonly ILogger _log;
    private readonly Handler _handler;
    private readonly Java.Lang.Runnable _refresh;
    private readonly RouteRefreshGate _gate = new();
    private bool _closed;

    public event Action<OutputDevice>? OutputChanged;
    public event Action? Changed;
    public CarDevice? Connected { get; private set; }

    public AudioOutputMonitor(Context context, CarDevices cars, ICarAccess access, ILogger<AudioOutputMonitor> log)
    {
        _context = context;
        _audio = (AudioManager)context.GetSystemService(Context.AudioService)!;
        _attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Music)!.Build()!;
        _cars = cars;
        _access = access;
        _a2dp = new(context, ScheduleRefresh);
        _log = log;
        _handler = new(Looper.MainLooper!);
        _refresh = new Java.Lang.Runnable(() =>
        {
            _gate.Reading();
            Refresh();
        });
        _audio.RegisterAudioDeviceCallback(this, _handler);
        _router = MediaRouter2.GetInstance(context);
        _routeChanges = new(ScheduleRefresh);
        _router?.RegisterControllerCallback(context.MainExecutor!, _routeChanges);
    }

    public override void OnAudioDevicesAdded(AudioDeviceInfo[]? addedDevices) => ScheduleRefresh();
    public override void OnAudioDevicesRemoved(AudioDeviceInfo[]? removedDevices) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (_closed)
            return;

        // The delay counts from the first notice of a burst, so the equalizer of the new output is applied within 200 ms.
        if (_gate.Notice())
            _handler.PostDelayed(_refresh, (long)RouteRefreshGate.Delay.TotalMilliseconds);
    }

    public void Refresh()
    {
        var granted = _access.Granted;
        try
        {
            var device = _audio.GetAudioDevicesForAttributes(_attributes)?.FirstOrDefault();
            var kind = device is null ? OutputKind.Other : AudioOutputPolicy.Classify((int)device.Type);
            var name = device?.ProductName?.ToString();
            if (kind == OutputKind.Bluetooth)
            {
                var routed = granted ? _cars.Identify(true, device?.Address, name, 0) : null;
                OutputChanged?.Invoke(CarDevices.Output(name, routed));
            }
            else OutputChanged?.Invoke(new(kind, name));
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogDebug("Could not read the audio route ({ErrorType}).", exception.GetType().Name);
        }

        // The media route may move to the speaker mid-trip. Only the A2DP profile tells us about a disconnect.
        CarDevice? connected;
        try
        {
            connected = _a2dp.Read(granted, _cars, Connected);
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogDebug("Could not read the Bluetooth profile ({ErrorType}).", exception.GetType().Name);
            connected = _access.Granted ? Connected : null;
        }
        if (connected != Connected)
        {
            Connected = connected;
            Changed?.Invoke();
        }
    }

    // The dynamic receiver lives only in this process. A broadcast is a hint to re-read the profile,
    // never a source of device identity or a reason to launch an activity.
    private sealed class A2dpChanges(Context context, Action update) : BroadcastReceiver, IBluetoothProfileServiceListener
    {
        private BluetoothAdapter? _adapter;
        private IBluetoothProfile? _profile;
        private bool _registered;
        private bool _binding;

        internal CarDevice? Read(bool granted, CarDevices cars, CarDevice? previous)
        {
            if (!granted)
            {
                Close();
                return null;
            }

            if (!_registered)
            {
                _adapter = (context.GetSystemService(Context.BluetoothService) as BluetoothManager)?.Adapter;
                if (_adapter is null) return null;
                using var filter = new IntentFilter(BluetoothA2dp.ActionConnectionStateChanged);
                filter.AddAction(BluetoothAdapter.ActionStateChanged);
                context.RegisterReceiver(this, filter, ReceiverFlags.Exported);
                _registered = true;
            }
            if (!_adapter!.IsEnabled) return null;
            if (_profile is null)
            {
                if (!_binding) _binding = _adapter.GetProfileProxy(context, this, ProfileType.A2dp);
                return previous;
            }

            var devices = _profile.ConnectedDevices;
            if (devices is null) return previous;
            var outputs = new List<CarDevice>();
            foreach (var remote in devices)
            {
                using var type = cars.Enabled ? remote.BluetoothClass : null;
                if (cars.Identify(true, remote.Address, remote.Name, type is null ? 0 : (int)type.DeviceClass) is { } output)
                    outputs.Add(output);
            }
            return CarDevices.SelectConnected(outputs, previous);
        }

        public override void OnReceive(Context? context, Intent? intent) => update();

        public void OnServiceConnected(ProfileType profile, IBluetoothProfile? proxy)
        {
            _binding = false;
            if (!_registered)
            {
                if (proxy is not null) _adapter?.CloseProfileProxy(profile, proxy);
                return;
            }
            _profile = proxy;
            update();
        }

        public void OnServiceDisconnected(ProfileType profile)
        {
            _binding = false;
            _profile = null;
            update();
        }

        internal void Close()
        {
            if (!_registered) return;
            _registered = false;
            context.UnregisterReceiver(this);
            if (_profile is not null) _adapter?.CloseProfileProxy(ProfileType.A2dp, _profile);
            _profile = null;
            _binding = false;
        }
    }

    public bool ShowSwitcher()
    {
        try
        {
            // Use the visible Activity's context when the user requests the picker.
            return MediaRouter2.GetInstance(MainActivity.Current ?? _context)?.ShowSystemOutputSwitcher() == true;
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogWarning(exception, "Could not open the system output switcher");
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed) Close();
        base.Dispose(disposing);
    }

    private void Close()
    {
        _closed = true;
        _handler.RemoveCallbacks(_refresh);
        _gate.Cancel();
        _audio.UnregisterAudioDeviceCallback(this);
        _router?.UnregisterControllerCallback(_routeChanges);
        _a2dp.Close();
        _a2dp.Dispose();
        _routeChanges.Dispose();
        _refresh.Dispose();
        _attributes.Dispose();
        _handler.Dispose();
    }

    private sealed class RouteChanges(Action update) : MediaRouter2.ControllerCallback
    {
        public override void OnControllerUpdated(MediaRouter2.RoutingController controller) => update();
    }
}
