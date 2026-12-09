namespace PocketMusic.Core.Text;

/// <summary>
/// Formats playback times, collection durations and spoken time labels in Russian.
/// </summary>
public static class RuDuration
{
    /// <summary>
    /// Formats elapsed playback time with zero-padded seconds.
    /// </summary>
    public static string Track(TimeSpan time) => time.TotalHours >= 1
        ? FormattableString.Invariant($"{(long)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}")
        : FormattableString.Invariant($"{time.Minutes}:{time.Seconds:D2}");

    /// <summary>
    /// Formats the remaining playback time with a leading minus sign.
    /// </summary>
    public static string Remaining(TimeSpan time) => "−" + Track(time.Duration());

    /// <summary>
    /// Formats a collection duration in whole days, hours and minutes.
    /// </summary>
    public static string Total(TimeSpan time)
    {
        if (time == TimeSpan.Zero) return "0 мин";
        if (time.Days > 0) return $"{time.Days} сут" + (time.Hours == 0 ? "" : $" {time.Hours} ч");
        if (time.Hours > 0) return $"{time.Hours} ч" + (time.Minutes == 0 ? "" : $" {time.Minutes} мин");
        return $"{Math.Max(1, time.Minutes)} мин";
    }

    /// <summary>
    /// Formats the total duration in the genitive case for a spoken seek position.
    /// </summary>
    public static string SpokenGenitive(TimeSpan time) => Spoken(time, new("часа", "часов", "часов"),
        new("минуты", "минут", "минут"), new("секунды", "секунд", "секунд"));

    /// <summary>
    /// Formats a duration as a sequence of inflected time units.
    /// </summary>
    public static string Spoken(TimeSpan time) => Spoken(time, RuPlural.Hour, RuPlural.Minute, RuPlural.Second);

    private static string Spoken(TimeSpan time, RuPlural hour, RuPlural minute, RuPlural second)
    {
        List<string> parts = [];
        if (time.TotalHours >= 1) parts.Add(hour.Count((long)time.TotalHours));
        if (time.Minutes > 0) parts.Add(minute.Count(time.Minutes));
        if (time.Seconds > 0 || parts.Count == 0) parts.Add(second.Count(time.Seconds));
        return string.Join(" ", parts);
    }
}
