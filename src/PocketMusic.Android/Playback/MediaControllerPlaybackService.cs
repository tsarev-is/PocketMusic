using System.Diagnostics.CodeAnalysis;
using Android.Content;
using Android.OS;
using Android.Runtime;
using AndroidX.Media3.Session;
using MediaController = AndroidX.Media3.Session.MediaController;
using Google.Common.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

internal sealed class MediaControllerPlaybackService(Context context, PlaybackSessionState stream,
    ILogger<MediaControllerPlaybackService> log) : IPlaybackService, PocketMusic.Core.DataSafety.Restore.IPlaybackReset
{
    internal const string CommandAction = "com.pocketmusic.playback.QUEUE_COMMAND";
    private IListenableFuture? _connection;
    private Task<MediaController>? _ready;

    public PlaybackState State => stream.State;
    public long PositionMs => _ready is { IsCompletedSuccessfully: true } ready && ready.Result.MediaItemCount > 0
        ? ready.Result.CurrentPosition : State.PositionMs;

    public event EventHandler<PlaybackState>? StateChanged
    {
        add => stream.Changed += value;
        remove => stream.Changed -= value;
    }

    public event EventHandler<PlaybackMessage>? Message
    {
        add => stream.Message += value;
        remove => stream.Message -= value;
    }

    public async Task ConnectAsync()
    {
        try
        {
            await ControllerAsync();
        }
        catch (Exception exception)
        {
            log.LogError(exception, "Could not connect to the playback session");
        }
    }

    public void Disconnect()
    {
        if (_connection is { } connection)
            MediaController.ReleaseFuture(connection);
        _connection = null;
        _ready = null;
    }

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
    public Task Clear() => Send(PlaybackSessionCommand.Clear);

    /// <summary>
    /// Stops the sound and empties the live and the saved queue before a restore replaces the database.
    /// </summary>
    public Task StopAndClearQueueAsync()
    {
        // The controller may only be used on the application thread; a restore calls from a worker.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(Looper.MainLooper!);
        handler.Post(async () =>
        {
            try
            {
                await Send(PlaybackSessionCommand.Reset);
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }
    public Task JumpTo(long entryId) => Entry(PlaybackSessionCommand.JumpTo, entryId);
    public async Task Next() => (await ControllerAsync()).SeekToNext();
    public async Task Previous() => (await ControllerAsync()).SeekToPrevious();
    public async Task SeekTo(long positionMs) => (await ControllerAsync()).SeekTo(positionMs);
    public async Task Play()
    {
        log.LogInformation("PM_PERF tap {ElapsedMs} track={Track}", SystemClock.ElapsedRealtime(), State.Queue.Current?.TrackId);
        (await ControllerAsync()).Play();
    }
    public async Task Pause() => (await ControllerAsync()).Pause();
    public async Task SetShuffle(bool enabled) => (await ControllerAsync()).ShuffleModeEnabled = enabled;
    public async Task CycleRepeat() => (await ControllerAsync()).RepeatMode = (int)State.Queue.NextRepeat();
    public Task SetLoudness(LoudnessMode mode, double preampDb = 0) =>
        Send(PlaybackSessionCommand.Loudness, args => { args.PutInt("mode", (int)mode); args.PutDouble("preamp", preampDb); });
    public Task SetSleepTimer(SleepChoice choice) => Send(PlaybackSessionCommand.Sleep, args => args.PutInt("mode", (int)choice));
    public Task CancelSleepTimer() => SetSleepTimer(SleepChoice.Off);
    public Task ShowOutputSwitcher() => Send(PlaybackSessionCommand.OutputSwitcher);
    public Task Undo(Guid token) => Send(PlaybackSessionCommand.Undo, args => args.PutString("token", token.ToString()));
    public Task SaveQueueAsPlaylist(string name) => Send(PlaybackSessionCommand.SavePlaylist, args => args.PutString("title", name));
    public Task Rescan() => Send(PlaybackSessionCommand.Rescan);
#if DEBUG
    public Task DebugCapture(string name) => Send(PlaybackSessionCommand.DebugCapture, args => args.PutString("name", name));
    public Task DebugRepeat(RepeatMode mode) => Send(PlaybackSessionCommand.DebugRepeat, args => args.PutInt("mode", (int)mode));
    public Task DebugTimer(int seconds) => Send(PlaybackSessionCommand.DebugTimer, args => args.PutInt("seconds", seconds));
#endif

    private Task ContextCommand(PlaybackSessionCommand type, QueueContext state)
    {
        log.LogInformation("PM_PERF tap {ElapsedMs} tracks={Count}", SystemClock.ElapsedRealtime(), state.TrackIds.Count);
        return Send(type, args =>
        {
            args.PutString("sourceType", state.Source.Type);
            args.PutString("sourceId", state.Source.Id);
            args.PutString("sourceTitle", state.Source.Title);
            args.PutLongArray("tracks", state.TrackIds.ToArray());
            args.PutInt("index", state.StartIndex);
            args.PutBoolean("shuffle", state.Shuffle);
        });
    }

    private Task Entry(PlaybackSessionCommand type, long entry) => Send(type, args => args.PutLong("entry", entry));

    private async Task Send(PlaybackSessionCommand type, Action<Bundle>? arguments = null)
        => await SendCore(await ControllerAsync(), type, arguments);

    private async Task SendCore(MediaController controller, PlaybackSessionCommand type, Action<Bundle>? arguments = null)
    {
        using var args = new Bundle();
        args.PutInt("command", (int)type);
        arguments?.Invoke(args);
        using var command = new SessionCommand(CommandAction, Bundle.Empty);
        var future = controller.SendCustomCommand(command, args)
            ?? throw new InvalidOperationException("The session did not return a command result.");
        if (await AwaitFuture<SessionResult>(future) is not { ResultCode: SessionResult.ResultSuccess } result)
            throw new InvalidOperationException($"Playback command {type} failed.");
        result.Dispose();
    }

    private Task<MediaController> ControllerAsync()
    {
        if (_ready is { IsFaulted: false, IsCanceled: false })
            return _ready;

        Disconnect();
        using var component = new ComponentName(context.PackageName!, PlaybackService.JavaName);
        using var token = new SessionToken(context, component);
        using var builder = new MediaController.Builder(context, token);
        _connection = builder.BuildAsync() ?? throw new InvalidOperationException("MediaController did not return a future.");
        return _ready = ConnectAndRestore(_connection);
    }

    private async Task<MediaController> ConnectAndRestore(IListenableFuture connection)
    {
        var controller = await AwaitFuture<MediaController>(connection)
            ?? throw new InvalidOperationException("MediaController returned no controller.");
        await SendCore(controller, PlaybackSessionCommand.Restore);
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
        future.AddListener(listener, context.MainExecutor);
        var result = await completion.Task;
        GC.KeepAlive(future);
        return result;
    }
}
