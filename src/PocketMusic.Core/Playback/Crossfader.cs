namespace PocketMusic.Core.Playback;

/// <summary>
/// The start of a crossfade, as the listening journal and the queue need it.
/// </summary>
/// <param name="FromEntryId">
/// The entry whose track fades out.
/// </param>
/// <param name="ToEntryId">
/// The entry whose track fades in and is current from now on.
/// </param>
/// <param name="StartPositionMs">
/// The position of the track that fades out when the crossfade started.
/// </param>
/// <param name="DurationMs">
/// The length of the crossfade.
/// </param>
public sealed record CrossfadeStart(long FromEntryId, long ToEntryId, long StartPositionMs, long DurationMs);

/// <summary>
/// Carries out the planned crossfade on an <see cref="ICrossfadeDeck"/>: prepares the next track
/// <see cref="FadeCurve.PrepareAheadMs"/> before the overlap, starts it when the overlap begins, mixes both by equal power and frees
/// the old track when it ends. A failure falls back to the ordinary gapless transition.
/// </summary>
public sealed class Crossfader
{
    private enum Stage { Idle, Armed, Mixing, Declined }

    private static readonly TimeSpan StepInterval = TimeSpan.FromMilliseconds(FadeCurve.StepMs);
    private readonly ICrossfadeDeck _deck;
    private Stage _stage;
    private TransitionPlan _plan = TransitionPlan.None;
    private TransitionPlan? _armed;
    private bool _late;
    private TransitionPlan? _declined;
    private long _mixStartMs;
    private long _mixDurationMs;

    /// <summary>
    /// Creates the crossfader of a deck.
    /// </summary>
    /// <param name="deck">
    /// The two players.
    /// </param>
    public Crossfader(ICrossfadeDeck deck) => _deck = deck;

    /// <summary>
    /// Raised when the next track has become the lead; the queue moves on to it.
    /// </summary>
    public event Action<CrossfadeStart>? Started;

    /// <summary>
    /// Raised when a crossfade has ended and the old track is freed.
    /// </summary>
    public event Action? Finished;

    /// <summary>
    /// Whether both tracks sound now.
    /// </summary>
    public bool IsMixing => _stage == Stage.Mixing;

    /// <summary>
    /// The plan for the track of the lead and the next one; a change drops a prepared track that no longer follows.
    /// </summary>
    public TransitionPlan Plan
    {
        get => _plan;
        set
        {
            _plan = value;
            if (_stage == Stage.Armed && !StillArmed())
                Cancel();
        }
    }

    /// <summary>
    /// Advances the crossfade.
    /// </summary>
    /// <returns>
    /// When to call again, or <see langword="null"/> while nothing is close (the regular tick of the playback is enough).
    /// </returns>
    public TimeSpan? Step()
    {
        switch (_stage)
        {
            case Stage.Mixing:
                return Mix();
            case Stage.Armed:
                return Armed();
            case Stage.Declined when !Recovered():
                return null;
            default:
                _stage = Stage.Idle;
                _declined = null;
                return Idle();
        }
    }

    /// <summary>
    /// Ends a crossfade at once for a command of the owner (skip, seek, pause, a new queue): the old track stops, the new one plays
    /// at full volume. A prepared track is dropped.
    /// </summary>
    public void Interrupt()
    {
        if (_stage == Stage.Mixing)
            Finish();
        else if (_stage == Stage.Armed)
            Cancel();
        else if (_stage == Stage.Declined && _plan.AudibleEndMs.HasValue)
            _stage = Stage.Idle;
    }

    private TimeSpan? Idle()
    {
        if (_plan.Style != TransitionStyle.Crossfade || !Follows(_plan) || !_deck.LeadPlaying || _deck.LeadSuppressed)
            return null;

        // A seek, restore or settings change can miss the natural fade with plenty of sound still ahead.
        // Keep the chosen end while armed so a slightly late tick cannot move an on-time fade.
        _late = MissedStart();
        if (Remaining(_late) is not { } remaining)
            return null;

        var lead = remaining - _plan.DurationMs;
        if (_late ? remaining < TransitionPlanner.MinimumMs : lead < 0)
        {
            Decline();
            return null;
        }

        if (lead > FadeCurve.PrepareAheadMs)
            return Delay(lead - FadeCurve.PrepareAheadMs);

        _deck.PrepareIncoming(_plan.IncomingStartMs);
        _stage = Stage.Armed;
        _armed = _plan;
        return Delay(lead);
    }

    private TimeSpan? Armed()
    {
        if (!StillArmed())
        {
            Cancel();
            return Idle();
        }

        if (_deck.Incoming == IncomingState.Failed)
        {
            // The next track could not be prepared: the current one plays to its end, the player goes on as without a crossfade.
            _deck.CancelIncoming();
            Decline();
            return null;
        }

        if (Remaining(_late) is not { } remaining)
            return null;

        // The measured lengths win over the catalogue: the overlap is at most a third of either track. A next track whose length
        // cannot be learnt plays gapless.
        var duration = _plan.DurationMs;
        if (_deck.Incoming == IncomingState.Ready)
        {
            if (_deck.IncomingDurationMs is not > 0)
                return Drop();
            duration = Math.Min(duration, _deck.IncomingDurationMs.Value / 3);
            if (_deck.LeadDurationMs is > 0)
                duration = Math.Min(duration, _deck.LeadDurationMs.Value / 3);
            if (duration < TransitionPlanner.MinimumMs)
                return Drop();
        }

        if (remaining > duration)
            return _deck.LeadPlaying && !_deck.LeadSuppressed ? Delay(remaining - duration) : null;
        // Nothing starts while the lead is paused or held silent by a transient loss of focus.
        if (!_deck.LeadPlaying || _deck.LeadSuppressed)
            return null;
        if (_late && remaining < TransitionPlanner.MinimumMs)
            return Drop();
        if (_deck.Incoming != IncomingState.Ready)
            return _late ? StepInterval : Drop();

        var start = new CrossfadeStart(_plan.FromEntryId!.Value, _plan.ToEntryId!.Value, _deck.LeadPositionMs,
            Math.Min(duration, remaining));
        _deck.StartIncoming();
        _deck.SetMix(0, 1);
        _stage = Stage.Mixing;
        _armed = null;
        _mixStartMs = start.StartPositionMs;
        _mixDurationMs = start.DurationMs;
        Started?.Invoke(start);
        return StepInterval;

        TimeSpan? Drop()
        {
            _deck.CancelIncoming();
            Decline();
            return null;
        }
    }

    private TimeSpan? Mix()
    {
        if (!_deck.OutgoingActive || !_deck.LeadPlaying || _deck.LeadSuppressed)
        {
            // The old track ended or failed, the music was paused or lost focus for a moment: the old track stops at once and the new
            // one goes on alone at full volume.
            Finish();
            return Step();
        }

        var elapsed = _deck.OutgoingPositionMs - _mixStartMs;
        if (elapsed >= _mixDurationMs)
        {
            Finish();
            return Step();
        }

        var (outgoing, incoming) = FadeCurve.Crossfade(elapsed, _mixDurationMs);
        _deck.SetMix(incoming, outgoing);
        return StepInterval;
    }

    private void Finish()
    {
        _deck.SetMix(1, 0);
        _deck.ReleaseOutgoing();
        _stage = Stage.Idle;
        Finished?.Invoke();
    }

    private void Cancel()
    {
        _deck.CancelIncoming();
        _stage = Stage.Idle;
        _armed = null;
    }

    private void Decline()
    {
        _stage = Stage.Declined;
        _armed = null;
        _declined = _plan;
    }

    // A declined crossfade comes back when the pair or its length changes (another next track, another setting), or when a seek back
    // leaves room for the overlap again; a next track that failed to prepare is then tried once more.
    private bool Recovered() => _declined is not { } declined || declined != _plan ||
        Remaining(_late) is { } remaining && remaining - _plan.DurationMs > FadeCurve.PrepareAheadMs;

    // A changed overlap needs a fresh choice between the planned fade and the last sound.
    private bool StillArmed() => _armed == _plan && Follows(_plan);

    private bool Follows(TransitionPlan plan) =>
        plan.FromEntryId is { } from && plan.ToEntryId is { } to && _deck.LeadEntryId == from && _deck.LeadNextEntryId == to;

    private bool MissedStart() => _plan.AudibleEndMs.HasValue && _plan.StartMs < _deck.LeadPositionMs;

    private long? Remaining(bool late)
    {
        var end = late ? _plan.AudibleEndMs : _plan.StartMs + _plan.DurationMs ?? _deck.LeadDurationMs;
        return end is { } position ? Math.Max(0, position - _deck.LeadPositionMs) : null;
    }

    private static TimeSpan Delay(long milliseconds) => TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, FadeCurve.StepMs, 500));
}
