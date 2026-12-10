namespace PocketMusic.ViewModels;

/// <summary>
/// A day heading or an operation in the virtualized outbound journal.
/// </summary>
/// <param name="Text">
/// Localized date or operation details.
/// </param>
/// <param name="Detail">
/// Service, time and result for an operation. Day headings have no detail.
/// </param>
/// <param name="HeadingId">
/// Stable identifier used by Android to mark this date as an accessibility heading.
/// </param>
public sealed record OutboundLogRow(string Text, string? Detail = null, string? HeadingId = null)
{
    /// <summary>
    /// Whether this row introduces a day.
    /// </summary>
    public bool IsHeading => Detail is null;
}
