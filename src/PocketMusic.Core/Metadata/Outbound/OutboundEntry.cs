namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// One outbound attempt. Unknown operation and provider labels are represented by null.
/// </summary>
public sealed record OutboundEntry(OutboundOperation? Operation, OutboundProvider? Provider, DateTimeOffset At, bool Ok, bool Blocked, bool Cancelled = false);
