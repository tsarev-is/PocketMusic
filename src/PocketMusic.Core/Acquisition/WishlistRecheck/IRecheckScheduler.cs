namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// The system job of the recheck (background-work, «Фоновая задача перепроверки желаемого»).
/// </summary>
public interface IRecheckScheduler
{
    /// <summary>
    /// Whether the system already holds the job.
    /// </summary>
    bool IsScheduled { get; }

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
