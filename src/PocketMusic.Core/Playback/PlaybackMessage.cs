namespace PocketMusic.Core.Playback;

/// <summary>
/// A one-time playback notice, optionally carrying the affected track, an undo token and the number of tracks it concerns.
/// </summary>
public sealed record PlaybackMessage(PlaybackMessageKind Kind, string? Title = null, long? TrackId = null, Guid? UndoToken = null,
    int Count = 0);
