#if DEBUG
using Android.OS;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Debug builds only: kills the process when the system property <c>debug.pocketmusic.crash_at</c> names the step that is
/// being reached (<c>copying</c>, <c>copied</c>, <c>renamed</c>, <c>published</c>, <c>backup.tmp</c>, ...). Used by the device
/// checks of the publication protocol: <c>adb shell setprop debug.pocketmusic.crash_at copied</c>.
/// </summary>
internal sealed class AndroidCrashPoint : ICrashPoint
{
    private const string Property = "debug.pocketmusic.crash_at";

    /// <inheritdoc />
    public void Reach(string step)
    {
        if (string.Equals(ReadProperty(), step, StringComparison.Ordinal))
        {
            Process.KillProcess(Process.MyPid());
        }
    }

    private static string ReadProperty()
    {
        try
        {
            using var process = Java.Lang.Runtime.GetRuntime()!.Exec(["getprop", Property])!;
            using var reader = new Java.IO.BufferedReader(new Java.IO.InputStreamReader(process.InputStream));
            return reader.ReadLine()?.Trim() ?? string.Empty;
        }
        catch (Java.IO.IOException)
        {
            return string.Empty;
        }
    }
}
#endif
