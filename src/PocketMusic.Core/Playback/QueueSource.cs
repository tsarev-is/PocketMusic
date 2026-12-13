namespace PocketMusic.Core.Playback;

/// <summary>
/// Identifies the list that supplied the source part of the queue.
/// </summary>
public sealed record QueueSource(string Type, string? Id = null, string? Title = null);
