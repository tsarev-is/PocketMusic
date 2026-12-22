using System.Globalization;
using Android.OS;
using AndroidX.Concurrent.Futures;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using Com.Pocketmusic.Playback;
using Google.Common.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using static AndroidX.Media3.Common.BasePlayer.InterfaceConsts;
using static AndroidX.Media3.Session.MediaLibraryService;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Playback;

internal sealed class LibraryCallback(PlaybackService service, CarBrowseTree tree, CarRequests requests, CarGrants grants, ILogger log) : Java.Lang.Object, LibrarySessionCallbacks.IHost
{
#if DEBUG
    /// <summary>
    /// A connection hint of the debug command: the own app is treated as this <see cref="ControllerKind"/>.
    /// </summary>
    internal const string DebugKind = "pm.controller-kind";
#endif

    // Only parts of the system get it, unlike the trust of Media3, which an app also has with access to the notifications.
    private const string SystemPermission = "android.permission.MEDIA_CONTENT_CONTROL";

    private const int GridItems = 2, ListItems = 1;

    private readonly CarOpenLists _open = new();

    /// <summary>
    /// The lists that a browser may still have open.
    /// </summary>
    internal IReadOnlyList<string> OpenLists => _open.Ids();

    public MediaSession.ConnectionResult? Connect(MediaSession? session, MediaSession.ControllerInfo? controller)
    {
        var kind = Identify(session, controller);
        var granted = ControllerPolicy.For(kind);
        using var builder = new MediaSession.ConnectionResult.AcceptedResultBuilder(session, controller);
        using var commands = new PlayerCommands.Builder();
        using var sessionBuilder = MediaSession.ConnectionResult.DefaultSessionAndLibraryCommands!.BuildUpon()!;
        if (granted.HasFlag(ControllerCommands.AppCommands))
            Add(sessionBuilder, MediaControllerPlaybackService.CommandAction);
        if (granted.HasFlag(ControllerCommands.Favorite))
        {
            Add(sessionBuilder, SessionButtons.Favorite!);
            Add(sessionBuilder, SessionButtons.Shuffle!);
            Add(sessionBuilder, SessionButtons.Repeat!);
        }

        builder.SetAvailableSessionCommands(sessionBuilder.Build());
        if (granted.HasFlag(ControllerCommands.EditQueue))
        {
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

            // Starts an item of the tree or a voice query. The notification has it too: the platform session announces the commands of
            // the notification, and without this one Android Auto does not offer voice.
            if (granted.HasFlag(ControllerCommands.PlayItems))
                commands.Add(CommandSetMediaItem);
        }

        using var available = commands.Build()!;
#if DEBUG
        log.LogDebug("PM_CONTROLLER package={Package} uid={Uid} kind={Kind} changeItems={Change} setItem={Set}",
            controller?.PackageName, controller?.Uid, kind, available.Contains(CommandChangeMediaItems),
            available.Contains(CommandSetMediaItem));
#endif
        return builder.SetAvailablePlayerCommands(available)!.Build();
    }

    public IListenableFuture? Root(MediaSession? session, MediaSession.ControllerInfo? browser, LibraryParams? @params)
    {
        if (!MayBrowse(session, browser, out var kind))
            return Result(LibraryResult.OfError(SessionError.ErrorPermissionDenied));
        using var extras = Styles(grid: false, playsGrid: false);
        return Result(PlaybackMediaItems.Root(Item(CarBrowseTree.Root, kind), extras));
    }

    public IListenableFuture? Item(MediaSession? session, MediaSession.ControllerInfo? browser, string? mediaId)
    {
        if (!MayBrowse(session, browser, out var kind))
            return Result(LibraryResult.OfError(SessionError.ErrorPermissionDenied));
        return Browse(async () => await tree.ItemAsync(mediaId ?? "", requests.Lifetime).ConfigureAwait(false) is { } node
            ? LibraryResult.OfItem(Item(node, kind), null)! : LibraryResult.OfError(SessionError.ErrorBadValue)!);
    }

    public IListenableFuture? Children(MediaSession? session, MediaSession.ControllerInfo? browser, string? parentId, int page, int pageSize,
        LibraryParams? @params)
    {
        if (!MayBrowse(session, browser, out var kind))
            return Result(LibraryResult.OfError(SessionError.ErrorPermissionDenied));
        return Browse(async () =>
        {
            if (await tree.ChildrenAsync(parentId ?? "", page, pageSize, requests.Lifetime).ConfigureAwait(false) is not { } nodes)
                return LibraryResult.OfError(SessionError.ErrorBadValue)!;
            _open.Add(parentId!);
            return List(nodes, kind, @params);
        });
    }

    public IListenableFuture? Search(MediaLibrarySession? session, MediaSession.ControllerInfo? browser, string? query, LibraryParams? @params)
    {
        if (!MayBrowse(session, browser, out _))
            return Result(LibraryResult.OfError(SessionError.ErrorPermissionDenied));
        return Browse(async () =>
        {
            var found = await tree.SearchAsync(query ?? "", requests.Lifetime).ConfigureAwait(false);
            service.OnPlayer(() =>
            {
                session!.NotifySearchResultChanged(browser, query, found.Count, @params);
                if (CarBrowseTree.SearchError(query, found) is { } error)
                    SendError(session, browser, error);
            });
            return LibraryResult.OfVoid()!;
        });
    }

    public IListenableFuture? Found(MediaSession? session, MediaSession.ControllerInfo? browser, string? query, int page, int pageSize,
        LibraryParams? @params)
    {
        if (!MayBrowse(session, browser, out var kind))
            return Result(LibraryResult.OfError(SessionError.ErrorPermissionDenied));
        return Browse(async () => List(CarBrowseTree.PageOf(await tree.SearchAsync(query ?? "", requests.Lifetime).ConfigureAwait(false), page, pageSize), kind, @params));
    }

    public IListenableFuture? Command(MediaSession? session, MediaSession.ControllerInfo? controller,
        SessionCommand? customCommand, Bundle? args)
    {
        var granted = ControllerPolicy.For(Identify(session, controller));
        var action = customCommand?.CustomAction;
        if (granted.HasFlag(ControllerCommands.Favorite) && (action == SessionButtons.Favorite || action == SessionButtons.Shuffle || action == SessionButtons.Repeat))
        {
            return Run(async () =>
            {
                await service.PressAsync(action!).ConfigureAwait(false);
                return new SessionResult(SessionResult.ResultSuccess);
            });
        }

        if (!granted.HasFlag(ControllerCommands.AppCommands) || action != MediaControllerPlaybackService.CommandAction || args is null)
            return Result(new SessionResult(SessionResult.ResultErrorPermissionDenied));

        // The controller lives in this process, so the session gets the controller's own Bundle, which the controller disposes as soon
        // as the command is sent. The command waits for the saved queue on a cold start, so it reads a copy of its own.
        var copy = new Bundle(args);
        return Run(async () =>
        {
            try
            {
                var success = await service.HandleCommandAsync((PlaybackSessionCommand)copy.GetInt("command"), copy);
                return new SessionResult(success ? SessionResult.ResultSuccess : SessionResult.ResultErrorIo);
            }
            finally
            {
                copy.Dispose();
            }
        });
    }

    public IListenableFuture? Resume(bool isForPlayback) => Run(async () => await service.ResumeAsync(isForPlayback));

    public IListenableFuture? Add(MediaSession? session, MediaSession.ControllerInfo? controller, string[]? mediaIds, string[]? searchQueries)
    {
        var granted = ControllerPolicy.For(Identify(session, controller));
        return Run(async () =>
        {
            if (!granted.HasFlag(ControllerCommands.PlayItems))
                throw new Java.Lang.SecurityException();
            var tracks = new List<long>();
            for (var i = 0; i < (mediaIds?.Length ?? 0); i++)
            {
                // A bare track ID names anything in the library; only the app itself edits its queue that way.
                if (!long.TryParse(mediaIds![i], CultureInfo.InvariantCulture, out var track))
                    tracks.AddRange(await service.Car.TracksToAddAsync(mediaIds[i], searchQueries?.ElementAtOrDefault(i), requests.Lifetime).ConfigureAwait(false));
                else if (granted.HasFlag(ControllerCommands.EditQueue))
                    tracks.Add(track);
                else
                    throw new Java.Lang.SecurityException();
            }

            if (tracks.Count > 0)
                await service.InsertMediaItemsAsync(tracks, next: false).ConfigureAwait(false);
            // The coordinator already updated the window at the correct insertion point.
            return new global::Android.Runtime.JavaList<MediaItem>();
        });
    }

    public IListenableFuture? Set(MediaSession? session, MediaSession.ControllerInfo? controller,
        IList<MediaItem>? mediaItems, string? mediaId, string? searchQuery, int startIndex, long startPositionMs)
    {
        var granted = ControllerPolicy.For(Identify(session, controller));
        if (granted.HasFlag(ControllerCommands.EditQueue) && long.TryParse(mediaId, out _))
        {
            requests.Supersede();
            service.Choices.Take();
            var tracks = ParseTrackIds(mediaItems);
            return Run(async () => await service.SetMediaItemsAsync(tracks, startIndex, startPositionMs));
        }

        if (!granted.HasFlag(ControllerCommands.PlayItems))
            return Run(() => Task.FromException<Java.Lang.Object>(new Java.Lang.SecurityException()));

        // The order of the touches is the order of these calls; what is found later than a newer touch is dropped.
        var turn = requests.Begin();
        service.Choices.Take();
        return CallbackToFutureAdapter.GetFuture(new FutureResolver(completer => _ = StartAsync(completer, turn, session!, controller, mediaId, searchQuery)));
    }

    private async Task StartAsync(CallbackToFutureAdapter.Completer completer, CarTurn turn, MediaSession session, MediaSession.ControllerInfo? controller,
        string? mediaId, string? query)
    {
        string? error;
        try
        {
            // The answer is given in the same turn of the main thread as the queue changes: Media3 puts it into the player there and then.
            error = await service.StartAsync(turn, mediaId, query, items => completer.Set(items)).ConfigureAwait(false);
            if (error is null)
                return;
        }
        catch (System.OperationCanceledException) when (!turn.IsCurrent)
        {
            completer.SetCancelled();
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (exception is not CarUnavailableException)
                log.LogError(exception, "An item of the car could not be started");
            error = CarTexts.Unavailable;
        }

        // Media3 ignores a failed request silently: the car learns the reason from the session, and what plays goes on.
        service.OnPlayer(() =>
        {
            if (turn.IsCurrent)
                SendError(session, controller, error);
        });
        completer.SetException(new Java.Lang.UnsupportedOperationException(error));
    }

    private static void SendError(MediaSession session, MediaSession.ControllerInfo? controller, string error) =>
        session.SendError(controller, new SessionError(SessionError.ErrorNotSupported, error));

    private bool MayBrowse(MediaSession? session, MediaSession.ControllerInfo? browser, out ControllerKind kind)
    {
        kind = Identify(session, browser);
        return ControllerPolicy.For(kind).HasFlag(ControllerCommands.Browse);
    }

    private ControllerKind Identify(MediaSession? session, MediaSession.ControllerInfo? controller)
    {
        if (controller is null)
            return ControllerKind.Stranger;
        var own = controller.PackageName == service.PackageName && controller.Uid == service.ApplicationInfo?.Uid;
#if DEBUG
        if (own && Enum.TryParse<ControllerKind>(controller.ConnectionHints?.GetString(DebugKind), out var pretended))
            return pretended;
#endif
        return ControllerPolicy.Identify(own, session?.IsMediaNotificationController(controller) == true, controller.PackageName,
            controller.IsPackageNameVerified, controller.IsTrusted,
            service.CheckPermission(SystemPermission, -1, controller.Uid) == global::Android.Content.PM.Permission.Granted);
    }

    private static void Add(SessionCommands.Builder commands, string action)
    {
        using var command = new SessionCommand(action, Bundle.Empty);
        commands.Add(command);
    }

    private LibraryResult List(IReadOnlyList<CarNode> nodes, ControllerKind kind, LibraryParams? @params) =>
        PlaybackMediaItems.List(nodes.Select(node => Item(node, kind)).ToArray(), @params)!;

    private MediaItem Item(CarNode node, ControllerKind kind)
    {
        using var extras = Styles(node.OpensGrid, node.PlaysGrid);
        if (node.Group is { } group)
            extras.PutString(MediaConstants.ExtrasKeyContentStyleGroupTitle, group);
        using var builder = new MediaMetadata.Builder()
            .SetTitle(node.Title)!
            .SetSubtitle(node.Subtitle)!
            .SetArtist(node.Id.Action == CarAction.Track ? node.Subtitle : null)!
            .SetIsBrowsable(Java.Lang.Boolean.ValueOf(node.Browsable))!
            .SetIsPlayable(Java.Lang.Boolean.ValueOf(!node.Browsable))!
            .SetExtras(extras)!;
        if (Picture(node, kind) is { } picture)
            builder.SetArtworkUri(picture);
        using var metadata = builder.Build()!;
        return new MediaItem.Builder().SetMediaId(node.Id.ToString())!.SetMediaMetadata(metadata)!.Build()!;
    }

    private Uri? Picture(CarNode node, ControllerKind kind)
    {
        if (node.Artwork is { } artwork)
        {
            // The provider is closed: Android Auto may read exactly the addresses it was shown, until the service ends.
            if (kind == ControllerKind.AndroidAuto)
                grants.Grant(artwork);
            return Uri.Parse(artwork.Address);
        }

        int? drawable = node.Icon switch
        {
            CarIcon.Home => Resource.Drawable.car_home,
            CarIcon.Playlists => Resource.Drawable.car_playlists,
            CarIcon.Library => Resource.Drawable.car_library,
            CarIcon.Play => Resource.Drawable.car_play,
            CarIcon.Shuffle => Resource.Drawable.car_shuffle,
            CarIcon.Radio => Resource.Drawable.playback_note,
            _ => null,
        };
        return drawable is { } id ? Uri.Parse("android.resource://" + service.PackageName + "/drawable/" + service.Resources!.GetResourceEntryName(id)) : null;
    }

    private static Bundle Styles(bool grid, bool playsGrid)
    {
        var extras = new Bundle();
        extras.PutInt(MediaConstants.ExtrasKeyContentStyleBrowsable, grid ? GridItems : ListItems);
        extras.PutInt(MediaConstants.ExtrasKeyContentStylePlayable, playsGrid ? GridItems : ListItems);
        return extras;
    }

    private static long[] ParseTrackIds(IList<MediaItem>? items)
        => items?.Where(item => long.TryParse(item.MediaId, out _)).Select(item => long.Parse(item.MediaId!,
            CultureInfo.InvariantCulture)).ToArray() ?? [];

    private static IListenableFuture Result(Java.Lang.Object? value) =>
        CallbackToFutureAdapter.GetFuture(new FutureResolver(completer => completer.Set(value)))!;

    private IListenableFuture Browse(Func<Task<LibraryResult>> action) => Run(async () =>
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (CarUnavailableException)
        {
            return LibraryResult.OfError(SessionError.ErrorInvalidState)!;
        }
    });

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
        catch (System.OperationCanceledException)
        {
            completer.SetCancelled();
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
