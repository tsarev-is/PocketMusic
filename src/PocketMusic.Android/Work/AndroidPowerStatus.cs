using Android.Content;
using Android.OS;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Work;

/// <summary>
/// The charger, the charge and the battery saver. The system tells the changes while the process lives; the values are always read anew.
/// </summary>
internal sealed class AndroidPowerStatus : BroadcastReceiver, IPowerStatus
{
    private readonly Context _context;

    /// <summary>
    /// Creates the status and starts following the battery.
    /// </summary>
    /// <param name="context">
    /// The application.
    /// </param>
    public AndroidPowerStatus(Context context)
    {
        _context = context;
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        filter.AddAction(PowerManager.ActionPowerSaveModeChanged);
        context.RegisterReceiver(this, filter);
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public bool IsCharging
    {
        get
        {
            var battery = Battery();
            return battery?.GetIntExtra(BatteryManager.ExtraPlugged, 0) > 0;
        }
    }

    /// <inheritdoc />
    public int? BatteryLevel
    {
        get
        {
            var battery = Battery();
            var (level, scale) = (battery?.GetIntExtra(BatteryManager.ExtraLevel, -1) ?? -1, battery?.GetIntExtra(BatteryManager.ExtraScale, -1) ?? -1);
            return level < 0 || scale <= 0 ? null : level * 100 / scale;
        }
    }

    /// <inheritdoc />
    public bool IsSaving => (_context.GetSystemService(Context.PowerService) as PowerManager)?.IsPowerSaveMode == true;

    /// <inheritdoc />
    /// <remarks>
    /// Whoever listens asks the system again: that is not done on the thread of the screen.
    /// </remarks>
    public override void OnReceive(Context? context, Intent? intent) => _ = Task.Run(() => Changed?.Invoke());

    // The system keeps the last state of the battery; nothing is registered to read it. Android hands every caller the same cached intent,
    // so it is never disposed here: another thread may be reading it at that moment.
    private Intent? Battery()
    {
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        return _context.RegisterReceiver(null, filter);
    }
}
