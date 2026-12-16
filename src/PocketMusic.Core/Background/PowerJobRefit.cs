namespace PocketMusic.Core.Background;

/// <summary>
/// A job of the system as the power sees it.
/// </summary>
/// <param name="NeedsCharger">
/// Whether it asks for the charger.
/// </param>
/// <param name="IsPeriodic">
/// Whether the system repeats it.
/// </param>
/// <param name="At">
/// The moment it was armed for, which also tells one schedule of a job from the next; <see langword="null"/> when the job does not tell it.
/// </param>
/// <param name="MinLatency">
/// How long it was told to wait when it was scheduled; when that was is not known.
/// </param>
public readonly record struct PowerJob(bool NeedsCharger, bool IsPeriodic, DateTimeOffset? At, TimeSpan MinLatency);

/// <summary>
/// The system scheduler as <see cref="PowerJobRefit"/> sees it.
/// </summary>
public interface IPowerJobTable
{
    /// <summary>
    /// The jobs that keep to the power and wait now.
    /// </summary>
    IReadOnlyList<int> Pending { get; }

    /// <summary>
    /// Reads a job that waits.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/> when there is none.
    /// </returns>
    PowerJob? Find(int jobId);

    /// <summary>
    /// Schedules a waiting job anew with the power it needs now; everything else stays as it is.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="wait">
    /// How long it waits at least; a periodic job keeps its period instead.
    /// </param>
    void Schedule(int jobId, TimeSpan wait);
}

/// <summary>
/// Moves the waiting jobs after «Работать от батареи» has changed, and brings back those that had to end as soon as they may work.
/// </summary>
/// <param name="table">
/// The system scheduler.
/// </param>
/// <param name="needsCharger">
/// Whether a job asks for the charger now.
/// </param>
/// <param name="mayWork">
/// Whether a job may work now.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
/// <param name="gate">
/// Held by whoever reads a job and then schedules or cancels it.
/// </param>
public sealed class PowerJobRefit(IPowerJobTable table, Func<bool> needsCharger, Func<bool> mayWork, TimeProvider clock, Lock gate)
{
    /// <summary>
    /// The wait before a job comes back: the owner who looks something up and returns does not start the jobs each time.
    /// </summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMinutes(1);

    private readonly Dictionary<int, int> _running = [];

    // The jobs that had to end, with the schedule each of them ran by.
    private readonly Dictionary<int, DateTimeOffset?> _waiting = [];

    /// <summary>
    /// A run of a job begins.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    public void Begin(int jobId)
    {
        lock (gate)
        {
            _running[jobId] = _running.GetValueOrDefault(jobId) + 1;
            _waiting.Remove(jobId);
        }
    }

    /// <summary>
    /// A run of a job has ended, and the system knows it.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="at">
    /// The moment the run was armed for.
    /// </param>
    /// <param name="goesOn">
    /// Whether the run had to end and the system was asked to bring it back.
    /// </param>
    public void End(int jobId, DateTimeOffset? at, bool goesOn)
    {
        lock (gate)
        {
            if (_running.GetValueOrDefault(jobId) is > 1 and var count)
            {
                _running[jobId] = count - 1;
            }
            else
            {
                _running.Remove(jobId);
            }

            if (goesOn)
            {
                _waiting[jobId] = at;
            }

            GoOn();
            Refit(jobId, hasRun: true);
        }
    }

    /// <summary>
    /// Brings back the jobs that had to end once they may work. The system alone would wait longer after every attempt. A job that was armed anew
    /// meanwhile keeps its new time, and a periodic job is left to the system: its period would begin anew.
    /// </summary>
    public void GoOn()
    {
        lock (gate)
        {
            if (!mayWork())
            {
                return;
            }

            foreach (var (jobId, at) in _waiting.Where(job => !_running.ContainsKey(job.Key)).ToArray())
            {
                _waiting.Remove(jobId);
                if (table.Find(jobId) is { IsPeriodic: false } job && job.At == at)
                {
                    table.Schedule(jobId, Settle);
                }
            }
        }
    }

    /// <summary>
    /// Moves every waiting job to the power it needs now.
    /// </summary>
    public void Refit()
    {
        lock (gate)
        {
            foreach (var jobId in table.Pending)
            {
                Refit(jobId, hasRun: false);
            }
        }
    }

    private void Refit(int jobId, bool hasRun)
    {
        // A job scheduled again is stopped while it runs: it is looked at once it has ended.
        if (_running.ContainsKey(jobId) || table.Find(jobId) is not { } job || job.NeedsCharger == needsCharger())
        {
            return;
        }

        if (job is { IsPeriodic: false, At: { } at })
        {
            var wait = at - clock.GetUtcNow();
            table.Schedule(jobId, wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
        }
        else if (job.IsPeriodic || hasRun || job.MinLatency <= TimeSpan.Zero)
        {
            table.Schedule(jobId, TimeSpan.Zero);
        }

        // Nobody can tell when a job of an earlier version comes due: it keeps its place and follows the power after its first run, which looks at the
        // power itself.
    }
}
