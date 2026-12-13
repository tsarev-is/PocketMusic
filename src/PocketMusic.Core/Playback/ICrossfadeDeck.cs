namespace PocketMusic.Core.Playback;

/// <summary>
/// The state of the second player that prepares the next track for a crossfade.
/// </summary>
public enum IncomingState
{
    /// <summary>
    /// Nothing is prepared.
    /// </summary>
    None,

    /// <summary>
    /// The next track is being prepared.
    /// </summary>
    Preparing,

    /// <summary>
    /// The next track is ready to start at its beginning.
    /// </summary>
    Ready,

    /// <summary>
    /// The next track could not be prepared (the file is gone, no access, a decoder error).
    /// </summary>
    Failed,
}

/// <summary>
/// Two players behind one media session: the lead plays the queue, the other one prepares the next track and, once a crossfade
/// starts, becomes the lead while the old lead plays out the end of its track. Used on the thread of the players.
/// </summary>
public interface ICrossfadeDeck
{
    /// <summary>
    /// The position of the lead in its track.
    /// </summary>
    long LeadPositionMs { get; }

    /// <summary>
    /// The length of the track of the lead, when known.
    /// </summary>
    long? LeadDurationMs { get; }

    /// <summary>
    /// Whether the lead is asked to play and is ready or buffering.
    /// </summary>
    bool LeadPlaying { get; }

    /// <summary>
    /// Whether the system holds the lead silent while it is asked to play (a transient loss of audio focus): nothing may sound then.
    /// </summary>
    bool LeadSuppressed { get; }

    /// <summary>
    /// The queue entry of the track of the lead.
    /// </summary>
    long? LeadEntryId { get; }

    /// <summary>
    /// The queue entry of the item after the track of the lead in its list.
    /// </summary>
    long? LeadNextEntryId { get; }

    /// <summary>
    /// The state of the next track on the second player.
    /// </summary>
    IncomingState Incoming { get; }

    /// <summary>
    /// The measured length of the prepared next track, when it is ready and known.
    /// </summary>
    long? IncomingDurationMs { get; }

    /// <summary>
    /// Whether the old lead still plays out its track.
    /// </summary>
    bool OutgoingActive { get; }

    /// <summary>
    /// The position of the old lead in its track.
    /// </summary>
    long OutgoingPositionMs { get; }

    /// <summary>
    /// Prepares the item after the track of the lead on the second player: paused and silent at the requested position.
    /// </summary>
    /// <param name="positionMs">
    /// Where the next track starts.
    /// </param>
    void PrepareIncoming(long positionMs = 0);

    /// <summary>
    /// Drops the prepared track and frees the decoder of the second player.
    /// </summary>
    void CancelIncoming();

    /// <summary>
    /// Starts the prepared track silently and makes its player the lead with the whole window; the old lead goes on with the end of
    /// its track only.
    /// </summary>
    void StartIncoming();

    /// <summary>
    /// Sets the crossfade gains.
    /// </summary>
    /// <param name="lead">
    /// The gain of the lead, from 0 to 1.
    /// </param>
    /// <param name="outgoing">
    /// The gain of the old lead, from 0 to 1.
    /// </param>
    void SetMix(float lead, float outgoing);

    /// <summary>
    /// Stops the old lead and frees its decoder.
    /// </summary>
    void ReleaseOutgoing();
}
