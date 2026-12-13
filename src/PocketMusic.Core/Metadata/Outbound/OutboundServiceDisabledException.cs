namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The owner disabled the provider or automatic update check.
/// </summary>
public sealed class OutboundServiceDisabledException() : InvalidOperationException("Outbound service is disabled.");
