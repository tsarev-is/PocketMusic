using Android.Content;
using Android.Media;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

internal sealed class AudioOutputMonitor : AudioDeviceCallback
{
    private readonly Context _context;
    private readonly AudioManager _audio;
    private readonly MediaRouter2? _router;
    private readonly RouteChanges _routeChanges;
    private readonly AudioAttributes _attributes;
    private readonly Action<OutputDevice> _changed;
    private readonly ILogger _log;
    private readonly Handler _handler;
    private readonly Java.Lang.Runnable _refresh;
    private readonly RouteRefreshGate _gate = new();
    private bool _closed;

    public AudioOutputMonitor(Context context, Handler handler, Action<OutputDevice> changed, ILogger log)
    {
        _context = context;
        _audio = (AudioManager)context.GetSystemService(Context.AudioService)!;
        _attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Music)!.Build()!;
        _changed = changed;
        _log = log;
        _handler = handler;
        _refresh = new Java.Lang.Runnable(() =>
        {
            _gate.Reading();
            Refresh();
        });
        _audio.RegisterAudioDeviceCallback(this, handler);
        _router = MediaRouter2.GetInstance(context);
        _routeChanges = new(ScheduleRefresh);
        _router?.RegisterControllerCallback(context.MainExecutor!, _routeChanges);
        Refresh();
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

    private void Refresh()
    {
        try
        {
            var device = _audio.GetAudioDevicesForAttributes(_attributes)?.FirstOrDefault();
            _changed(device is null ? new(OutputKind.Other)
                : new(AudioOutputPolicy.Classify((int)device.Type), device.ProductName?.ToString()));
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _log.LogDebug(exception, "Could not read the audio route");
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

    public void Close()
    {
        _closed = true;
        _handler.RemoveCallbacks(_refresh);
        _gate.Cancel();
        _audio.UnregisterAudioDeviceCallback(this);
        _router?.UnregisterControllerCallback(_routeChanges);
        _routeChanges.Dispose();
        _refresh.Dispose();
        _attributes.Dispose();
    }

    private sealed class RouteChanges(Action update) : MediaRouter2.ControllerCallback
    {
        public override void OnControllerUpdated(MediaRouter2.RoutingController controller) => update();
    }
}
