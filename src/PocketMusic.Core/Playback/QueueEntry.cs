namespace PocketMusic.Core.Playback;

/// <summary>
/// A distinct queue occurrence of a library track.
/// </summary>
public sealed record QueueEntry(long EntryId, long TrackId, QueuePart Part, int SourceIndex = -1);
