namespace PocketMusic.Core.Playback;

/// <summary>
/// The basis for the gain selected for a queue entry.
/// </summary>
/// <remarks>
/// <see cref="Estimated"/>: a network track that is not measured yet, taken as a loud master.
/// </remarks>
public enum LoudnessBasis { Off, NoData, Track, Album, Unavailable, Estimated }
