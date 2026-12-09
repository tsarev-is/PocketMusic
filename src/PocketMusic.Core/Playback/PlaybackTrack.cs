namespace PocketMusic.Core.Playback;

/// <summary>
/// The playable file and metadata for a library track.
/// </summary>
public sealed record PlaybackTrack(long TrackId, string Title, string? Path,
    long? ReleaseId = null, string? Artist = null, string? Album = null, string? ArtworkHash = null,
    long? DurationMs = null, ReplayGainTags? Gain = null, long RecordingId = 0);
