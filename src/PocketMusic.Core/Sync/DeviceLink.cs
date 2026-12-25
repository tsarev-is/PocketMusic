using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The way back from the queue of another device.
/// </summary>
/// <param name="Device">
/// The name of the device whose queue is here now.
/// </param>
/// <param name="Title">
/// The name of what was played here before, if it had one.
/// </param>
public sealed record QueueBefore(string Device, string? Title);

/// <summary>
/// Keeps the paired devices of the owner together without a press of a button. The computer listens; the phone comes to it while the app is
/// open or music plays, and once more after that. The phone comes only over a network without a tariff.
/// </summary>
public sealed class DeviceLink : IEditionPartner
{
    private const string FormerKey = "sync.former_queue";
    private const string TakenKey = "sync.queue_taken";
    private const string TalkedKey = "sync.talked";

    private static readonly TimeSpan Often = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Seldom = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AfterFailureOnScreen = TimeSpan.FromMinutes(1);

    // The computer writes down what a sync has brought for a while after the phone is done.
    private static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BusyAsk = TimeSpan.FromSeconds(3);

    // A pause or a new track is written down a moment after it is seen.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan LibraryPause = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LibraryRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackFor = TimeSpan.FromHours(12);

    // The longest fade of a pause is shorter.
    private static readonly TimeSpan FadeLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FadeAsk = TimeSpan.FromMilliseconds(100);

    // How long lists that are being made there are waited for.
    private static readonly TimeSpan MakingLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MakingAsk = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AskLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IsUsed = TimeSpan.FromDays(3);

    private readonly DeviceSync _sync;
    private readonly SyncMoments _moments;
    private readonly SyncSwitches _switches;
    private readonly IQueueTransfer _transfer;
    private readonly IPlaybackService _playback;
    private readonly IPlaybackSnapshotStore _snapshots;
    private readonly AppStateStore _state;
    private readonly IPlayingTracks _playing;
    private readonly AppPresence _presence;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceLink> _logger;
    private readonly SemaphoreSlim _visit = new(1, 1);
    private readonly SemaphoreSlim _taking = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Dictionary<string, DateTimeOffset> _libraryAfter = [];
    private readonly Lock _gate = new();
    private TaskCompletionSource _talked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _begun;
    private DateTimeOffset? _lastTalk;
    private DateTimeOffset? _makingThere;
    private QueueSource? _source;
    private bool _isComputer;
    private int _making;

    /// <summary>
    /// Creates the link.
    /// </summary>
    /// <param name="sync">
    /// The connection.
    /// </param>
    /// <param name="moments">
    /// What is told.
    /// </param>
    /// <param name="switches">
    /// What the owner allows.
    /// </param>
    /// <param name="transfer">
    /// Puts a queue into the player.
    /// </param>
    /// <param name="playback">
    /// The player.
    /// </param>
    /// <param name="snapshots">
    /// The saved queue.
    /// </param>
    /// <param name="state">
    /// Remembers the queue that made room.
    /// </param>
    /// <param name="playing">
    /// Tells whether music plays.
    /// </param>
    /// <param name="presence">
    /// Tells whether the app is on the screen.
    /// </param>
    /// <param name="network">
    /// The network.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public DeviceLink(DeviceSync sync, SyncMoments moments, SyncSwitches switches, IQueueTransfer transfer, IPlaybackService playback, IPlaybackSnapshotStore snapshots,
        AppStateStore state, IPlayingTracks playing, AppPresence presence, INetworkStatus network, TimeProvider time, ILogger<DeviceLink> logger)
    {
        (_sync, _moments, _switches, _transfer, _playback, _snapshots) = (sync, moments, switches, transfer, playback, snapshots);
        (_state, _playing, _presence, _network, _time, _logger) = (state, playing, presence, network, time, logger);
        _begun = time.GetUtcNow();
        sync.IsMaking = () => Volatile.Read(ref _making) > 0;
        sync.Talked += OnTalked;
        _source = playback.State.Queue.Source;
        playback.StateChanged += OnState;
    }

    // The owner has chosen something else: there may be nothing to go back from any more.
    private void OnState(object? sender, PlaybackState state)
    {
        if (state.Queue.Source == _source)
            return;
        _source = state.Queue.Source;
        // A queue that is being taken over or brought back is told of when it is written down.
        if (_taking.CurrentCount > 0)
            QueueChanged?.Invoke(null);
    }

    /// <summary>
    /// Another queue took the place of the one here, or the way back is gone; on any thread. The name of the device comes with a new queue.
    /// </summary>
    public event Action<string?>? QueueChanged;

    /// <summary>
    /// Begins to work.
    /// </summary>
    /// <param name="isComputer">
    /// Whether this device listens and does not go to others.
    /// </param>
    /// <param name="token">
    /// Ends with the app.
    /// </param>
    /// <returns>
    /// A task that ends when it is stopped.
    /// </returns>
    public async Task RunAsync(bool isComputer, CancellationToken token)
    {
        (_isComputer, _begun) = (isComputer, _time.GetUtcNow());
        if (isComputer)
        {
            await _sync.StayAsync(token).ConfigureAwait(false);
            return;
        }

        void Visible() => Signal();
        void Heard(object? sender, EventArgs e) => Signal();
        void Finished()
        {
            // The owner has just synced: what waited for the tracks can come now.
            if (_sync.Status.Phase == SyncPhase.Done)
                Signal();
        }

        _presence.Changed += Visible;
        _playing.Changed += Heard;
        _network.Changed += Heard;
        _sync.Changed += Finished;
        try
        {
            while (true)
            {
                var goesWell = !_sync.HasPeers || await VisitAsync(token).ConfigureAwait(false);
                // With the app closed and nothing playing there is no news: the system wakes the app for the rest.
                var isUsed = _presence.IsVisible || _playing.IsPlaying;
                var pause = !isUsed ? Timeout.InfiniteTimeSpan : !goesWell ? _presence.IsVisible ? AfterFailureOnScreen : AfterFailure : _presence.IsVisible ? Often : Seldom;
                await _signal.WaitAsync(pause, token).ConfigureAwait(false);
                await Task.Delay(Settle, _time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
        finally
        {
            _presence.Changed -= Visible;
            _playing.Changed -= Heard;
            _network.Changed -= Heard;
            _sync.Changed -= Finished;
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

    /// <summary>
    /// Goes to every paired computer once: talks, and syncs the library when one of the two has changed and nothing speaks against it.
    /// </summary>
    /// <param name="token">
    /// Stops it.
    /// </param>
    /// <returns>
    /// Whether one of them could be reached, or there is none.
    /// </returns>
    public async Task<bool> VisitAsync(CancellationToken token)
    {
        if (!_network.IsConnected || !_network.IsUnmetered)
            return false;
        await _visit.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var (any, computers) = (false, await ComputersAsync().ConfigureAwait(false));
            foreach (var computer in computers)
                any |= await VisitAsync(computer.Id, token).ConfigureAwait(false);
            // A second computer that is off does not make the first one wait.
            return any || computers.Count == 0;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning($"The other device could not be visited ({exception.GetType().Name}).");
            return false;
        }
        finally
        {
            _visit.Release();
        }
    }

    private async Task<IReadOnlyList<SyncDevice>> ComputersAsync() => !_sync.HasPeers ? []
        : [.. (await _sync.DevicesAsync().ConfigureAwait(false) ?? []).Where(device => device.IsComputer && _switches.IsOn(SyncSwitches.Auto(device.Id)))];

    private async Task<bool> VisitAsync(string id, CancellationToken token)
    {
        if (_sync.Status.IsRunning)
            return true;
        var (news, reason) = await _sync.TalkAsync(id, token).ConfigureAwait(false);
        // A busy computer is there; it is asked again soon.
        if (news is null)
            return reason == SyncFailure.Busy;
        // Music does not put it off: here it also counts as playing while only the computer plays, and it may play all day.
        if (_libraryAfter.TryGetValue(id, out var after) && _time.GetUtcNow() < after)
            return true;
        // On the screen the app does not read its whole library because of a change made just now. That goes over when the owner leaves.
        var wantsSync = news.WantsSync || await _moments.WantsSyncAsync(id, _switches.IsOn(SyncSwitches.Music(id))).ConfigureAwait(false);
        if (!news.HasChanges && !news.Waits && !wantsSync && (_presence.IsVisible || !await _moments.HasChangesAsync(id).ConfigureAwait(false)))
            return true;
        var failure = await _sync.QuietAsync(id, token).ConfigureAwait(false);
        _libraryAfter[id] = _time.GetUtcNow() + (failure == SyncFailure.None ? LibraryPause : LibraryRetry);
        // What was about new tracks can come now.
        var begun = _time.GetTimestamp();
        while (failure == SyncFailure.None && (await _sync.TalkAsync(id, token).ConfigureAwait(false)).Failure == SyncFailure.Busy && _time.GetElapsedTime(begun) < BusyLimit)
            await Task.Delay(BusyAsk, _time, token).ConfigureAwait(false);
        return true;
    }

    private void OnTalked(SyncTalked news)
    {
        TaskCompletionSource talked;
        lock (_gate)
        {
            _lastTalk = _time.GetUtcNow();
            _makingThere = news.IsMaking ? _lastTalk : null;
            (talked, _talked) = (_talked, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        talked.TrySetResult();
        _ = AfterTalkAsync(news);
    }

    private async Task AfterTalkAsync(SyncTalked news)
    {
        try
        {
            if (_isComputer)
                await _state.SetAsync(TalkedKey, _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
            // A phone in the pocket keeps its queue: the notification there would change by itself.
            if (news.Queue is { } queue && (_isComputer || _presence.IsVisible) && _switches.IsOn(SyncSwitches.Playback(news.Device)))
                await TakeAsync(queue, news.Name, news.PlayedAt, _transfer.TakeOverAsync).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning($"The queue of the other device could not be taken over ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// Keeps the queue of a device that was controlled from here: the owner goes on with it on this one.
    /// </summary>
    /// <param name="queue">
    /// The queue and the place in it.
    /// </param>
    /// <param name="name">
    /// The name of that device.
    /// </param>
    /// <param name="take">
    /// Puts it into the player of this device.
    /// </param>
    /// <returns>
    /// A task that ends when it is there. The queue that was here can be brought back. Until it is played here, what the other device tells of it goes before it.
    /// </returns>
    internal Task KeepAsync(PlaybackSnapshot queue, string name, Func<PlaybackSnapshot, Task<bool>> take) =>
        TakeAsync(queue, name, 1, take, isShown: true);

    private async Task TakeAsync(PlaybackSnapshot queue, string name, long playedAt, Func<PlaybackSnapshot, Task<bool>> take, bool isShown = false)
    {
        await _taking.WaitAsync().ConfigureAwait(false);
        try
        {
            // The app may still show the other device as the one that plays; the player here refuses by itself while it sounds.
            if (!isShown && _playing.IsPlaying)
                return;
            // The talk may have taken a while: what the owner has done here meanwhile is later.
            if (!isShown && await _moments.UsedAtAsync().ConfigureAwait(false) > playedAt)
                return;
            var here = await _snapshots.ReadAsync().ConfigureAwait(false);
            var isSame = TracksOf(here).SequenceEqual(TracksOf(queue));
            if (!isShown && isSame && IsAsBefore(here, queue))
            {
                await _moments.UsedAtAsync(playedAt).ConfigureAwait(false);
                return;
            }

            // A queue that itself came from there and was not touched is nothing to go back to: the way back leads to the one before it.
            var isUntouched = here.Queue.Current is null || await _state.GetAsync(TakenKey).ConfigureAwait(false) == Mark(here);
            if (!await take(queue).ConfigureAwait(false))
                return;
            // Music that has begun since then is the later word.
            if (!_playing.IsPlaying)
                await _moments.UsedAtAsync(playedAt).ConfigureAwait(false);
            await _state.SetAsync(TakenKey, Mark(queue)).ConfigureAwait(false);
            if (!isSame && !isUntouched)
                await _state.SetAsync(FormerKey, FormerQueue.Write(here, name, _time.GetUtcNow().ToUnixTimeMilliseconds(), queue.Queue)).ConfigureAwait(false);
            else if (FormerQueue.Read(await _state.GetAsync(FormerKey).ConfigureAwait(false)) is { } former && former.Taken == FormerQueue.NameOf(here.Queue))
                await _state.SetAsync(FormerKey, (former with { Device = name, Taken = FormerQueue.NameOf(queue.Queue) }).Write()).ConfigureAwait(false);
            if (!isSame)
            {
                _logger.LogInformation("The queue of the other device was taken over.");
                // One that was on the screen already is no news.
                QueueChanged?.Invoke(isShown ? null : name);
            }
        }
        finally
        {
            _taking.Release();
        }
    }

    private static IEnumerable<long> TracksOf(PlaybackSnapshot snapshot) => snapshot.Queue.Entries.Select(entry => entry.TrackId);

    private static bool IsAsBefore(PlaybackSnapshot here, PlaybackSnapshot there) =>
        (here.Queue.CurrentIndex, here.PositionMs, here.Ended, here.Queue.Shuffle, here.Queue.Repeat, here.Queue.Source)
            == (there.Queue.CurrentIndex, there.PositionMs, there.Ended, there.Queue.Shuffle, there.Queue.Repeat, there.Queue.Source)
        && here.Queue.Entries.Select(entry => entry.Part).SequenceEqual(there.Queue.Entries.Select(entry => entry.Part));

    // Which queue it is and where in it: the same after a start of the app.
    private static string Mark(PlaybackSnapshot snapshot)
    {
        ulong sum = 14695981039346656037;
        foreach (var track in TracksOf(snapshot))
            sum = (sum ^ (ulong)track) * 1099511628211;
        return $"{sum:x}/{snapshot.Queue.CurrentIndex}/{snapshot.PositionMs}";
    }

    /// <summary>
    /// The queue that was here before one of another device took its place.
    /// </summary>
    /// <returns>
    /// The way back, or <c>null</c> when there is none, some hours have gone by or the owner has chosen something else.
    /// </returns>
    public async Task<QueueBefore?> BeforeAsync()
    {
        // The queue of a computer that is controlled from here has no way back to one of the phone.
        if (_playback.State.Remote is not null)
            return null;
        var former = FormerQueue.Read(await _state.GetAsync(FormerKey).ConfigureAwait(false));
        return former is null || _time.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(former.At) > BackFor || former.Taken != FormerQueue.NameOf(_playback.State.Queue)
            ? null : new(former.Device, former.SourceTitle);
    }

    /// <summary>
    /// Brings that queue back. It is the last word of the owner then, for the other device too.
    /// </summary>
    /// <returns>
    /// Whether it is back; not after the owner has chosen something else.
    /// </returns>
    public async Task<bool> BringBackAsync()
    {
        var isBack = false;
        await _taking.WaitAsync().ConfigureAwait(false);
        try
        {
            // The button may be older than the queue behind it.
            if (await BeforeAsync().ConfigureAwait(false) is not null && FormerQueue.Read(await _state.GetAsync(FormerKey).ConfigureAwait(false)) is { } former)
            {
                if (_playing.IsPlaying)
                    await _playback.Pause().ConfigureAwait(false);
                // The music fades out first, and until then the player keeps its queue.
                var begun = _time.GetTimestamp();
                while (!(isBack = await _transfer.TakeOverAsync(former.ToSnapshot()).ConfigureAwait(false)) && _time.GetElapsedTime(begun) < FadeLimit)
                    await Task.Delay(FadeAsk, _time).ConfigureAwait(false);
                if (isBack)
                    await _state.SetAsync(FormerKey, "").ConfigureAwait(false);
            }
        }
        finally
        {
            _taking.Release();
        }

        QueueChanged?.Invoke(null);
        return isBack;
    }

    /// <inheritdoc />
    async Task IEditionPartner.AskAsync(CancellationToken cancellationToken)
    {
        try
        {
            await (_isComputer ? WaitForPhoneAsync(cancellationToken) : AskComputersAsync(cancellationToken)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation($"The lists are made without the other device ({exception.GetType().Name}).");
        }
    }

    private async Task AskComputersAsync(CancellationToken token)
    {
        if (!_network.IsConnected || !_network.IsUnmetered)
            return;
        foreach (var computer in (await ComputersAsync().ConfigureAwait(false)).Where(device => _switches.IsOn(SyncSwitches.Mixes(device.Id))))
        {
            var begun = _time.GetTimestamp();
            while (_time.GetElapsedTime(begun) < MakingLimit)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(AskLimit);
                if ((await _sync.TalkAsync(computer.Id, limit.Token).ConfigureAwait(false)).News is not { IsMaking: true })
                    break;
                await Task.Delay(MakingAsk, _time, token).ConfigureAwait(false);
            }
        }
    }

    // The computer cannot call the phone. Just after its start it gives a phone in use the time to come, and it waits for one that has said it makes them.
    private async Task WaitForPhoneAsync(CancellationToken token)
    {
        if (!_sync.HasPeers || (await _sync.DevicesAsync().ConfigureAwait(false))?.Any(device => !device.IsComputer && _switches.IsOn(SyncSwitches.Auto(device.Id))
                && _switches.IsOn(SyncSwitches.Mixes(device.Id))) != true
            || !long.TryParse(await _state.GetAsync(TalkedKey).ConfigureAwait(false), out var last) || _time.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(last) > IsUsed)
            return;
        while (true)
        {
            Task next;
            DateTimeOffset until;
            lock (_gate)
            {
                until = _makingThere is { } making ? making + MakingLimit : _lastTalk is null ? _begun + StartWait : DateTimeOffset.MinValue;
                next = _talked.Task;
            }

            var wait = until - _time.GetUtcNow();
            if (wait <= TimeSpan.Zero)
                return;
            await Task.WhenAny(next, Task.Delay(wait, _time, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc />
    IDisposable IEditionPartner.Making()
    {
        Interlocked.Increment(ref _making);
        return new Made(this);
    }

    /// <inheritdoc />
    async Task IEditionPartner.TellAsync(CancellationToken cancellationToken)
    {
        if (_isComputer || !_network.IsConnected || !_network.IsUnmetered)
            return;
        foreach (var computer in (await ComputersAsync().ConfigureAwait(false)).Where(device => _switches.IsOn(SyncSwitches.Mixes(device.Id))))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AskLimit);
            await _sync.TalkAsync(computer.Id, limit.Token).ConfigureAwait(false);
        }
    }

    private sealed class Made(DeviceLink link) : IDisposable
    {
        private int _isOver;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isOver, 1) == 0)
                Interlocked.Decrement(ref link._making);
        }
    }
}
