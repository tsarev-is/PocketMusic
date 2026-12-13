#if DEBUG
using Android.Content;
using PocketMusic.Android.Downloads;

namespace PocketMusic.Android.Work;

/// <summary>
/// Debug only: makes the thermal headroom read as a given value (<c>--ef pm.thermal-headroom 0.5</c>) until the process ends, so that
/// automatic work runs on an emulator whose skin temperature sits at the throttling limit. Release builds have no such hook.
/// </summary>
internal static class ThermalDebug
{
    private const string Extra = "pm.thermal-headroom";

    /// <summary>
    /// Applies the override when the intent carries it.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(Intent? intent)
    {
        if (intent is not null && intent.HasExtra(Extra))
        {
            AndroidThermalStatus.DebugHeadroom = intent.GetFloatExtra(Extra, 0f);
        }
    }
}
#endif
