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

    public bool Granted => context.CheckSelfPermission(Manifest.Permission.BluetoothConnect) == Permission.Granted;

    public Task<bool> RequestAsync()
    {
        if (Granted) return Task.FromResult(true);
        if (MainActivity.Current is not { IsResumed: true } activity) return Task.FromResult(false);
        if (_request is not null) return _request.Task;
        var request = _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    }

    public void OpenSettings()
    {
        using var intent = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
            global::Android.Net.Uri.Parse("package:" + context.PackageName));
        MainActivity.Current?.StartActivity(intent);
    }

    public void KeepScreenOn(bool keep)
    {
        var window = MainActivity.Current?.Window;
        if (keep) window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        else window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }
}
