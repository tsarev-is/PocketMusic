using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Background;

/// <summary>
/// Whether the phone has the power for work nobody waits for: on the charger always, on battery while «Работать от батареи» is on, the charge is above
/// <see cref="LeastLevel"/> and the battery saver is off.
/// </summary>
public sealed class BackgroundPower
{
    /// <summary>
    /// The charge in percent the battery keeps for the owner: at this level the work already waits for the charger.
    /// </summary>
    public const int LeastLevel = 30;

    private readonly IPowerStatus _phone;
    private readonly BackgroundSwitches _switches;
    private readonly Lock _gate = new();
    private (bool Charging, bool Battery) _last;

    /// <summary>
    /// Creates the condition, which follows the phone and the switch from now on.
    /// </summary>
    /// <param name="phone">
    /// The charger and the battery.
    /// </param>
    /// <param name="switches">
    /// «Работать от батареи».
    /// </param>
    public BackgroundPower(IPowerStatus phone, BackgroundSwitches switches)
    {
        (_phone, _switches) = (phone, switches);
        _last = (IsCharging, BatteryAllows);
        phone.Changed += Look;
        switches.Changed += Look;
    }

    /// <summary>
    /// Raised on any thread when the charger came or went, or when the battery began or ceased to allow the work.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether the work may go on at this moment.
    /// </summary>
    public bool Allows => IsCharging || BatteryAllows;

    /// <summary>
    /// Whether the phone stands on a charger.
    /// </summary>
    public bool IsCharging => _phone.IsCharging;

    /// <summary>
    /// Whether a job asks the system for the charger: only while «Работать от батареи» is off. A low charge and the battery saver pass by themselves, and
    /// a job that asked for the charger then would not run on battery any more once the process is gone.
    /// </summary>
    public bool NeedsCharger => !_switches.OnBattery;

    /// <summary>
    /// Whether the work may go on without a charger.
    /// </summary>
    public bool BatteryAllows => _switches.OnBattery && _phone is { BatteryLevel: > LeastLevel, IsSaving: false };

    // The charge changes all the time; only what it means for the work is told.
    private void Look()
    {
        lock (_gate)
        {
            var now = (IsCharging, BatteryAllows);
            if (now == _last)
            {
                return;
            }

            _last = now;
        }

        Changed?.Invoke();
    }
}
