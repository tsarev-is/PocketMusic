namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// What a night job of the generated lists waits for.
/// </summary>
public enum EditionJobKind
{
    /// <summary>
    /// The editions, as soon as the phone has the power: on the charger, or on battery when that is allowed.
    /// </summary>
    Charging,

    /// <summary>
    /// The same editions, while the phone is idle.
    /// </summary>
    Idle,

    /// <summary>
    /// What needs an unmetered network: the feed of new releases and, without a sound model, the candidates for «Можно скачать».
    /// </summary>
    Network,

    /// <summary>
    /// The candidates with their fragments from midnight on, over an unmetered network, as soon as the phone has the power.
    /// </summary>
    ShelfCharging,

    /// <summary>
    /// The same candidates, while the phone is idle.
    /// </summary>
    ShelfIdle,

    /// <summary>
    /// «Сейчас подходит», every four hours, without the charger.
    /// </summary>
    Slots,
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
/// <remarks>
/// A search for candidates that has not finished goes on the same night: the system lets a job run for minutes, the search takes longer.
/// </remarks>
public sealed class EditionJobs(IEditionJobTable table, IReadOnlyDictionary<EditionJobKind, (int First, int Second)> ids, TimeProvider clock)
{
    /// <summary>
    /// The wait before a search for candidates that did not finish goes on.
    /// </summary>
    internal static readonly TimeSpan GoOn = TimeSpan.FromMinutes(5);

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
    /// Arms what is missing for the next night and moves what was armed by another time zone. A search for candidates that was never armed begins at once
    /// when its night is already here.
    /// </summary>
    /// <param name="network">
    /// Whether the owner allows a request the network job makes; without one the job does not exist.
    /// </param>
    /// <param name="shelf">
    /// Whether the owner allows «Кандидаты "Открытий"».
    /// </param>
    /// <param name="editions">
    /// Whether the mixes are made by themselves; without that their jobs do not exist.
    /// </param>
    public void Arm(bool network, bool shelf = false, bool editions = true) => Arm(network, shelf, editions, null);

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
    /// <param name="shelf">
    /// Whether the owner allows «Кандидаты "Открытий"».
    /// </param>
    /// <param name="editions">
    /// Whether the mixes are made by themselves; without that their jobs do not exist.
    /// </param>
    public void Ended(int jobId, bool made, bool network, bool shelf = false, bool editions = true)
    {
        var kind = KindOf(jobId);
        EditionJobKind? twin = kind switch
        {
            EditionJobKind.ShelfCharging => EditionJobKind.ShelfIdle,
            EditionJobKind.ShelfIdle => EditionJobKind.ShelfCharging,
            EditionJobKind.Charging => EditionJobKind.Idle,
            EditionJobKind.Idle => EditionJobKind.Charging,
            _ => null,
        };
        if (made && twin is { } other)
        {
            Cancel(other);
        }

        Arm(network, shelf, editions, jobId, !made && twin is not null && IsShelf(kind!.Value) ? kind : null);
    }

    private static bool IsShelf(EditionJobKind kind) => kind is EditionJobKind.ShelfCharging or EditionJobKind.ShelfIdle;

    private void Arm(bool network, bool shelf, bool editions, int? ending, EditionJobKind? unfinished = null)
    {
        var now = clock.GetUtcNow();
        var zone = clock.LocalTimeZone;
        foreach (var (kind, (first, second)) in ids)
        {
            if (kind == EditionJobKind.Network && !network || IsShelf(kind) && !shelf || kind is EditionJobKind.Charging or EditionJobKind.Idle or EditionJobKind.Slots && !editions)
            {
                Cancel(kind);
                continue;
            }

            var at = IsShelf(kind) ? EditionSchedule.NextMidnight(now, zone) : kind == EditionJobKind.Slots ? EditionSchedule.NextSlot(now, zone) : EditionSchedule.NextNight(now, zone);
            if (kind == unfinished && TimeZoneInfo.ConvertTime(now + GoOn, zone).Hour < DiscoveryShelf.SoundNightEnd)
            {
                at = now + GoOn;
            }

            // Nobody has searched this night when both jobs of the shelf are missing and none of them ends now.
            var tonight = IsShelf(kind) && (ending is not { } job || KindOf(job) is not { } ended || !IsShelf(ended)) &&
                TimeZoneInfo.ConvertTime(now, zone).Hour < DiscoveryShelf.SoundNightEnd;
            var armed = false;
            foreach (var id in new[] { first, second }.Where(id => id != ending))
            {
                if (table.PendingFor(id) is not { } pending)
                {
                    continue;
                }

                // A search that goes on tonight is sooner than the next midnight and stays. A midnight of another time zone may be sooner, too, but by day.
                var isWrong = IsShelf(kind) ? pending > at || TimeZoneInfo.ConvertTime(pending, zone).Hour >= DiscoveryShelf.SoundNightEnd : pending != at;
                if (armed || pending > now && isWrong)
                {
                    table.Cancel(id);
                    continue;
                }

                armed = true;
            }

            if (!armed)
            {
                table.Schedule(first == ending ? second : first, kind, tonight ? now : at);
            }
        }
    }

    private void Cancel(EditionJobKind kind)
    {
        table.Cancel(ids[kind].First);
        table.Cancel(ids[kind].Second);
    }
}
