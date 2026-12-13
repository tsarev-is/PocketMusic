namespace PocketMusic.Core.Playback;

/// <summary>
/// App-facing playback commands and observations backed by the Android media session.
/// </summary>
public interface IPlaybackService
{
    /// <summary>
    /// Gets the latest full playback state.
    /// </summary>
    PlaybackState State { get; }
    /// <summary>
    /// Gets the current playback position in milliseconds for a position poll.
    /// </summary>
    long PositionMs { get; }
    /// <summary>
    /// Raised on the application thread when the playback state changes.
    /// </summary>
    event EventHandler<PlaybackState>? StateChanged;
    /// <summary>
    /// Raised on the application thread for playback messages and undo offers.
    /// </summary>
    event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// Plays the selected track in a new source while retaining the manual upcoming entries.
    /// </summary>
    Task PlayContext(QueueContext context);
    /// <summary>
    /// Replaces history, current track, and upcoming entries with the selected source.
    /// </summary>
    Task ReplaceQueue(QueueContext context);
    /// <summary>
    /// Inserts an ordered block at the front of the manual upcoming entries.
    /// </summary>
    Task PlayNext(IReadOnlyList<long> trackIds, string? title = null);
    /// <summary>
    /// Appends an ordered block to the manual upcoming entries, before the source remainder.
    /// </summary>
    Task AddToEnd(IReadOnlyList<long> trackIds);
    /// <summary>
    /// Removes a history or upcoming entry by queue entry ID.
    /// </summary>
    Task Remove(long entryId);
    /// <summary>
    /// Moves the given upcoming entry one place toward the current track.
    /// </summary>
    Task MoveUp(long entryId);
    /// <summary>
    /// Moves the given upcoming entry one place away from the current track.
    /// </summary>
    Task MoveDown(long entryId);
    /// <summary>
    /// Moves an upcoming entry to a zero-based index within the upcoming list.
    /// </summary>
    Task Move(long entryId, int upcomingIndex);
    /// <summary>
    /// Removes upcoming entries while retaining the current track and history.
    /// </summary>
    Task Clear();
    /// <summary>
    /// Puts the next tracks of a radio or of «Автопродолжение» into the queue; a refill made for another moment of it changes nothing.
    /// </summary>
    Task Refill(QueueRefill refill);
    /// <summary>
    /// Switches «Автопродолжение» of the current queue.
    /// </summary>
    Task SetAutoplay(bool enabled);
    /// <summary>
    /// Starts the given queue entry from the beginning.
    /// </summary>
    Task JumpTo(long entryId);
    /// <summary>
    /// Selects the next playable entry.
    /// </summary>
    Task Next();

    /// <summary>
    /// Moves on from a track the owner answered with «Не сейчас»; the skip itself is not a signal about the taste.
    /// </summary>
    /// <param name="entryId">
    /// The entry the reaction was given to; nothing happens when another one plays by now.
    /// </param>
    /// <returns>
    /// A task that completes when the player has taken the command.
    /// </returns>
    Task SkipForReaction(long entryId);
    /// <summary>
    /// Selects the previous playable entry within the first three seconds, or restarts the current entry.
    /// </summary>
    Task Previous();
    /// <summary>
    /// Seeks within the current track to a position measured in milliseconds.
    /// </summary>
    Task SeekTo(long positionMs);
    /// <summary>
    /// Starts or resumes playback from the current position.
    /// </summary>
    Task Play();
    /// <summary>
    /// Pauses playback and checkpoints the current position.
    /// </summary>
    Task Pause();
    /// <summary>
    /// Enables or disables shuffling the source remainder.
    /// </summary>
    Task SetShuffle(bool enabled);
    /// <summary>
    /// Cycles from Off to All to One and back to Off.
    /// </summary>
    Task CycleRepeat();
    /// <summary>
    /// Sets the ReplayGain mode and preamp in decibels.
    /// </summary>
    Task SetLoudness(LoudnessMode mode, double preampDb = 0);
    /// <summary>
    /// Starts or replaces the process-local sleep timer.
    /// </summary>
    Task SetSleepTimer(SleepChoice choice);
    /// <summary>
    /// Cancels the sleep timer and restores regular player volume.
    /// </summary>
    Task CancelSleepTimer();
    /// <summary>
    /// Requests the system audio output switcher.
    /// </summary>
    Task ShowOutputSwitcher();
    /// <summary>
    /// Undoes the latest queue edit if its token still matches.
    /// </summary>
    Task Undo(Guid token);
    /// <summary>
    /// Saves the current and upcoming tracks in playback order through the playlist repository.
    /// </summary>
    Task SaveQueueAsPlaylist(string name);
    /// <summary>
    /// Rescans the local library and rechecks queue file availability.
    /// </summary>
    Task Rescan();
}
