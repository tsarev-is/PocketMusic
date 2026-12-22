using Android;
using Android.Content;
using Android.Content.PM;
using Android.Views;
using PocketMusic.Shell;

namespace PocketMusic.Android.Playback;

internal sealed class AndroidCarAccess(Context context) : ICarAccess
{
    internal const int PermissionRequest = 10475;
    private TaskCompletionSource<bool>? _request;
    private MainActivity? _asked;
    private bool _keepScreenOn;

    public bool Granted => context.CheckSelfPermission(Manifest.Permission.BluetoothConnect) == Permission.Granted;

    public Task<bool> RequestAsync()
    {
        if (Granted) return Task.FromResult(true);
        if (MainActivity.Current is not { IsResumed: true } activity) return Task.FromResult(false);
        if (_request is not null) return _request.Task;
        var request = _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked = activity;
        try
        {
            activity.RequestPermissions([Manifest.Permission.BluetoothConnect], PermissionRequest);
        }
        catch (Java.Lang.SecurityException)
        {
            Complete(false);
        }
        return request.Task;
    }

    internal void Complete(bool granted)
    {
        _request?.TrySetResult(granted);
        _request = null;
        _asked = null;
    }

    /// <summary>
    /// Ends the question the activity that goes was asked for: its answer comes to no other one.
    /// </summary>
    internal void Destroy(MainActivity activity)
    {
        if (_asked == activity) Complete(false);
    }

    /// <summary>
    /// Keeps the screen on in the window of a new activity too, when it replaces the last one with car mode open.
    /// </summary>
    internal void Follow(MainActivity activity)
    {
        if (_keepScreenOn) activity.Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
    }

    public void OpenSettings()
    {
        using var intent = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
            global::Android.Net.Uri.Parse("package:" + context.PackageName));
        MainActivity.Current?.StartActivity(intent);
    }

    public void KeepScreenOn(bool keep)
    {
        _keepScreenOn = keep;
        var window = MainActivity.Current?.Window;
        if (keep) window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        else window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }
}
