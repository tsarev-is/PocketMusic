namespace PocketMusic.Core.Playback;

/// <summary>
/// The track and album gains in decibels with their optional linear peaks.
/// </summary>
public sealed record ReplayGainTags(double? TrackGain, double? TrackPeak, double? AlbumGain, double? AlbumPeak);
