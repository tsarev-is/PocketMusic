namespace PocketMusic.Core.Playback;

/// <summary>
/// Two players behind one media session. The lead holds the window of the queue; the other one prepares the next track before a
/// crossfade and becomes the lead when it starts, while the old lead plays out the end of its track and then frees its decoder.
/// Only the lead handles audio focus. Used on the thread of the players.
/// </summary>
public sealed class CrossfadeDeck : ICrossfadeDeck
{
    private readonly IDeckPlayer[] _players;
    private int _lead;
    private float _volume = 1;
    private float _leadMix = 1;
    private float _outgoingMix;

    // Whether the other player holds a prepared or a fading track: its decoder and list are ours to free, whatever its state.
    private bool _incomingHeld;
    private bool _outgoingHeld;

    /// <summary>
    /// Creates the deck; the first player is the lead.
    /// </summary>
    /// <param name="first">
    /// The player that leads at the start.
    /// </param>
    /// <param name="second">
    /// The player that prepares the next track.
    /// </param>
    public CrossfadeDeck(IDeckPlayer first, IDeckPlayer second)
    {
        _players = [first, second];
        first.HandleAudioFocus(true);
        second.HandleAudioFocus(false);
        second.SetVolume(0);
    }

    /// <summary>
    /// Raised when the other player has become the lead; the media session follows it.
    /// </summary>
    public event Action<int>? LeadChanged;

    /// <summary>
    /// The index of the lead, 0 or 1.
    /// </summary>
    public int LeadIndex => _lead;

    /// <summary>
    /// The player of the queue.
    /// </summary>
    public IDeckPlayer Lead => _players[_lead];

    private IDeckPlayer Other => _players[1 - _lead];

    /// <inheritdoc />
    public long LeadPositionMs => Lead.PositionMs;

    /// <inheritdoc />
    public long? LeadDurationMs => Lead.DurationMs;

    /// <inheritdoc />
    public bool LeadPlaying => Lead.PlayWhenReady && Lead.State is DeckPlayerState.Ready or DeckPlayerState.Buffering;

    /// <inheritdoc />
    public bool LeadSuppressed => Lead.PlayWhenReady && Lead.Suppressed;

    /// <inheritdoc />
    public long? LeadEntryId => Lead.ItemCount == 0 ? null : Lead.EntryAt(Lead.CurrentIndex);

    /// <inheritdoc />
    public long? LeadNextEntryId
    {
        get
        {
            var next = Lead.CurrentIndex + 1;
            return Lead.ItemCount == 0 || next >= Lead.ItemCount ? null : Lead.EntryAt(next);
        }
    }

    /// <inheritdoc />
    public IncomingState Incoming { get; private set; }

    /// <inheritdoc />
    public long? IncomingDurationMs => Incoming == IncomingState.Ready ? Other.DurationMs : null;

    /// <inheritdoc />
    public bool OutgoingActive { get; private set; }

    /// <inheritdoc />
    public long OutgoingPositionMs => Other.PositionMs;

    /// <summary>
    /// Whether a player is the lead.
    /// </summary>
    /// <param name="index">
    /// The index of the player, 0 or 1.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the lead.
    /// </returns>
    public bool IsLead(int index) => index == _lead;

    /// <summary>
    /// Sets the volume both crossfade gains are applied to: the sleep timer, the equalizer switch and the soft fades.
    /// </summary>
    /// <param name="volume">
    /// The volume, from 0 to 1.
    /// </param>
    public void SetVolume(float volume)
    {
        _volume = volume;
        Apply();
    }

    /// <inheritdoc />
    public void PrepareIncoming(long positionMs = 0)
    {
        if (_outgoingHeld || _incomingHeld)
            return;
        var index = Lead.CurrentIndex + 1;
        if (Lead.ItemCount == 0 || index >= Lead.ItemCount)
            return;

        var other = Other;
        other.SetVolume(0);
        other.RepeatOne = false;
        other.PauseAtEnd = false;
        other.PrepareFrom(Lead, index, positionMs);
        _incomingHeld = true;
        Incoming = IncomingState.Preparing;
    }

    /// <inheritdoc />
    public void CancelIncoming()
    {
        Incoming = IncomingState.None;
        if (!_incomingHeld)
            return;
        _incomingHeld = false;
        Release(Other);
    }

    /// <inheritdoc />
    public void StartIncoming()
    {
        if (!_incomingHeld || Incoming != IncomingState.Ready)
            throw new InvalidOperationException("The next track is not ready.");

        var outgoing = Lead;
        var incoming = Other;
        var current = outgoing.CurrentIndex;
        var count = outgoing.ItemCount;

        _leadMix = 0;
        _outgoingMix = 1;
        incoming.SetVolume(0);
        incoming.Play();
        // The incoming player takes over the window around its item: everything up to and including the track that fades out
        // before it, the rest after it. Adding items does not touch the item that plays.
        incoming.InsertFrom(0, outgoing, 0, current + 1);
        if (current + 2 < count)
            incoming.InsertFrom(incoming.ItemCount, outgoing, current + 2, count);
        incoming.RepeatOne = outgoing.RepeatOne;
        incoming.PauseAtEnd = outgoing.PauseAtEnd;

        // The outgoing player keeps only the end of its track.
        if (current + 1 < count)
            outgoing.RemoveItems(current + 1, count);
        outgoing.RepeatOne = false;
        outgoing.PauseAtEnd = false;

        // Audio focus moves with the lead: the old one gives it up first, so the new request does not take it from our own player.
        outgoing.HandleAudioFocus(false);
        incoming.HandleAudioFocus(true);

        _lead = 1 - _lead;
        _incomingHeld = false;
        _outgoingHeld = true;
        Incoming = IncomingState.None;
        OutgoingActive = true;
        Apply();
        LeadChanged?.Invoke(_lead);
    }

    /// <inheritdoc />
    public void SetMix(float lead, float outgoing)
    {
        _leadMix = Math.Clamp(lead, 0, 1);
        _outgoingMix = Math.Clamp(outgoing, 0, 1);
        Apply();
    }

    /// <inheritdoc />
    public void ReleaseOutgoing()
    {
        OutgoingActive = false;
        _leadMix = 1;
        _outgoingMix = 0;
        if (_outgoingHeld)
        {
            _outgoingHeld = false;
            Release(Other);
        }

        Apply();
    }

    /// <summary>
    /// Takes in a state change of a player.
    /// </summary>
    /// <param name="index">
    /// The index of the player.
    /// </param>
    public void OnState(int index)
    {
        if (index == _lead)
        {
            // A transient loss of focus or a pause silences the track that fades out at once; the crossfader frees it at its next step.
            if (_outgoingHeld && (!Lead.PlayWhenReady || Lead.Suppressed))
            {
                OutgoingActive = false;
                Other.SetVolume(0);
            }

            return;
        }

        var player = _players[index];
        if (_incomingHeld && Incoming == IncomingState.Preparing && player.State == DeckPlayerState.Ready)
            Incoming = IncomingState.Ready;
        else if (_outgoingHeld && player.State is DeckPlayerState.Ended or DeckPlayerState.Idle)
        {
            OutgoingActive = false;
            player.SetVolume(0);
        }
    }

    /// <summary>
    /// Takes in an error of the player that is not the lead: the next track could not be prepared, or the old one failed while it
    /// faded out.
    /// </summary>
    /// <param name="index">
    /// The index of the player.
    /// </param>
    public void OnSideError(int index)
    {
        if (index == _lead)
            return;
        if (_outgoingHeld)
        {
            OutgoingActive = false;
            Other.SetVolume(0);
        }
        else if (_incomingHeld)
        {
            Incoming = IncomingState.Failed;
        }
    }

    private void Apply()
    {
        Lead.SetVolume(_volume * _leadMix);
        if (_outgoingHeld)
            Other.SetVolume(OutgoingActive ? _volume * _outgoingMix : 0);
    }

    private static void Release(IDeckPlayer player)
    {
        player.SetVolume(0);
        player.Pause();
        player.StopAndClear();
    }
}
