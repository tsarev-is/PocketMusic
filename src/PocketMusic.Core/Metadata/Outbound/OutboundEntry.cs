namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// One outbound attempt. Retired operations keep their stored labels alongside null registry values.
/// </summary>
public sealed record OutboundEntry(OutboundOperation? Operation, OutboundProvider? Provider, DateTimeOffset At, bool Ok, bool Blocked, bool Cancelled = false,
    string? OperationKey = null, string? ProviderName = null);
