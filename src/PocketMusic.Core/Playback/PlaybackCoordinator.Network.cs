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

    // A radio whose next tracks cannot play any more plays on as soon as its next tracks are chosen anew.
    private bool _waitsForRefill;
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
        if (_network?.Refusal == NetworkTrackRefusal.NoNetwork && _queue.Entries.Skip(Math.Max(0, _queue.CurrentIndex)).Any(entry => entry.IsNetwork))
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
        var changed = _queue.Entries.Where(entry => entry.TrackId == from).Select(entry => entry.EntryId).ToHashSet();
        if (changed.Count == 0)
            return;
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
    /// Reads the network tracks of the queue again after the owner answered about one («Никогда», or its undo). The one that plays goes on.
    /// </summary>
    public void OnNetworkTracksAnswered()
    {
        OnMediaTransition();
        if (!_queue.Entries.Any(entry => entry.IsNetwork))
            return;
        foreach (var id in _queue.Entries.Where(entry => entry.IsNetwork).Select(entry => entry.TrackId).Distinct())
            _tracks.Remove(id);
        ClearNetworkIssues();
        RefreshWindow();
        Publish();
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
        if (_episode is not null || _preview is not null || _radio is not null)
        {
            _network.Follow(null, null);
            return;
        }

        // An address is found for the track that is the next one while music plays, and not before.
        _network.Follow(CurrentPlayerItem()?.Track.NetworkId, _player.WantsPlayback ? NextPlayerItem()?.Track.NetworkId : null);
    }

    // The whole patience with a silent stream: an address, the requests and the attempts together. The sources give up by themselves within the
    // same time; this is what the owner hears. A focus lost for a moment is no silence of the stream.
    private bool PassOverSilentStream()
    {
        if (_episode is not null || _preview is not null || _radio is not null || _player.IsPlaying || !_player.WantsPlayback || _transientFocusLoss ||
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

        if (_clock.GetElapsedTime(silent.Since) < NetworkStreamResolver.Patience)
            return false;
        _silent = null;
        OnPlayerError(PlaybackIssue.NetworkUnavailable, current.Entry.EntryId, true);
        return true;
    }

    private void TickNetwork()
    {
        if (PassOverSilentStream())
            return;
        if (_network is null || _episode is not null || _preview is not null || _radio is not null || !_player.IsPlaying)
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

        _waitsForRefill = play;
        _waitIntent = intent;
        _player.Pause();
        _position = 0;
        if (play)
            NoticeOffline();
        return true;
    }

    private void GoOnAfterRefill()
    {
        if (!_waitsForRefill || !_queue.NextIndices(automatic: false, wrap: false).Any(index => Resolve(_queue.Entries[index]) is not null))
            return;
        _waitsForRefill = false;
        Advance(automatic: false, play: true, intent: _waitIntent);
    }
}
