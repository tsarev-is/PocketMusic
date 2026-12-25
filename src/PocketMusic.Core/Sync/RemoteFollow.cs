using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// Makes one player of the paired devices within reach. While one of them plays, the other shows and controls it instead of a paused queue of its own,
/// and music that is started on one of them ends the music of the other.
/// </summary>
/// <remarks>
/// It never starts any music, and only devices that go on where the other stopped take part. A device the owner has chosen himself stays chosen.
/// </remarks>
public sealed class RemoteFollow(DeviceSync sync, RemotePlayback playback, DeviceLink link, SyncSwitches switches, AppPresence presence, TimeProvider time,
    ILogger<RemoteFollow> logger)
{
    // Music that has been playing for longer was not started just now: two devices that meet while both play go on, each for itself.
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);

    // Between two tracks or stations a player may be silent for a moment.
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    // The music was ended there: from now on the button here belongs to this device again.
    private static readonly TimeSpan EndedThere = TimeSpan.FromSeconds(3);

    // It was paused from here, or the app is not on the screen: it can go on from here for a while.
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Lost = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChosenLost = TimeSpan.FromMinutes(2);

    // A command and the silence it brings.
    private static readonly TimeSpan Answered = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Again = TimeSpan.FromSeconds(5);

    // Two starts so close to each other look the later one on both sides, because the news of them takes its time. One of the two devices then waits whether
    // the other gives way.
    private static readonly TimeSpan Close = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan GivesWay = TimeSpan.FromMilliseconds(700);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Peer> _peers = [];
    private bool _sounds;
    private long _soundsSince;
    private long? _silentSince;
    private bool _isTold;

    // It was ended here for the other device: whatever starts now is new.
    private bool _gaveWay;
    private bool _wasVisible;

    // Since when the chosen device is silent or does not answer, and since when this one is not looked at.
    private long? _endedAt;
    private bool _endedHere;
    private long? _lostAt;
    private long? _hiddenAt;

    /// <summary>
    /// Begins to work.
    /// </summary>
    /// <param name="token">
    /// Ends with the app.
    /// </param>
    /// <returns>
    /// A task that ends when it is stopped.
    /// </returns>
    public async Task RunAsync(CancellationToken token)
    {
        void OnState(object? sender, PlaybackState state) => Signal();
        void Tell()
        {
            lock (_gate)
                _isTold = false;
            Signal();
        }

        playback.Local.StateChanged += OnLocal;
        playback.StateChanged += OnState;
        playback.Changed += Signal;
        presence.Changed += Signal;
        sync.Linked += Tell;
        sync.Sounded += OnSounded;
        try
        {
            OnLocal(null, playback.Local.State);
            Tell();
            while (true)
            {
                var pause = Timeout.InfiniteTimeSpan;
                try
                {
                    pause = await StepAsync(token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                {
                    logger.LogWarning(exception, "The devices could not agree on what plays.");
                }

                await _signal.WaitAsync(pause, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
        finally
        {
            playback.Local.StateChanged -= OnLocal;
            playback.StateChanged -= OnState;
            playback.Changed -= Signal;
            presence.Changed -= Signal;
            sync.Linked -= Tell;
            sync.Sounded -= OnSounded;
        }
    }

    private void Signal()
    {
        lock (_gate)
        {
            if (_signal.CurrentCount == 0)
                _signal.Release();
        }
    }

    private void OnLocal(object? sender, PlaybackState state)
    {
        var sounds = RemotePlayback.Sounds(state);
        lock (_gate)
        {
            if (_sounds == sounds)
                return;
            var now = time.GetTimestamp();
            if (!sounds)
                _silentSince = now;
            else if (_gaveWay || _silentSince is not { } silent || time.GetElapsedTime(silent, now) > Gap)
                _soundsSince = now;
            (_sounds, _isTold) = (sounds, false);
            _gaveWay &= !sounds;
        }

        Signal();
    }

    private void OnSounded(string id, RemoteSound? sound)
    {
        lock (_gate)
        {
            if (sound is not { IsOn: true })
                _peers.Remove(id);
            else if (!_peers.ContainsKey(id))
            {
                var now = time.GetTimestamp();
                _peers[id] = new(now - (long)(Math.Max(0, sound.Age) / 1000.0 * time.TimestampFrequency), now);
            }
        }

        Signal();
    }

    private bool IsAllowed(string id) => switches.IsOn(SyncSwitches.Auto(id)) && switches.IsOn(SyncSwitches.Playback(id));

    // Does what is to be done now, and tells when to look again.
    private async Task<TimeSpan> StepAsync(CancellationToken token)
    {
        bool sounds;
        long since;
        bool isTold;
        (string Id, Peer Peer)[] peers;
        var isVisible = presence.IsVisible;
        lock (_gate)
        {
            (sounds, since, isTold, _isTold) = (_sounds, _soundsSince, _isTold, true);
            // Whoever comes to the screen wants to see what plays.
            if (isVisible && !_wasVisible)
            {
                foreach (var peer in _peers.Values)
                    peer.IsWanted = true;
            }

            _wasVisible = isVisible;
            peers = [.. _peers.Select(pair => (pair.Key, pair.Value)).OrderByDescending(pair => pair.Value.Since)];
        }

        if (!isTold)
            sync.Tell(id => sounds && IsAllowed(id) ? new(true, (long)time.GetElapsedTime(since).TotalMilliseconds) : new(false, 0));
        if (playback.Chosen is not null)
        {
            foreach (var (_, peer) in peers)
                peer.IsWanted = false;
            return await KeepAsync(isVisible).ConfigureAwait(false);
        }

        (_endedAt, _lostAt, _hiddenAt) = (null, null, null);
        if (playback.Asked is not null)
            return Timeout.InfiniteTimeSpan;
        foreach (var (id, peer) in peers.Where(pair => pair.Peer.IsWanted && IsAllowed(pair.Id)))
        {
            if (sounds)
            {
                // The later one goes on. This one follows it once it is silent.
                if (peer.Since > since && time.GetElapsedTime(peer.Since) < Fresh)
                {
                    if (time.GetElapsedTime(since, peer.Since) < Close && string.CompareOrdinal(sync.Id, id) > 0)
                    {
                        var waits = GivesWay - time.GetElapsedTime(peer.HeardAt);
                        if (waits > TimeSpan.Zero)
                            return waits;
                    }

                    logger.LogInformation("Music was started on the other device: it ends here.");
                    lock (_gate)
                        _gaveWay = true;
                    await playback.Local.Pause().ConfigureAwait(false);
                    return Again;
                }

                peer.IsWanted = false;
            }
            else if (isVisible)
            {
                if (!await playback.FollowAsync(id, token).ConfigureAwait(false))
                    return Again;
                peer.IsWanted = false;
                return TimeSpan.Zero;
            }
        }

        return Timeout.InfiniteTimeSpan;
    }

    // Looks after the device that is controlled from here, and returns to this one when that has no sense any more.
    private async Task<TimeSpan> KeepAsync(bool isVisible)
    {
        var now = time.GetTimestamp();
        var commanded = playback.CommandedAt;
        _lostAt = playback.IsReachable ? null : _lostAt ?? now;
        _hiddenAt = isVisible ? null : Math.Max(_hiddenAt ?? now, commanded);
        if (RemotePlayback.Sounds(playback.State))
            _endedAt = null;
        else if (_endedAt is null)
            (_endedAt, _endedHere) = (now, commanded != 0 && time.GetElapsedTime(commanded, now) < Answered);
        else if (commanded > _endedAt)
            (_endedAt, _endedHere) = (commanded, true);

        var left = Timeout.InfiniteTimeSpan;
        void Until(long? at, TimeSpan limit)
        {
            if (at is not { } from)
                return;
            var rest = limit - time.GetElapsedTime(from, now);
            rest = rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
            left = left == Timeout.InfiniteTimeSpan || rest < left ? rest : left;
        }

        if (playback.IsFollowing)
        {
            Until(_lostAt, Lost);
            Until(_endedAt, _endedHere ? Kept : EndedThere);
            Until(_hiddenAt, Kept);
        }
        else
        {
            Until(_lostAt, ChosenLost);
        }

        if (left != TimeSpan.Zero)
            return left;
        logger.LogInformation("The other device is not shown any more.");
        await playback.ReturnAsync((queue, name) => link.KeepAsync(queue, name, playback.Local.TakeOverAsync)).ConfigureAwait(false);
        return playback.Chosen is null ? Timeout.InfiniteTimeSpan : Again;
    }

    // A device that plays, since when, and whether it is still to be dealt with.
    private sealed class Peer(long since, long heardAt)
    {
        public long Since => since;

        public long HeardAt => heardAt;

        public bool IsWanted { get; set; } = true;
    }
}
