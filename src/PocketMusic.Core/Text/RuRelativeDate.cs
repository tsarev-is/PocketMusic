using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// Formats library dates relative to the current day in a supplied time zone.
/// </summary>
public sealed class RuRelativeDate(TimeProvider clock, TimeZoneInfo zone)
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// Returns a day-relative label or calendar date in the configured time zone.
    /// </summary>
    public string Format(DateTimeOffset instant)
    {
        var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).Date;
        var date = TimeZoneInfo.ConvertTime(instant, zone).Date;
        return (today - date).Days switch
        {
            0 => "сегодня",
            1 => "вчера",
            >= 2 and <= 6 => RuPlural.Day.Count((today - date).Days) + " назад",
            _ => date.ToString(today.Year == date.Year ? "d MMMM" : "d MMMM yyyy", Russian)
        };
    }
}
