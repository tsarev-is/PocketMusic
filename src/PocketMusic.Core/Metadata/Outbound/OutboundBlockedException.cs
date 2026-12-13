namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The registry denied an outbound request.
/// </summary>
public sealed class OutboundBlockedException() : InvalidOperationException("OUT-001: outbound operation blocked.");
