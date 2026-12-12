namespace PocketMusic.Core.Playback;

/// <summary>
/// The playable file and metadata for a library track.
/// </summary>
public sealed record PlaybackTrack(long TrackId, string Title, string? Path,
    long? ReleaseId = null, string? Artist = null, string? Album = null, string? ArtworkHash = null,
    long? DurationMs = null, ReplayGainTags? Gain = null, long RecordingId = 0)
{
    /// <summary>
    /// Key and boundaries measured on this copy, when available.
    /// </summary>
    public Analysis.TransitionAnalysis? Transition { get; init; }

    /// <summary>
    /// Tempo of this recording from the active sound model.
    /// </summary>
    public double? Bpm { get; init; }

    /// <summary>
    /// Gets whether the file is a downloaded WebM that can be replaced by download repair.
    /// </summary>
    public bool IsDownloadedWebm { get; init; }

    /// <summary>
    /// Signed offset from recording lyrics to the timing of this playable file.
    /// </summary>
    public long LyricsOffsetMs { get; init; }

    /// <summary>
    /// The stable ID (<c>Source:Id</c>) of a track outside the collection; <see cref="Path"/> holds its address for the player then, and no
    /// file. <see langword="null"/> for a library track.
    /// </summary>
    public string? NetworkId { get; init; }

    /// <summary>
    /// The owner answered «Никогда» about a track outside the collection: it is passed over in every queue.
    /// </summary>
    public bool IsRefused { get; init; }

    /// <summary>
    /// The disc of the track in its release, when the tags give it.
    /// </summary>
    public int? DiscNumber { get; init; }

    /// <summary>
    /// The number of the track on its disc, when the tags give it.
    /// </summary>
    public int? TrackNumber { get; init; }
}
