namespace PocketMusic.Core.Platform;

/// <summary>
/// The charger and the battery of the phone.
/// </summary>
public interface IPowerStatus
{
    /// <summary>
    /// Raised on any thread when one of the values may have changed.
    /// </summary>
    event Action? Changed;

    /// <summary>
    /// Whether the phone stands on a charger.
    /// </summary>
    bool IsCharging { get; }

    /// <summary>
    /// The charge of the battery in percent, or <see langword="null"/> when the system does not tell it.
    /// </summary>
    int? BatteryLevel { get; }

    /// <summary>
    /// Whether the battery saver is on.
    /// </summary>
    bool IsSaving { get; }
}
