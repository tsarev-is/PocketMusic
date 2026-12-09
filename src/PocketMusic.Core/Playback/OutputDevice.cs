namespace PocketMusic.Core.Playback;

/// <summary>
/// The current audio route and its device name when available.
/// </summary>
public sealed record OutputDevice(OutputKind Kind, string? Name = null);
