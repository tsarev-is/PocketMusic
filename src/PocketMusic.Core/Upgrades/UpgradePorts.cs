namespace PocketMusic.Core.Upgrades;

/// <summary>
/// Why the phone does not let an upgrade step run now.
/// </summary>
public enum UpgradeBlocker
{
    /// <summary>
    /// Nothing is in the way.
    /// </summary>
    None,

    /// <summary>
    /// The phone is not charging, and the battery does not allow the work.
    /// </summary>
    Charging,

    /// <summary>
    /// There is no network without a metered tariff.
    /// </summary>
    Network,

    /// <summary>
    /// The phone is warm.
    /// </summary>
    Heat,

    /// <summary>
    /// The folder of the collection cannot be written.
    /// </summary>
    Access,

    /// <summary>
    /// Music plays, or played a moment ago (the nightly recheck only).
    /// </summary>
    Music,

    /// <summary>
    /// The night is over (the nightly recheck only).
    /// </summary>
    Window,

    /// <summary>
    /// The owner uses the app or listens to music.
    /// </summary>
    InUse,
}

/// <summary>
/// The conditions of the phone for the upgrades.
/// </summary>
public interface IUpgradeConditions
{
    /// <summary>
    /// Whether the network is metered: a Wi-Fi with a tariff counts as mobile data.
    /// </summary>
    bool Metered { get; }

    /// <summary>
    /// What stands in the way now.
    /// </summary>
    UpgradeBlocker Blocker { get; }
}

/// <summary>
/// The system job of the upgrades.
/// </summary>
public interface IUpgradeScheduler
{
    /// <summary>
    /// Asks for a run once the conditions hold, not before a delay.
    /// </summary>
    /// <param name="delay">
    /// The shortest wait.
    /// </param>
    void Schedule(TimeSpan delay);

    /// <summary>
    /// Withdraws the job.
    /// </summary>
    void Cancel();
}
