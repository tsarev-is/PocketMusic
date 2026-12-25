using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Tracks outside the collection in the queue. They stand in the window like files, with an address of their own in place of a path; the player
/// opens the stream behind it. One that cannot play now is passed over like a missing file, so the music never stops for a network.
/// </summary>
public sealed partial class PlaybackCoordinator
{
    private static readonly TimeSpan NoticeSession = TimeSpan.FromMinutes(30);

    // The beginning of the next track is received this long before the current one ends, or before it begins to fade out.
    private const long PrefetchLeadMs = 30_000;

    // How much of it: enough to go on while the stream itself is being opened.
    private const long PrefetchMs = 15_000;

    // So long before its end a stream is complete, but for the gaps of a crossfade.
    private const long CompleteLeadMs = 15_000;

    private INetworkPlayback? _network;

    // Since when a stream that should sound is silent, and which row it is.
    private (long EntryId, long PositionMs, long Since)? _silent;
    private long? _noticeAt;

    // A command older than this did not start the stream that waits now.
    private static readonly TimeSpan CommandFresh = TimeSpan.FromSeconds(5);

    // The start of a stream that is measured: the track that was pressed and the one that sounded, each by its entry; the start that waits
    // for its sound; when the last command of the owner came.
    private string? _pressed, _sounded;
    private (string Id, string Key)? _starting;
    private long? _commandAt;

    /// <summary>
    /// Whether the player tells when its audio output begins (<see cref="OnAudioPlayout"/>): then a start ends there and not when the
    /// player reports that it plays.
    /// </summary>
    public bool HearsAudioOutput { get; set; }

    /// <summary>
    /// The audio output of the player began to advance: the stream that was started sounds.
    /// </summary>
    public void OnAudioPlayout()
    {
        if (_network is not null && HearsAudioOutput && CurrentStream() is var (id, key) && _pressed == key)
            Sound(id, key);
    }

    // A radio whose next tracks cannot play any more plays on as soon as its next tracks are chosen anew.
    private bool _waitsForRefill;
    private long? _waitsSince;

    // How long the music waits for a next track after the owner has disliked the last one of the queue.
    private static readonly TimeSpan ReactionPatience = TimeSpan.FromSeconds(15);

    private Journal.JournalTransitionIntent _waitIntent;

    /// <summary>
    /// The streams of network tracks; without it the queue passes them over.
    /// </summary>
    public INetworkPlayback? Network
    {
        get => _network;
        set => _network = value;
    }

    /// <summary>
    /// Looks at the network tracks again after the network, the setting or the source has changed. The track that plays goes on with what was
    /// received of it.
    /// </summary>
    public void OnNetworkTracksChanged()
    {
        OnMediaTransition();
        ClearNetworkIssues();
        if (_network?.Refusal == NetworkTrackRefusal.NoNetwork && _queue.Entries.Skip(Math.Max(0, _queue.CurrentIndex)).Any(entry => entry.IsNetwork && !(Resolve(entry) is { } track && CanPlayStream(track))))
            NoticeOffline();
        RefreshWindow();
        Publish();
    }

    /// <summary>
    /// Passes over the next track when its stream could not be prepared while the current one plays.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    public void OnNetworkTrackUnavailable(string id)
    {
        OnMediaTransition();
        var current = _queue.Current?.EntryId;
        var found = _queue.Entries.Where(entry => entry.EntryId != current && _tracks.GetValueOrDefault(entry.TrackId)?.NetworkId == id).ToArray();
        foreach (var entry in found)
            Mark(entry, PlaybackIssue.NetworkUnavailable);
        if (found.Length == 0)
            return;
        RefreshWindow();
        Publish();
    }

    /// <summary>
    /// Puts the track of the library in the place of the network track it was downloaded for. The one that plays goes on by its stream.
    /// </summary>
    /// <param name="from">
    /// The negative number of the network track.
    /// </param>
    /// <param name="to">
    /// The track of the library.
    /// </param>
    public void OnNetworkTrackAdopted(long from, long to)
    {
        OnMediaTransition();
        // «Меньше такого» about it goes over to the track of the library, and to its copies in the queue.
        var answered = ReadDislikes();
        var changed = _queue.Entries.Where(entry => entry.TrackId == from).Select(entry => entry.EntryId).ToHashSet();
        if (changed.Count == 0)
        {
            if (answered)
            {
                RefreshWindow();
                Publish();
            }

            return;
        }

        _tracks.Remove(from);
        _tracks.Remove(to);
        _fileAvailability.Remove(to);
        _issues = _issues.RemoveRange(changed);
        _reported.ExceptWith(changed);
        _queue = _queue with { Entries = [.. _queue.Entries.Select(entry => changed.Contains(entry.EntryId) ? entry with { TrackId = to } : entry)] };
        RefreshWindow();
        Save(writeQueue: true);
        Publish();
    }

    /// <summary>
    /// Reads the answers of the owner about the tracks of the queue again («Меньше такого», «Никогда» about a network track, or their undo).
    /// The one that plays goes on.
    /// </summary>
    public void OnTracksAnswered()
    {
        OnMediaTransition();
        var before = _excluded;
        var changed = ReadDislikes();
        var network = _queue.Entries.Any(entry => entry.IsNetwork);
        if (network)
        {
            foreach (var id in _queue.Entries.Where(entry => entry.IsNetwork).Select(entry => entry.TrackId).Distinct())
                _tracks.Remove(id);
            ClearNetworkIssues();
        }

        if (!network && !changed)
            return;
        RefreshWindow();
        Publish();

        // The app put this track on, and its artist was excluded while it plays. One that was started by a press after that plays on.
        if (_queue.Current is { } current && _excluded.Contains(current.EntryId) && !before.Contains(current.EntryId))
            SkipForReaction(current.EntryId);
    }

    /// <summary>
    /// Reads «Меньше такого» again after something else has taken an answer back: a ♥ does.
    /// </summary>
    public void OnDislikesChanged()
    {
        OnMediaTransition();
        if (!ReadDislikes())
            return;
        RefreshWindow();
        Publish();
    }

    // Whether the queue passes over other entries than before. One without anything the app chose does not ask.
    private bool ReadDislikes()
    {
        var before = (PassedOver(), _excluded);
        _dislikedTracks = null;
        return before != (PassedOver(), _excluded);
    }

    // The stream that should sound now: the stable ID of the network track that plays or the reference of the preview, with the key of its
    // entry; null for a file, a station or an episode.
    private (string Id, string Key)? CurrentStream() =>
        _episode is not null || _radio is not null ? null
        : _preview is { } preview ? (preview.Item.Ref, "preview:" + preview.Item.Ref)
        : CurrentPlayerItem() is { Track.NetworkId: { } id } current ? (id, current.Entry.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;

    /// <summary>
    /// Whether the owner waits for a stream to sound: from the press to the first sound, and while it buffers again.
    /// </summary>
    private bool IsLoading => _player.WantsPlayback && !_player.IsPlaying && !_transientFocusLoss && CurrentStream() is not null;

    // The moment of a command of the owner: the start it brings is measured from here, before the queue and the player are set.
    private void Commanded() => _commandAt = _clock.GetTimestamp();

    // A press on a stream that does not sound yet begins the measurement of its start, and its first sound ends it. A stream that sounded
    // once is not measured again when it goes on after a pause. A start the owner leaves before its sound (a pause, a file, a station or
    // another stream) ends there. The start of a preview begins in the preview controller, at the press.
    private void ObserveStart()
    {
        if (_network is null || _installingWindow)
            return;
        var stream = CurrentStream();
        if (_starting is { } open && (stream?.Key != open.Key || !_player.WantsPlayback))
        {
            _starting = null;
            _network.Abandoned(open.Id);
            // Played again, it is a start of its own.
            if (stream?.Key == open.Key)
                _pressed = null;
        }

        if (stream is not var (id, key))
        {
            _commandAt = null;
            return;
        }

        if (_player.IsPlaying)
        {
            // A stream ready at once (its bytes are all here) sounds at the first look: its start is measured from the command too.
            if (_pressed != key && _commandAt is not null)
                Open(id, key);
            _pressed = key;
            _commandAt = null;
            if (!HearsAudioOutput)
                Sound(id, key);
        }
        else if (_player.WantsPlayback && !_transientFocusLoss && _pressed != key)
        {
            Open(id, key);
            _pressed = key;
            _commandAt = null;
        }
    }

    // A preview was pressed in its own controller, which began its measurement already.
    private void Open(string id, string key)
    {
        if (_sounded == key)
            return;
        var waited = _commandAt is { } at && _clock.GetElapsedTime(at) is var since && since < CommandFresh ? since : TimeSpan.Zero;
        _starting = (id, key);
        if (_preview is null)
            _network!.Starting(id, waited);
    }

    private void Sound(string id, string key)
    {
        if (_sounded == key)
            return;
        _sounded = key;
        if (_starting?.Key == key)
            _starting = null;
        _network!.Sounding(id);
    }

    private bool CanPlayStream(PlaybackTrack track) => track is { NetworkId: { } id, IsRefused: false } && _network?.CanPlay(id) == true;

    private void ClearNetworkIssues()
    {
        var old = _issues.Where(issue => issue.Value == PlaybackIssue.NetworkUnavailable).Select(issue => issue.Key).ToArray();
        _issues = _issues.RemoveRange(old);
        _reported.ExceptWith(old);
    }

    // «Нет сети. Играем из коллекции»: at most once while the music goes on without a pause of half an hour.
    private void NoticeOffline()
    {
        if (_network?.Refusal != NetworkTrackRefusal.NoNetwork || !_player.WantsPlayback && !_waitsForRefill)
            return;
        var repeated = _noticeAt is { } at && _clock.GetElapsedTime(at) < NoticeSession;
        _noticeAt = _clock.GetTimestamp();
        if (!repeated)
            Notify(PlaybackMessageKind.NetworkTracksOffline);
    }

    private void FollowNetwork()
    {
        if (_network is null || _installingWindow)
            return;
        if (!IsQueueActive)
        {
            _network.Follow(null, null);
            return;
        }

        // An address is found for the track that is the next one while music plays, and not before.
        _network.Follow(CurrentPlayerItem()?.Track.NetworkId, _player.WantsPlayback ? NextPlayerItem()?.Track.NetworkId : null);
    }

    // The whole patience with a silent stream: an address, the requests and the attempts together. The sources give up by themselves within the
    // same time; this is what the owner hears. A stream that has not sounded yet may still wait for its first address, which takes longer. A
    // focus lost for a moment is no silence of the stream.
    private bool PassOverSilentStream()
    {
        if (!IsQueueActive || _player.IsPlaying || !_player.WantsPlayback || _transientFocusLoss ||
            CurrentPlayerItem() is not { Track.NetworkId: not null } current)
        {
            _silent = null;
            return false;
        }

        if (_silent is not { } silent || silent.EntryId != current.Entry.EntryId || silent.PositionMs != PositionMs)
        {
            _silent = (current.Entry.EntryId, PositionMs, _clock.GetTimestamp());
            return false;
        }

        var sounded = _sounded == current.Entry.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_clock.GetElapsedTime(silent.Since) < (sounded ? NetworkStreamResolver.Patience : NetworkStreamResolver.FirstPatience))
            return false;
        _silent = null;
        OnPlayerError(PlaybackIssue.NetworkUnavailable, current.Entry.EntryId, true);
        return true;
    }

    private void TickNetwork()
    {
        if (PassOverSilentStream())
            return;
        if (_network is null || !IsQueueActive || !_player.IsPlaying)
            return;
        if (_noticeAt is not null)
            _noticeAt = _clock.GetTimestamp();
        if (CurrentPlayerItem()?.Track.NetworkId is { } current && _player.DurationMs is { } whole && whole - PositionMs <= CompleteLeadMs)
            _network.Complete(current);
        if (NextPlayerItem()?.Track is not { NetworkId: { } id } next)
            return;

        var fade = _smooth ? TransitionPlanner.MaximumSeconds * 1_000L : _crossfadeSeconds * 1_000L;
        if (_player.DurationMs is not { } duration || duration - PositionMs <= PrefetchLeadMs + fade)
            _network.Prefetch(id, next.DurationMs, Math.Max(PrefetchMs, fade + TransitionPlanner.StreamReserveMs + 2_000));
    }

    // Whether the queue is a radio whose next tracks the app can choose anew without the network.
    private bool WaitForRefill(bool play, Journal.JournalTransitionIntent intent = Journal.JournalTransitionIntent.None)
    {
        if (Recommendations.Endless.RadioSeed.Of(_queue.Source) is null || _queue.StopAfterCurrent ||
            !_queue.Upcoming.Append(_queue.Current!).Any(entry => _issues.GetValueOrDefault(entry.EntryId, PlaybackIssue.FileMissing) == PlaybackIssue.NetworkUnavailable))
            return false;

        // «Следующий» during the wait after an answer changes nothing in it: the player is paused then, but the music is to go on.
        if (_waitsSince is null)
            (_waitsForRefill, _waitIntent) = (play, intent);
        _player.Pause();
        _position = 0;
        if (_waitsForRefill)
            NoticeOffline();
        return true;
    }

    // The disliked track was the last one the queue had. The music goes on when a track comes soon; one that comes later starts nothing by itself.
    private bool WaitForRefillAfterReaction()
    {
        _waitsForRefill = !_queue.StopAfterCurrent &&
            (Recommendations.Endless.RadioSeed.Of(_queue.Source) is not null || _queue.Autoplay && _queue.Repeat == RepeatMode.Off);
        _waitIntent = Journal.JournalTransitionIntent.Reaction;
        _waitsSince = _waitsForRefill ? _clock.GetTimestamp() : null;
        return _waitsForRefill;
    }

    // No track came in time: the music has stopped by itself, as at the end of a queue.
    private void TickRefill()
    {
        if (_waitsSince is not { } since || _clock.GetElapsedTime(since) <= ReactionPatience)
            return;
        (_waitsForRefill, _waitsSince) = (false, null);
        _journal?.Stopped();
        UpdateTimer(trackEnded: true);
    }

    // A preview, a station or an episode begins. The queue comes back paused, so a track that was awaited after an answer starts nothing any
    // more, and the end of the wait has nothing to say about what plays now.
    private void LeaveRefillWait(long positionMs)
    {
        if (_waitsSince is not null)
            _journal?.Stopped(Journal.StopReason.Stop, positionMs);
        (_waitsForRefill, _waitsSince) = (false, null);
    }

    private void GoOnAfterRefill()
    {
        TickRefill();
        // A sleep timer that has run out since the last tick ends the wait as well.
        UpdateTimer();
        if (!_waitsForRefill || !_queue.NextIndices(automatic: false, wrap: false).Any(index => CanFollow(_queue.Entries[index])))
            return;
        (_waitsForRefill, _waitsSince) = (false, null);
        Advance(automatic: false, play: true, intent: _waitIntent);
    }
}
