using System.Diagnostics.CodeAnalysis;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Runtime;
using AndroidX.Media3.Session;
using Google.Common.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using MediaController = AndroidX.Media3.Session.MediaController;

namespace PocketMusic.Android.Playback;

internal sealed class MediaControllerPlaybackService : IControlledPlayer
{
    internal const string CommandAction = "com.pocketmusic.playback.QUEUE_COMMAND";
    private readonly Context _context;
    private readonly PlaybackSessionState _stream;
    private readonly PlaybackChoices _choices;
    private readonly ILogger<MediaControllerPlaybackService> _log;
    private readonly Looper _looper;
    private readonly Handler _handler;
    private readonly PlaybackControllerHost<MediaController> _host;
    private readonly AudioManager _audio;
    private readonly VolumeReceiver _volume;
    private readonly Lock _gate = new();

    // Two devices may hand over their queues at the same moment, and there is one place for a queue on its way.
    private readonly SemaphoreSlim _arriving = new(1, 1);
    private Action? _moved;
    private IListenableFuture? _connection;

    public MediaControllerPlaybackService(
        Context context,
        PlaybackSessionState stream,
        PlaybackChoices choices,
        ILogger<MediaControllerPlaybackService> log)
    {
        _context = context;
        _stream = stream;
        _choices = choices;
        _log = log;
        _looper = Looper.MainLooper ?? throw new InvalidOperationException("Main looper is unavailable.");
        _handler = new Handler(_looper);
        _audio = (AudioManager)context.GetSystemService(Context.AudioService)!;
        _volume = new(() => _moved?.Invoke());
        _host = new PlaybackControllerHost<MediaController>(
            isOnApplicationThread: () => Looper.MyLooper() == _looper,
            postToApplicationThread: action => _handler.Post(action),
            connectOnApplicationThread: StartConnectionOnLooper,
            releaseOnApplicationThread: ReleaseConnectionOnLooper);
    }

    public PlaybackState State => _stream.State;

    public long PositionMs => _host.TryGetOnApplicationThread() is { MediaItemCount: > 0 } controller
        ? controller.CurrentPosition
        : State.PositionMs;

    public event EventHandler<PlaybackState>? StateChanged
    {
        add => _stream.Changed += value;
        remove => _stream.Changed -= value;
    }

    public event EventHandler<PlaybackMessage>? Message
    {
        add => _stream.Message += value;
        remove => _stream.Message -= value;
    }

    /// <inheritdoc/>
    public double Volume => (double)_audio.GetStreamVolume(global::Android.Media.Stream.Music) / _audio.GetStreamMaxVolume(global::Android.Media.Stream.Music);

    /// <inheritdoc/>
    public event Action? Moved
    {
        // The volume of the system is followed only while another device looks at it.
        add
        {
            lock (_gate)
            {
                if (_moved is null)
                    _context.RegisterReceiver(_volume, new IntentFilter(VolumeReceiver.Action), ReceiverFlags.NotExported);
                _moved += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                if (_moved is null)
                    return;
                _moved -= value;
                if (_moved is null)
                    _context.UnregisterReceiver(_volume);
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The system may ignore an app that is not in use without a word: then it is told by an exception.
    /// </remarks>
    public Task SetVolumeAsync(double volume)
    {
        var steps = _audio.GetStreamMaxVolume(global::Android.Media.Stream.Music);
        // The least there is stays to be heard.
        var step = volume <= 0 ? 0 : System.Math.Clamp((int)System.Math.Round(volume * steps), 1, steps);
        _audio.SetStreamVolume(global::Android.Media.Stream.Music, step, 0);
        return _audio.GetStreamVolume(global::Android.Media.Stream.Music) == step ? Task.CompletedTask
            : Task.FromException(new InvalidOperationException("The system did not take the volume."));
    }

    /// <inheritdoc/>
    public Task<(PlaybackState State, long PositionMs)> ReadAsync() => _host.InvokeOnApplicationThreadAsync(() => (State, PositionMs));

    public async Task ConnectAsync()
    {
        try
        {
            await _host.GetControllerAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Could not connect to the playback session");
        }
    }

    public void Disconnect() => _host.Disconnect();

    public Task PlayContext(QueueContext state) => ContextCommand(PlaybackSessionCommand.PlayContext, state);
    public Task ReplaceQueue(QueueContext state) => ContextCommand(PlaybackSessionCommand.ReplaceQueue, state);
    public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) =>
        Send(PlaybackSessionCommand.PlayNext, args => { args.PutLongArray("tracks", trackIds.ToArray()); args.PutString("title", title); });
    public Task AddToEnd(IReadOnlyList<long> trackIds) =>
        Send(PlaybackSessionCommand.AddToEnd, args => args.PutLongArray("tracks", trackIds.ToArray()));
    public Task Remove(long entryId) => Entry(PlaybackSessionCommand.Remove, entryId);
    public Task MoveUp(long entryId) => Entry(PlaybackSessionCommand.MoveUp, entryId);
    public Task MoveDown(long entryId) => Entry(PlaybackSessionCommand.MoveDown, entryId);
    public Task Move(long entryId, int upcomingIndex) =>
        Send(PlaybackSessionCommand.Move, args => { args.PutLong("entry", entryId); args.PutInt("index", upcomingIndex); });
    public Task Refill(QueueRefill refill) => Send(PlaybackSessionCommand.Refill, args =>
    {
        args.PutInt("part", (int)refill.Part);
        args.PutString("sourceType", refill.Source?.Type);
        args.PutString("sourceId", refill.Source?.Id);
        args.PutLong("entry", refill.CurrentEntryId);
        args.PutBoolean("replace", refill.Replace);
        args.PutBoolean("onSkip", refill.OnSkip);
        if (refill.NextSource is { } next)
        {
            args.PutString("nextType", next.Type);
            args.PutString("nextId", next.Id);
            args.PutString("nextTitle", next.Title);
        }
        if (refill.Revision is { } revision)
            args.PutLong("revision", revision);
        args.PutLongArray("tracks", refill.Tracks.Select(t => t.TrackId).ToArray());
        args.PutLongArray("exposures", refill.Tracks.Select(t => t.Origin.ExposureId ?? 0).ToArray());
        args.PutIntArray("listRows", refill.Tracks.Select(t => t.Origin.ListRow ?? -1).ToArray());

        // All tracks of one refill come from one surface.
        args.PutString("originSurface", refill.Tracks.FirstOrDefault()?.Origin.SurfaceType);
        args.PutString("originId", refill.Tracks.FirstOrDefault()?.Origin.SurfaceId);
        args.PutString("listId", refill.Tracks.FirstOrDefault()?.Origin.ListId);
    });
    public Task SetAutoplay(bool enabled) => Send(PlaybackSessionCommand.Autoplay, args => args.PutBoolean("enabled", enabled));
    public Task Clear() => Send(PlaybackSessionCommand.Clear);

    /// <summary>
    /// Stops the sound and empties the live and the saved queue before a restore replaces the database.
    /// </summary>
    public Task StopAndClearQueueAsync() => Send(PlaybackSessionCommand.Reset);

    public Task<bool> TakeOverAsync(PlaybackSnapshot queue) => ArriveAsync(new(queue), PlaybackSessionCommand.TakeOver);

    /// <inheritdoc/>
    public Task RestAsync() => Send(PlaybackSessionCommand.Rest);

    /// <inheritdoc/>
    public Task<bool> GoOnAsync(PlaybackSnapshot queue, bool play) => ArriveAsync(new(queue) { Plays = play }, PlaybackSessionCommand.GoOn);

    private async Task<bool> ArriveAsync(QueueArrival arrival, PlaybackSessionCommand command)
    {
        await _arriving.WaitAsync().ConfigureAwait(false);
        try
        {
            _stream.Arrival = arrival;
            await Send(command).ConfigureAwait(false);
        }
        finally
        {
            _stream.Arrival = null;
            _arriving.Release();
        }

        return arrival.IsTaken;
    }

    public Task JumpTo(long entryId) => Entry(PlaybackSessionCommand.JumpTo, entryId);
    public Task Next() => State.Radio is not null ? Send(PlaybackSessionCommand.RadioNext) : _host.InvokeAsync(controller => controller.SeekToNext());
    public Task SkipForReaction(long entryId) => Entry(PlaybackSessionCommand.SkipForReaction, entryId);
    public Task Previous() => State.Radio is not null
        ? Send(PlaybackSessionCommand.RadioPrevious)
        : _host.InvokeAsync(controller => controller.SeekToPrevious());
    public async Task SeekTo(long positionMs)
    {
        await _host.InvokeAsync(controller => controller.SeekTo(positionMs)).ConfigureAwait(false);
        _moved?.Invoke();
    }

    public Task Play()
    {
        PlaybackDiagnostics.LogPlayTap(_log, SystemClock.ElapsedRealtime());
        return _host.InvokeAsync(controller => controller.Play());
    }
    public Task Pause() => _host.InvokeAsync(controller => controller.Pause());
    public Task SetShuffle(bool enabled) => _host.InvokeAsync(controller => controller.ShuffleModeEnabled = enabled);
    public Task CycleRepeat() => _host.InvokeAsync(controller => controller.RepeatMode = (int)State.Queue.NextRepeat());
    public Task SetLoudness(LoudnessMode mode, double preampDb = 0) =>
        Send(PlaybackSessionCommand.Loudness, args => { args.PutInt("mode", (int)mode); args.PutDouble("preamp", preampDb); });
    public Task SetSleepTimer(SleepChoice choice) => Send(PlaybackSessionCommand.Sleep, args => args.PutInt("mode", (int)choice));
    public Task CancelSleepTimer() => SetSleepTimer(SleepChoice.Off);
    public Task ShowOutputSwitcher() => Send(PlaybackSessionCommand.OutputSwitcher);
    public Task Undo(Guid token) => Send(PlaybackSessionCommand.Undo, args => args.PutString("token", token.ToString()));
    public Task SaveQueueAsPlaylist(string name) => Send(PlaybackSessionCommand.SavePlaylist, args => args.PutString("title", name));
    public Task Rescan() => Send(PlaybackSessionCommand.Rescan);
    public Task StartPreview(PreviewItem item)
    {
        var choice = item.Choice ?? _choices.Take();
        return Send(PlaybackSessionCommand.StartPreview, args => { PutPreview(args, item); args.PutLong("choice", choice); });
    }
    public Task ReplacePreviewStream(PreviewItem item) => Send(PlaybackSessionCommand.ReplacePreview, args => PutPreview(args, item));
    public Task EndPreview(bool restore = true) => Send(PlaybackSessionCommand.EndPreview, args => args.PutBoolean("restore", restore));

    public Task StartRadio(PocketMusic.Core.InternetRadio.RadioStation station) => Send(PlaybackSessionCommand.StartRadio, args =>
    {
        args.PutString("source", station.Source.ToString());
        args.PutString("sourceId", station.SourceId);
        args.PutString("name", station.Name);
        args.PutString("url", station.StreamUrl);
        args.PutString("homepage", station.Homepage);
        args.PutString("favicon", station.FaviconUrl);
        args.PutString("tags", station.Tags);
        args.PutString("country", station.CountryCode);
        args.PutString("codec", station.Codec);
        if (station.Bitrate is { } bitrate)
            args.PutInt("bitrate", bitrate);
        args.PutBoolean("hls", station.Hls);
    });

    public Task StartEpisode(string id, PodcastSegment segment) => Send(PlaybackSessionCommand.StartEpisode, args =>
    {
        args.PutString("episode", id);
        args.PutInt("segment", (int)segment);
    });

    public Task ResetEpisode(string id) => Send(PlaybackSessionCommand.ResetEpisode, args => args.PutString("episode", id));

    public Task EpisodeSpeed(int tenths) => Send(PlaybackSessionCommand.EpisodeSpeed, args => args.PutInt("speed", tenths));

    public Task EndRadio() => Send(PlaybackSessionCommand.EndRadio);

    private static void PutPreview(Bundle args, PreviewItem item)
    {
        args.PutString("ref", item.Ref);
        args.PutString("url", item.StreamUrl);
        args.PutString("title", item.Title);
        args.PutString("artist", item.Artist);
        if (item.DurationMs is { } duration)
            args.PutLong("durationMs", duration);
        args.PutStringArray("headers", item.Headers.SelectMany(pair => new[] { pair.Key, pair.Value }).ToArray());
        args.PutBoolean("hls", item.Hls);
    }
#if DEBUG
    public Task DebugCapture(string name) => Send(PlaybackSessionCommand.DebugCapture, args => args.PutString("name", name));
    public Task DebugRepeat(RepeatMode mode) => Send(PlaybackSessionCommand.DebugRepeat, args => args.PutInt("mode", (int)mode));
    public Task DebugTimer(int seconds) => Send(PlaybackSessionCommand.DebugTimer, args => args.PutInt("seconds", seconds));
    public Task DebugJournalCheckPause() => Send(PlaybackSessionCommand.DebugJournalCheckPause);
#endif

    private Task ContextCommand(PlaybackSessionCommand type, QueueContext state)
    {
        PlaybackDiagnostics.LogContextTap(_log, SystemClock.ElapsedRealtime(), state.TrackIds.Count);
        return Send(type, args =>
        {
            args.PutString("sourceType", state.Source.Type);
            args.PutString("sourceId", state.Source.Id);
            args.PutString("sourceTitle", state.Source.Title);
            args.PutLongArray("tracks", state.TrackIds.ToArray());
            args.PutInt("index", state.StartIndex);
            args.PutBoolean("shuffle", state.Shuffle);
            args.PutLong("positionMs", state.StartPositionMs);
            args.PutBoolean("asWhole", state.AsWhole);
            args.PutString("originSurface", state.OriginSurface);
            if (state.SourceIndices is { } sourceIndices)
            {
                args.PutIntArray("sourceIndices", sourceIndices.ToArray());
            }
            if (state.ExposureIds is { } exposures)
                args.PutLongArray("exposures", exposures.ToArray());
            args.PutString("listId", state.ListId);
            if (state.ListRows is { } rows)
                args.PutIntArray("listRows", rows.ToArray());
            args.PutInt("order", (int)state.Order);
            if (state.Inserts is { } inserts)
                args.PutIntArray("inserts", inserts.ToArray());
            if (state.Choice is { } choice)
                args.PutLong("choice", choice);
        }, state.Choice);
    }

    private Task Entry(PlaybackSessionCommand type, long entry) => Send(type, args => args.PutLong("entry", entry));

    private Task Send(PlaybackSessionCommand type, Action<Bundle>? arguments = null, long? choice = null)
    {
        type.Choose(_choices, choice);
        return _host.SubmitAsync(controller => SendOnLooperAsync(controller, type, arguments));
    }

    private async Task<bool> SendOnLooperAsync(MediaController controller, PlaybackSessionCommand type, Action<Bundle>? arguments = null)
    {
        var future = SubmitCustomCommandOnLooper(controller, type, arguments);
        if (await AwaitFuture<SessionResult>(future).ConfigureAwait(false) is not { ResultCode: SessionResult.ResultSuccess } result)
            throw new InvalidOperationException($"Playback command {type} failed.");
        result.Dispose();
        return true;
    }

    private static IListenableFuture SubmitCustomCommandOnLooper(
        MediaController controller,
        PlaybackSessionCommand type,
        Action<Bundle>? arguments = null)
    {
        using var args = new Bundle();
        args.PutInt("command", (int)type);
        arguments?.Invoke(args);
        using var command = new SessionCommand(CommandAction, Bundle.Empty);
        return controller.SendCustomCommand(command, args)
            ?? throw new InvalidOperationException("The session did not return a command result.");
    }

    // A widget borrows its own binding. Releasing it must never disconnect the activity or stop a paused service.
    internal async Task SkipFromWidgetAsync(bool next, CancellationToken token)
    {
        var connection = await _host.InvokeOnApplicationThreadAsync(BuildControllerOnLooper).ConfigureAwait(false);
        try
        {
            var controller = await AwaitFuture<MediaController>(connection).WaitAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("MediaController returned no controller.");
            var command = next ? PlaybackSessionCommand.WidgetNext : PlaybackSessionCommand.WidgetPrevious;
            var result = await _host.InvokeOnApplicationThreadAsync(() => SendOnLooperAsync(controller, command)).ConfigureAwait(false);
            await result.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await _host.InvokeOnApplicationThreadAsync(() =>
            {
                MediaController.ReleaseFuture(connection);
                return true;
            }).ConfigureAwait(false);
        }
    }

    private Task<MediaController> StartConnectionOnLooper()
    {
        _connection = BuildControllerOnLooper();
        return ConnectAndRestoreAsync(_connection);
    }

    private IListenableFuture BuildControllerOnLooper()
    {
        using var component = new ComponentName(_context.PackageName!, PlaybackService.JavaName);
        using var token = new SessionToken(_context, component);
        using var builder = new MediaController.Builder(_context, token);
        builder.SetApplicationLooper(_looper);
        return builder.BuildAsync() ?? throw new InvalidOperationException("MediaController did not return a future.");
    }

    private void ReleaseConnectionOnLooper()
    {
        if (_connection is { } connection)
            MediaController.ReleaseFuture(connection);
        _connection = null;
    }

    private async Task<MediaController> ConnectAndRestoreAsync(IListenableFuture connection)
    {
        var controller = await AwaitFuture<MediaController>(connection).ConfigureAwait(false)
            ?? throw new InvalidOperationException("MediaController returned no controller.");
        var restoreFuture = await _host.InvokeOnApplicationThreadAsync(
            () => SubmitCustomCommandOnLooper(controller, PlaybackSessionCommand.Restore)).ConfigureAwait(false);
        if (await AwaitFuture<SessionResult>(restoreFuture).ConfigureAwait(false) is not { ResultCode: SessionResult.ResultSuccess } result)
            throw new InvalidOperationException($"Playback command {PlaybackSessionCommand.Restore} failed.");
        result.Dispose();
        return controller;
    }

    private async Task<T?> AwaitFuture<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)] T>(IListenableFuture future) where T : Java.Lang.Object
    {
        var completion = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new Java.Lang.Runnable(() =>
        {
            try
            {
                completion.TrySetResult(future.Get()?.JavaCast<T>());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        future.AddListener(listener, _context.MainExecutor);
        var result = await completion.Task.ConfigureAwait(false);
        GC.KeepAlive(future);
        return result;
    }

    private sealed class VolumeReceiver(Action changed) : BroadcastReceiver
    {
        internal const string Action = "android.media.VOLUME_CHANGED_ACTION";

        public override void OnReceive(Context? context, Intent? intent) => changed();
    }
}
