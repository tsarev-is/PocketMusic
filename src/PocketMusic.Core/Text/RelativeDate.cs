namespace PocketMusic.Core.Text;

/// <summary>
/// Describes dates relative to the phone's today in the interface language.
/// </summary>
/// <param name="clock">
/// The clock.
/// </param>
/// <param name="zone">
/// The time zone of the phone.
/// </param>
public sealed class RelativeDate(TimeProvider clock, TimeZoneInfo zone)
{
    /// <summary>
    /// Describes a moment.
    /// </summary>
    /// <param name="instant">
    /// The moment.
    /// </param>
    /// <returns>
    /// «today», «yesterday», «2 days ago» or the date.
    /// </returns>
    public string Format(DateTimeOffset instant) => TextFormat.Current.RelativeDate(instant, clock.GetUtcNow(), zone);
}
