namespace PocketMusic.Core.Playback;

/// <summary>
/// The ordered source tracks and selected starting index for a play command.
/// </summary>
public sealed record QueueContext(QueueSource Source, IReadOnlyList<long> TrackIds, int StartIndex = 0, bool Shuffle = false);
