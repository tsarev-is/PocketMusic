namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// What a night job of the generated lists waits for.
/// </summary>
public enum EditionJobKind
{
    /// <summary>
    /// The editions, on the charger.
    /// </summary>
    Charging,

    /// <summary>
    /// The same editions, while the phone is idle.
    /// </summary>
    Idle,

    /// <summary>
    /// What needs an unmetered network: the feed of new releases and the candidates for «Можно скачать».
    /// </summary>
    Network,
}

/// <summary>
/// The system scheduler as the night jobs see it.
/// </summary>
public interface IEditionJobTable
{
    /// <summary>
    /// Reads a job that waits for its time or its condition.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// The moment it was armed for, or <see langword="null"/> when there is no such job.
    /// </returns>
    DateTimeOffset? PendingFor(int jobId);

    /// <summary>
    /// Arms a job, in place of one with the same number.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="kind">
    /// What it waits for besides the time.
    /// </param>
    /// <param name="at">
    /// The moment before which it does not run.
    /// </param>
    void Schedule(int jobId, EditionJobKind kind, DateTimeOffset at);

    /// <summary>
    /// Takes a job away.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    void Cancel(int jobId);
}

/// <summary>
/// Arms the night jobs. Every kind has two numbers: a job that ends arms the next night under the other one, because the system still
/// counts the ending job as pending under its own. Each job remembers the moment it was armed for, so a change of the time zone moves
/// the jobs that have not come due; one that has waits for its condition and stays.
/// </summary>
/// <param name="table">
/// The system scheduler.
/// </param>
/// <param name="ids">
/// The two numbers of every kind.
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
public sealed class EditionJobs(IEditionJobTable table, IReadOnlyDictionary<EditionJobKind, (int First, int Second)> ids, TimeProvider clock)
{
    /// <summary>
    /// What a job does.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// Its kind, or <see langword="null"/> for a job of something else.
    /// </returns>
    public EditionJobKind? KindOf(int jobId)
    {
        foreach (var (kind, (first, second)) in ids)
        {
            if (jobId == first || jobId == second)
            {
                return kind;
            }
        }

        return null;
    }

    /// <summary>
    /// Arms what is missing for the next night and moves what was armed by another time zone.
    /// </summary>
    /// <param name="network">
    /// Whether the owner allows a request the network job makes; without one the job does not exist.
    /// </param>
    public void Arm(bool network) => Arm(network, null);

    /// <summary>
    /// Arms the next night after a job has ended.
    /// </summary>
    /// <param name="jobId">
    /// The job that ends.
    /// </param>
    /// <param name="made">
    /// Whether it did its work: then the same work under the other condition is not needed this night.
    /// </param>
    /// <param name="network">
    /// Whether the owner allows a request the network job makes.
    /// </param>
    public void Ended(int jobId, bool made, bool network)
    {
        EditionJobKind? twin = KindOf(jobId) switch
        {
            EditionJobKind.Charging => EditionJobKind.Idle,
            EditionJobKind.Idle => EditionJobKind.Charging,
            _ => null,
        };
        if (made && twin is { } other)
        {
            Cancel(other);
        }

        Arm(network, jobId);
    }

    private void Arm(bool network, int? ending)
    {
        var now = clock.GetUtcNow();
        var at = EditionSchedule.NextNight(now, clock.LocalTimeZone);
        foreach (var (kind, (first, second)) in ids)
        {
            if (kind == EditionJobKind.Network && !network)
            {
                Cancel(kind);
                continue;
            }

            var armed = false;
            foreach (var id in new[] { first, second }.Where(id => id != ending))
            {
                if (table.PendingFor(id) is not { } pending)
                {
                    continue;
                }

                if (armed || pending > now && pending != at)
                {
                    table.Cancel(id);
                    continue;
                }

                armed = true;
            }

            if (!armed)
            {
                table.Schedule(first == ending ? second : first, kind, at);
            }
        }
    }

    private void Cancel(EditionJobKind kind)
    {
        table.Cancel(ids[kind].First);
        table.Cancel(ids[kind].Second);
    }
}
