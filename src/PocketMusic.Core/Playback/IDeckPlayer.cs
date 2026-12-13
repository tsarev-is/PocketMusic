namespace PocketMusic.Core.Playback;

/// <summary>
/// The playback state of one player of the deck.
/// </summary>
public enum DeckPlayerState
{
    /// <summary>
    /// Nothing is prepared, or the player was stopped.
    /// </summary>
    Idle,

    /// <summary>
    /// The player loads data before it can play.
    /// </summary>
    Buffering,

    /// <summary>
    /// The player can play at once.
    /// </summary>
    Ready,

    /// <summary>
    /// The player reached the end of its list.
    /// </summary>
    Ended,
}

/// <summary>
/// One platform player of a <see cref="CrossfadeDeck"/>: a list of queue items, a position and a volume. Used on the thread of the players.
/// </summary>
public interface IDeckPlayer
{
    /// <summary>
    /// The number of items in the list.
    /// </summary>
    int ItemCount { get; }

    /// <summary>
    /// The index of the item that plays.
    /// </summary>
    int CurrentIndex { get; }

    /// <summary>
    /// The position in the item that plays.
    /// </summary>
    long PositionMs { get; }

    /// <summary>
    /// The length of the item that plays, when known.
    /// </summary>
    long? DurationMs { get; }

    /// <summary>
    /// Whether the player is asked to play.
    /// </summary>
    bool PlayWhenReady { get; }

    /// <summary>
    /// The playback state.
    /// </summary>
    DeckPlayerState State { get; }

    /// <summary>
    /// Whether the system holds the player silent while it is asked to play (a transient loss of audio focus).
    /// </summary>
    bool Suppressed { get; }

    /// <summary>
    /// Whether the item that plays repeats.
    /// </summary>
    bool RepeatOne { get; set; }

    /// <summary>
    /// Whether the player pauses at the end of each item.
    /// </summary>
    bool PauseAtEnd { get; set; }

    /// <summary>
    /// The queue entry of an item.
    /// </summary>
    /// <param name="index">
    /// The index in the list.
    /// </param>
    /// <returns>
    /// The entry, or <see langword="null"/> when the item carries none.
    /// </returns>
    long? EntryAt(int index);

    /// <summary>
    /// Sets the output volume.
    /// </summary>
    /// <param name="volume">
    /// From 0 to 1.
    /// </param>
    void SetVolume(float volume);

    /// <summary>
    /// Starts or resumes playback.
    /// </summary>
    void Play();

    /// <summary>
    /// Pauses playback.
    /// </summary>
    void Pause();

    /// <summary>
    /// Replaces the list with one item of another player and prepares it paused.
    /// </summary>
    /// <param name="source">
    /// The player that holds the item.
    /// </param>
    /// <param name="index">
    /// The index of the item there.
    /// </param>
    /// <param name="positionMs">
    /// Where the item starts.
    /// </param>
    void PrepareFrom(IDeckPlayer source, int index, long positionMs);

    /// <summary>
    /// Inserts items of another player without touching the item that plays.
    /// </summary>
    /// <param name="at">
    /// Where they go in this list.
    /// </param>
    /// <param name="source">
    /// The player that holds them.
    /// </param>
    /// <param name="start">
    /// The first index there.
    /// </param>
    /// <param name="end">
    /// The index after the last one there.
    /// </param>
    void InsertFrom(int at, IDeckPlayer source, int start, int end);

    /// <summary>
    /// Removes items that do not play.
    /// </summary>
    /// <param name="start">
    /// The first index.
    /// </param>
    /// <param name="end">
    /// The index after the last one.
    /// </param>
    void RemoveItems(int start, int end);

    /// <summary>
    /// Stops playback, frees the decoder and clears the list.
    /// </summary>
    void StopAndClear();

    /// <summary>
    /// Switches the handling of audio focus by this player.
    /// </summary>
    /// <param name="enabled">
    /// Whether the player requests and follows audio focus.
    /// </param>
    void HandleAudioFocus(bool enabled);
}
