namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The task must wait for Wi-Fi.
/// </summary>
public sealed class OutboundWifiRequiredException() : InvalidOperationException("This operation is waiting for Wi-Fi.");
