namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// One outbound attempt. Retired operations keep their stored labels alongside null registry values. <see cref="Host"/> names the initial host of a
/// radio stream or podcast operation.
/// </summary>
public sealed record OutboundEntry(OutboundOperation? Operation, OutboundProvider? Provider, DateTimeOffset At, bool Ok, bool Blocked, bool Cancelled = false,
    string? OperationKey = null, string? ProviderName = null, string? Host = null)
{
    /// <summary>
    /// What exactly went out, beside the provider: the ID of a network track, or the name of an artist outside the collection.
    /// </summary>
    public string? Detail { get; init; }
}
