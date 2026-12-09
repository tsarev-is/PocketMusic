namespace PocketMusic.Core.Playback;

/// <summary>
/// A one-time playback notice, optionally carrying the affected track and an undo token.
/// </summary>
public sealed record PlaybackMessage(PlaybackMessageKind Kind, string? Title = null, long? TrackId = null, Guid? UndoToken = null);
