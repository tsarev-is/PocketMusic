using Android.OS;
using AndroidX.Concurrent.Futures;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using Com.Pocketmusic.Playback;
using Google.Common.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using static AndroidX.Media3.Common.BasePlayer.InterfaceConsts;
using static AndroidX.Media3.Session.MediaLibraryService;

namespace PocketMusic.Android.Playback;

internal sealed class LibraryCallback(PlaybackService service, ILogger log) : Java.Lang.Object, LibrarySessionCallbacks.IHost
{
    public MediaSession.ConnectionResult? Connect(MediaSession? session, MediaSession.ControllerInfo? controller)
    {
        var policy = ControllerPolicy.For(IsOwner(session, controller));
        using var builder = new MediaSession.ConnectionResult.AcceptedResultBuilder(session, controller);
        using var commands = new PlayerCommands.Builder();
        if (policy.HasFlag(ControllerCommands.EditQueue))
        {
            using var customCommand = new SessionCommand(MediaControllerPlaybackService.CommandAction, Bundle.Empty);
            using var sessionBuilder = MediaSession.ConnectionResult.DefaultSessionAndLibraryCommands!.BuildUpon();
            sessionBuilder!.Add(customCommand);
            builder.SetAvailableSessionCommands(sessionBuilder.Build());
            commands.AddAllCommands();
        }
        else
        {
            commands.AddAll(new[]
            {
                CommandPlayPause, CommandPrepare, CommandSeekToNext, CommandSeekToNextMediaItem, CommandSeekToPrevious,
                CommandSeekToPreviousMediaItem, CommandSeekInCurrentMediaItem, CommandSeekToDefaultPosition, CommandStop,
                CommandSetShuffleMode, CommandSetRepeatMode, CommandGetCurrentMediaItem, CommandGetTimeline,
                CommandGetMetadata, CommandGetAudioAttributes
            });
        }

        using var available = commands.Build()!;
#if DEBUG
        log.LogDebug("PM_CONTROLLER package={Package} uid={Uid} changeItems={Change} setItem={Set}",
            controller?.PackageName, controller?.Uid, available.Contains(CommandChangeMediaItems),
            available.Contains(CommandSetMediaItem));
#endif
        return builder.SetAvailablePlayerCommands(available)!.Build();
    }

    public IListenableFuture? Root(LibraryParams? @params)
    {
        using var metadata = new MediaMetadata.Builder().SetIsBrowsable(Java.Lang.Boolean.True)!
            .SetIsPlayable(Java.Lang.Boolean.False)!.Build();
        using var root = new MediaItem.Builder().SetMediaId("root")!.SetMediaMetadata(metadata)!.Build();
        return Result(LibraryResult.OfItem(root, @params));
    }

    public IListenableFuture? Children(LibraryParams? @params)
        => Result(LibraryResult.OfItemList(Array.Empty<MediaItem>(), @params));

    public IListenableFuture? Command(MediaSession? session, MediaSession.ControllerInfo? controller,
        SessionCommand? customCommand, Bundle? args)
    {
        if (!IsOwner(session, controller) || customCommand?.CustomAction != MediaControllerPlaybackService.CommandAction || args is null)
            return Result(new SessionResult(SessionResult.ResultErrorPermissionDenied));

        // The controller lives in this process, so the session gets the controller's own Bundle, which the controller disposes as soon
        // as the command is sent. The command waits for the saved queue on a cold start, so it reads a copy of its own.
        var copy = new Bundle(args);
        return Run(async () =>
        {
            try
            {
                await service.HandleCommandAsync((PlaybackSessionCommand)copy.GetInt("command"), copy);
                return new SessionResult(SessionResult.ResultSuccess);
            }
            finally
            {
                copy.Dispose();
            }
        });
    }

    public IListenableFuture? Resume(bool isForPlayback) => Run(async () => await service.ResumeAsync(isForPlayback));

    public IListenableFuture? Add(MediaSession? session, MediaSession.ControllerInfo? controller, IList<MediaItem>? mediaItems)
        => Run(async () =>
        {
            if (!IsOwner(session, controller))
                throw new Java.Lang.SecurityException();
            await service.InsertMediaItemsAsync(ParseTrackIds(mediaItems), next: false);
            // The coordinator already updated the window at the correct insertion point.
            return new global::Android.Runtime.JavaList<MediaItem>();
        });

    public IListenableFuture? Set(MediaSession? session, MediaSession.ControllerInfo? controller,
        IList<MediaItem>? mediaItems, int startIndex, long startPositionMs)
        => Run(async () =>
        {
            if (!IsOwner(session, controller))
                throw new Java.Lang.SecurityException();
            return await service.SetMediaItemsAsync(ParseTrackIds(mediaItems), startIndex, startPositionMs);
        });

    private bool IsOwner(MediaSession? session, MediaSession.ControllerInfo? controller)
        => controller?.PackageName == service.PackageName && controller?.Uid == service.ApplicationInfo?.Uid &&
            session?.IsMediaNotificationController(controller) != true;

    private static long[] ParseTrackIds(IList<MediaItem>? items)
        => items?.Where(item => long.TryParse(item.MediaId, out _)).Select(item => long.Parse(item.MediaId!,
            System.Globalization.CultureInfo.InvariantCulture)).ToArray() ?? [];

    private static IListenableFuture Result(Java.Lang.Object? value) =>
        CallbackToFutureAdapter.GetFuture(new FutureResolver(completer => completer.Set(value)))!;

    private IListenableFuture Run(Func<Task<Java.Lang.Object>> action) =>
        CallbackToFutureAdapter.GetFuture(new FutureResolver(completer => _ = CompleteAsync(completer, action)))!;

    private async Task CompleteAsync(CallbackToFutureAdapter.Completer completer, Func<Task<Java.Lang.Object>> action)
    {
        try
        {
            completer.Set(await action());
        }
        catch (Java.Lang.UnsupportedOperationException exception)
        {
            completer.SetException(exception);
        }
        catch (Exception exception)
        {
            log.LogError(exception, "Playback session callback failed");
            completer.SetException(new Java.Lang.IllegalStateException(exception.Message));
        }
    }

    private sealed class FutureResolver(Action<CallbackToFutureAdapter.Completer> attach)
        : Java.Lang.Object, CallbackToFutureAdapter.IResolver
    {
        public Java.Lang.Object AttachCompleter(CallbackToFutureAdapter.Completer? completer)
        {
            attach(completer!);
            return new Java.Lang.String("PocketMusic playback callback");
        }
    }
}
