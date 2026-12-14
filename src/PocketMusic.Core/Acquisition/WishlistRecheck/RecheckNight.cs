using PocketMusic.Core.Background;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// The night of the recheck by the local time of the phone: from 01:00 to 06:00. The zone is read at
/// each question, so a change of the time zone moves the night with it.
/// </summary>
/// <param name="time">
/// The clock and the zone.
/// </param>
public sealed class RecheckNight(TimeProvider time)
{
    /// <summary>
    /// The wait before a pass that music or the phone stopped goes on.
    /// </summary>
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan From = TimeSpan.FromHours(1);
    private static readonly TimeSpan To = TimeSpan.FromHours(6);

    // A pass the owner has started by day: the system stops a job after about ten minutes.
    private static readonly TimeSpan Asked = TimeSpan.FromMinutes(8);

    private bool IsNight => time.GetLocalNow().TimeOfDay is var now && now >= From && now < To;

    /// <summary>
    /// Whether it is night now, or the owner has asked for a pass right away.
    /// </summary>
    public bool IsOpen => IsNight || OwnerRun.IsAsked;

    /// <summary>
    /// The moment this night began; during the day, the last one.
    /// </summary>
    public DateTimeOffset Start
    {
        get
        {
            var now = time.GetLocalNow();
            return At(now.TimeOfDay >= From ? now.Date : now.Date.AddDays(-1), From);
        }
    }

    /// <summary>
    /// The day of the night (yyyy-MM-dd), the key of what is counted once a night.
    /// </summary>
    internal string Day => Start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// What is left of this night.
    /// </summary>
    public TimeSpan UntilEnd => IsNight ? At(time.GetLocalNow().Date, To) - time.GetUtcNow() : OwnerRun.IsAsked ? Asked : TimeSpan.Zero;

    /// <summary>
    /// The wait for the nearest night: none when it is night now.
    /// </summary>
    public TimeSpan UntilOpen => IsOpen ? TimeSpan.Zero : UntilNext;

    /// <summary>
    /// The wait for the beginning of the next night.
    /// </summary>
    public TimeSpan UntilNext
    {
        get
        {
            var now = time.GetLocalNow();
            return At(now.TimeOfDay < From ? now.Date : now.Date.AddDays(1), From) - now;
        }
    }

    /// <summary>
    /// The wait for another try: 15 minutes while the night has them, the next night otherwise.
    /// </summary>
    public TimeSpan UntilRetry => UntilEnd > Retry ? Retry : UntilNext;

    // The offset is the one of that moment: the night keeps its hours when the clocks change.
    private DateTimeOffset At(DateTime day, TimeSpan clock)
    {
        var zone = time.LocalTimeZone;
        var local = DateTime.SpecifyKind(day.Date + clock, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(30);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
