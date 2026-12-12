namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// One outbound attempt. Retired operations keep their stored labels alongside null registry values. <see cref="Host"/> is the station
/// server of «Поток радиостанции», the only operation whose row names its host.
/// </summary>
public sealed record OutboundEntry(OutboundOperation? Operation, OutboundProvider? Provider, DateTimeOffset At, bool Ok, bool Blocked, bool Cancelled = false,
    string? OperationKey = null, string? ProviderName = null, string? Host = null);
