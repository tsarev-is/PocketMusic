using System.Globalization;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.Session;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Texts;
using static AndroidX.Media3.Common.BasePlayer.InterfaceConsts;
using MediaLibrarySession = AndroidX.Media3.Session.MediaLibraryService.MediaLibrarySession;

namespace PocketMusic.Android.Playback;

[Service(Name = JavaName, Exported = true, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeMediaPlayback)]
public sealed class PlaybackService : PlaybackLibraryService
{
    internal const string JavaName = "com.pocketmusic.playback.PlaybackService";
    private const string Channel = "playback";
    private const string LoudnessSetting = "playback.loudness";
    private const string PreampSetting = "playback.preamp";

    private readonly Handler _handler = new(Looper.MainLooper!);
    private PlaybackCoordinator _engine = null!;
    private Media3Player _adapter = null!;
    private IExoPlayer _player = null!;
    private MediaLibrarySession? _session;
    private QueueForwardingPlayer _forwarding = null!;
    private ReplayGainAudioProcessor _gain = null!;
    private LibrarySessionCallbacks _callbacks = null!;
    private LibraryCallback _callback = null!;
    private PlaybackObserver _observation = null!;
    private PlayerObserver _observer = null!;
    private QueueCommands _commands = null!;
    private AudioOutputMonitor _output = null!;
    private PlaybackSessionState _stream = null!;
    private LibraryEvents _library = null!;
    private IStorageAccess _access = null!;
    private IAppSettings _settings = null!;
    private ILogger _log = null!;
    private Java.Lang.Runnable _tick = null!;
    private Task<PlaybackSnapshot> _snapshot = null!;
    private int _scheduledTickDelay;
    private bool _restored;
    private volatile bool _destroyed;
    private bool _readable;
#if DEBUG
    private LoudnessInfo? _reportedGain;
    private PcmCapture _capture = null!;
    private PlaybackState? _debugState;
#endif

    public override void OnCreate()
    {
        base.OnCreate();
        var services = MainApplication.Services;
        _log = services.GetRequiredService<ILogger<PlaybackService>>();
        _settings = services.GetRequiredService<IAppSettings>();
        _library = services.GetRequiredService<LibraryEvents>();
        _access = services.GetRequiredService<IStorageAccess>();
        _readable = _access.HasAllFilesAccess && _access.IsMounted;
        _stream = services.GetRequiredService<PlaybackSessionState>();
        var store = services.GetRequiredService<IPlaybackSnapshotStore>();
        _snapshot = store.ReadAsync();

        _gain = new ReplayGainAudioProcessor();
#if DEBUG
        _capture = new PcmCapture();
        using var factory = new PlaybackRenderersFactory(this, _gain, _capture);
#else
        using var factory = new PlaybackRenderersFactory(this, _gain, null);
#endif
        using var builder = new ExoPlayerBuilder(this, factory);
        _player = builder.Build()!;
        using var attributes = new AudioAttributes.Builder().SetUsage(C.UsageMedia)!
            .SetContentType(C.AudioContentTypeMusic)!.Build();
        _player.SetAudioAttributes(attributes, true);
        _player.SetHandleAudioBecomingNoisy(true);
        _player.SetWakeMode(C.WakeModeLocal);
        _player.ShuffleModeEnabled = false;

        _adapter = new(_player, _gain, services.GetRequiredService<ThumbnailCache>(), MakePlaceholder());
        var mode = Enum.TryParse<LoudnessMode>(_settings.Get(LoudnessSetting), out var savedMode) ? savedMode : LoudnessMode.Auto;
        var preamp = double.TryParse(_settings.Get(PreampSetting), NumberStyles.Float, CultureInfo.InvariantCulture, out var savedPreamp) ? savedPreamp : 0;
        _engine = new(_adapter, services.GetRequiredService<IPlaybackCatalogue>(), services.GetService<IPlaylistRepository>(),
            store, new AndroidElapsedClock(), services.GetRequiredService<ILogger<PlaybackCoordinator>>(), mode, preamp);

        _commands = new(this);
        _forwarding = new QueueForwardingPlayer(_player, _commands);
        _callback = new LibraryCallback(this, _log);
        _callbacks = new(_callback);
        using var launch = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
        using var sessionActivity = PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var sessionBuilder = new MediaLibrarySession.Builder(this, _forwarding, _callbacks);
        _session = sessionBuilder.SetSessionActivity(sessionActivity)!.Build();
        ConfigureNotification();

        _tick = new Java.Lang.Runnable(Tick);
        _engine.StateChanged += Publish;
        _engine.Message += _stream.Publish;
#if DEBUG
        _engine.Message += LogDebugMessage;
#endif
        _observer = new(this);
        _observation = new(_player, _observer);
        _library.Changed += OnLibraryChange;
        _access.Changed += OnAccessChange;
        _output = new(this, _handler, _engine.SetOutput, _log);
    }

    protected override MediaLibrarySession? PlaybackSession => _session;

    public override void OnDestroy()
    {
        _destroyed = true;
        _handler.RemoveCallbacks(_tick);
        _library.Changed -= OnLibraryChange;
        _access.Changed -= OnAccessChange;
        _output.Close();
        _engine.StateChanged -= Publish;
        _engine.Message -= _stream.Publish;
#if DEBUG
        _engine.Message -= LogDebugMessage;
#endif
        _observation.Detach();
        if (_restored)
            _engine.Pause();
        _session?.Release();
        _player.Release();
        _session?.Dispose();
        _forwarding.Dispose();
        _commands.Dispose();
        _callbacks.Dispose();
        _callback.Dispose();
        _observation.Dispose();
        _observer.Dispose();
        _gain.Dispose();
#if DEBUG
        _capture.Close();
        _capture.Dispose();
#endif
        _output.Dispose();
        _tick.Dispose();
        _handler.Dispose();
        base.OnDestroy();
    }

    internal Task HandleCommandAsync(PlaybackSessionCommand command, Bundle args) =>
        WithSnapshot(() => HandleCommandCoreAsync(command, args)).Unwrap();

    private async Task HandleCommandCoreAsync(PlaybackSessionCommand command, Bundle args)
    {
        var entry = args.GetLong("entry");
        var tracks = args.GetLongArray("tracks") ?? [];
        switch (command)
        {
            case PlaybackSessionCommand.Restore:
                break;
            case PlaybackSessionCommand.PlayContext:
            case PlaybackSessionCommand.ReplaceQueue:
                var source = new QueueSource(args.GetString("sourceType") ?? "tracks", args.GetString("sourceId"), args.GetString("sourceTitle"));
                _engine.PlayContext(new(source, tracks, args.GetInt("index"), args.GetBoolean("shuffle")),
                    command == PlaybackSessionCommand.ReplaceQueue);
                break;
            case PlaybackSessionCommand.PlayNext:
                _engine.Insert(tracks, next: true, args.GetString("title"));
                break;
            case PlaybackSessionCommand.AddToEnd:
                _engine.Insert(tracks, next: false);
                break;
            case PlaybackSessionCommand.Remove:
                _engine.Remove(entry);
                break;
            case PlaybackSessionCommand.MoveUp:
            case PlaybackSessionCommand.MoveDown:
                _engine.MoveBy(entry, command == PlaybackSessionCommand.MoveUp ? -1 : 1);
                break;
            case PlaybackSessionCommand.Move:
                _engine.Move(entry, args.GetInt("index"));
                break;
            case PlaybackSessionCommand.Clear:
                _engine.Clear();
                break;
            case PlaybackSessionCommand.Reset:
                _engine.Reset();
                break;
            case PlaybackSessionCommand.JumpTo:
                _engine.JumpTo(entry);
                break;
            case PlaybackSessionCommand.Loudness:
                var mode = (LoudnessMode)args.GetInt("mode");
                var preamp = args.GetDouble("preamp");
                _engine.SetLoudness(mode, preamp);
                _settings.Set(LoudnessSetting, mode.ToString());
                _settings.Set(PreampSetting, preamp.ToString(CultureInfo.InvariantCulture));
                break;
            case PlaybackSessionCommand.Sleep:
                _engine.SetTimer((SleepChoice)args.GetInt("mode"));
                break;
            case PlaybackSessionCommand.OutputSwitcher:
                if (!_output.ShowSwitcher())
                    _engine.OutputSwitcherUnavailable();
                break;
            case PlaybackSessionCommand.Undo:
                if (Guid.TryParse(args.GetString("token"), out var token))
                    _engine.Undo(token);
                break;
            case PlaybackSessionCommand.SavePlaylist:
                await _engine.SaveQueueAsPlaylist(args.GetString("title") ?? "");
                break;
            case PlaybackSessionCommand.Rescan:
                await _engine.ScanLibraryAsync().ConfigureAwait(false);
                await OnMain(() =>
                {
                    _adapter.InvalidateArtwork();
                    _engine.RecheckFiles();
                    return true;
                }).ConfigureAwait(false);
                break;
#if DEBUG
            case PlaybackSessionCommand.DebugCapture:
                var name = args.GetString("name") ?? "";
                if (name.Length == 0)
                    _capture.Close();
                else if (name.Length <= 40 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                    _capture.Arm(CacheDir!.AbsolutePath, "pm-pcm-" + name);
                else
                    throw new ArgumentException("Capture name must be an ASCII label.");
                break;
            case PlaybackSessionCommand.DebugRepeat:
                _engine.SetRepeat((RepeatMode)args.GetInt("mode"));
                break;
            case PlaybackSessionCommand.DebugTimer:
                _engine.SetDebugTimer(TimeSpan.FromSeconds(Math.Max(1, args.GetInt("seconds"))));
                break;
#endif
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
    }

    internal Task<MediaSession.MediaItemsWithStartPosition> ResumeAsync(bool isForPlayback) =>
        WithSnapshot(() =>
        {
            var window = isForPlayback ? _engine.PrepareResumption() : _engine.Window;
            if (window.Items.IsEmpty)
                throw new Java.Lang.UnsupportedOperationException("There is no playable saved queue.");

            return PlaybackMediaItems.Resume(_adapter.Items(window.Items), window.CurrentIndex, _engine.PositionMs)!;
        }, installWindow: false);

    internal Task InsertMediaItemsAsync(IReadOnlyList<long> tracks, bool next) =>
        WithSnapshot(() =>
        {
            _engine.Insert(tracks, next);
            return true;
        });

    internal Task<MediaSession.MediaItemsWithStartPosition> SetMediaItemsAsync(long[] tracks, int index, long positionMs) =>
        WithSnapshot(() =>
        {
            _engine.PlayContext(new(new("tracks"), tracks, Math.Max(0, index)), replace: true, play: false);
            if (positionMs >= 0)
                _engine.SeekTo(positionMs);
            var window = _engine.Window;
            if (window.Items.IsEmpty)
                throw new Java.Lang.UnsupportedOperationException("The selected tracks are unavailable.");

            return PlaybackMediaItems.Resume(_adapter.Items(window.Items), window.CurrentIndex, _engine.PositionMs)!;
        });

    private async Task<T> WithSnapshot<T>(Func<T> operation, bool installWindow = true)
    {
        var snapshot = await _snapshot.ConfigureAwait(false);
        return await OnMain(() =>
        {
            if (!_restored)
            {
                _restored = true;
                _engine.Restore(snapshot, installWindow);
            }
            else if (installWindow && _player.MediaItemCount == 0 && !_engine.Window.Items.IsEmpty)
            {
                _adapter.SetWindow(_engine.Window, _engine.PositionMs);
            }

            return operation();
        }).ConfigureAwait(false);
    }

    private Task<T> OnMain<T>(Func<T> operation)
    {
        if (_destroyed)
            return Task.FromException<T>(new ObjectDisposedException(nameof(PlaybackService)));
        if (Looper.MyLooper() == Looper.MainLooper)
            return Task.FromResult(operation());

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_handler.Post(() =>
        {
            try
            {
                if (_destroyed)
                    throw new ObjectDisposedException(nameof(PlaybackService));
                completion.SetResult(operation());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }))
        {
            completion.TrySetException(new ObjectDisposedException(nameof(PlaybackService)));
        }
        return completion.Task;
    }

    private void Transport(Action<PlaybackCoordinator> command)
    {
        if (_restored)
            command(_engine);
        else
            _ = TransportAfterRestore(command);
    }

    private async Task TransportAfterRestore(Action<PlaybackCoordinator> command)
    {
        try
        {
            await WithSnapshot(() =>
            {
                command(_engine);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Could not restore the queue for a media command");
        }
    }

    private void Publish(object? sender, PlaybackState state)
    {
        _forwarding.UpdateModes(state.Queue.Shuffle, (int)state.Queue.Repeat);
        _stream.Publish(sender, state);
        ScheduleTick();
#if DEBUG
        if (_debugState is not { } previous || previous.IsPlaying != state.IsPlaying ||
            previous.Queue.Current != state.Queue.Current || previous.Queue.Repeat != state.Queue.Repeat ||
            previous.Queue.Shuffle != state.Queue.Shuffle || previous.Sleep.Choice != state.Sleep.Choice)
        {
            _log.LogDebug("PM_STATE playing={Playing} track={Track} position={Position} repeat={Repeat} shuffle={Shuffle} timer={Timer} native={Native} count={Count} wants={Wants} suppression={Suppression}",
                state.IsPlaying, state.Queue.Current?.TrackId, state.PositionMs, state.Queue.Repeat, state.Queue.Shuffle, state.Sleep.Choice,
                _player.PlaybackState, _player.MediaItemCount, _player.PlayWhenReady, _player.PlaybackSuppressionReason);
        }
        _debugState = state;
        if (_reportedGain != state.Loudness)
        {
            _reportedGain = state.Loudness;
            _log.LogDebug("LoudnessInfo {Mode} {Db:F1} dB", PlaybackTexts.Loudness(state.Loudness), state.Loudness.DisplayGainDb);
        }
#endif
    }

#if DEBUG
    private void LogDebugMessage(object? sender, PlaybackMessage message)
        => _log.LogDebug("PM_NOTICE {Kind} track={Track} {Title}", message.Kind, message.TrackId, message.Title);
#endif

    private void OnLibraryChange(object? sender, LibraryChange change) => Post(() =>
    {
        if (_restored)
        {
            _adapter.InvalidateArtwork();
            _engine.OnLibraryChange(change);
        }
    });

    private void OnAccessChange(object? sender, EventArgs args) => Post(CheckAccess);

    private void CheckAccess()
    {
        var available = _access.HasAllFilesAccess && _access.IsMounted;
        if (available && !_readable && _restored)
        {
            _adapter.InvalidateArtwork();
            _engine.RecheckFiles();
        }
        _readable = available;
    }

    private void ScheduleTick()
    {
        if (_destroyed)
            return;

        if (!_restored || !_engine.NeedsTick)
        {
            if (_scheduledTickDelay != 0)
                _handler.RemoveCallbacks(_tick);
            _scheduledTickDelay = 0;
            return;
        }

        var delay = _engine.NeedsFastTick ? 100 : 1000;
        if (_scheduledTickDelay != 0 && _scheduledTickDelay <= delay)
            return;
        if (_scheduledTickDelay != 0)
            _handler.RemoveCallbacks(_tick);
        _scheduledTickDelay = delay;
        _handler.PostDelayed(_tick, delay);
    }

    private void Tick()
    {
        _scheduledTickDelay = 0;
        if (_destroyed || !_restored)
            return;

        CheckAccess();
        _engine.Tick();
        ScheduleTick();
    }

    private void Post(Action action)
    {
        if (!_destroyed)
            _handler.Post(() => { if (!_destroyed) action(); });
    }

    private void ConfigureNotification()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        using var channel = new NotificationChannel(Channel, PlaybackTexts.Channel, NotificationImportance.Low);
        manager.CreateNotificationChannel(channel);
        using var builder = new DefaultMediaNotificationProvider.Builder(this);
        var provider = builder.SetChannelId(Channel)!.Build()!;
        provider.SetSmallIcon(Resource.Drawable.playback_note);
        SetMediaNotificationProvider(provider);
    }

    private global::Android.Net.Uri MakePlaceholder()
    {
        var path = System.IO.Path.Combine(CacheDir!.AbsolutePath, "playback-artwork.png");
        using var image = Bitmap.CreateBitmap(96, 96, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(image);
        canvas.DrawColor(Color.Rgb(47, 49, 56));
        using var note = GetDrawable(Resource.Drawable.playback_note)!;
        note.SetBounds(24, 24, 72, 72);
        note.Draw(canvas);
        using (var stream = File.Create(path))
            image.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        return global::Android.Net.Uri.FromFile(new Java.IO.File(path))!;
    }

    private sealed class AndroidElapsedClock : TimeProvider
    {
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => SystemClock.ElapsedRealtime();
    }

    private sealed class QueueCommands(PlaybackService service) : Java.Lang.Object, QueueForwardingPlayer.IQueueCommands
    {
        public void Play() => service.Transport(engine => engine.Play());
        public void Pause() => service.Transport(engine => engine.Pause());
        public void Next() => service.Transport(engine => engine.Next());
        public void Previous() => service.Transport(engine => engine.Previous());
        public void Seek(long positionMs) => service.Transport(engine => engine.SeekTo(Math.Max(0, positionMs)));
        public void SetShuffle(bool enabled) => service.Transport(engine => engine.SetShuffle(enabled));
        public void SetRepeat(int repeat) => service.Transport(engine => engine.SetRepeat((RepeatMode)repeat));
    }

    private sealed class PlayerObserver(PlaybackService service) : Java.Lang.Object, PlaybackObserver.IHost
    {
        public void MediaTransition(long repeatedEntryId) =>
            service.Post(() => service._engine.OnMediaTransition(repeatedEntryId > 0 ? repeatedEntryId : null));

        public void PlayerEnded() => service.Post(() =>
        {
            if (service._player.PlaybackState == StateEnded)
                service._engine.OnEnded();
        });

        public void PausedAtEnd()
        {
            var entry = CurrentEntryId();
            service.Post(() =>
            {
                if (!service._player.PlayWhenReady && CurrentEntryId() == entry)
                    service._engine.OnPauseAtEnd();
            });
        }

        public void PlayerEvents(PlayerEvents? events) => service.Post(() =>
        {
            service._engine.ObservePlayer(service._player.PlaybackSuppressionReason == PlaybackSuppressionReasonTransientAudioFocusLoss);
            service.ScheduleTick();
#if DEBUG
            if (events?.Contains(EventPlaybackStateChanged) == true)
                service._log.LogDebug("PM_NATIVE state={State} position={Position} count={Count} wants={Wants} suppression={Suppression}",
                    service._player.PlaybackState, service._player.CurrentPosition, service._player.MediaItemCount,
                    service._player.PlayWhenReady, service._player.PlaybackSuppressionReason);
            if (events?.Contains(EventIsPlayingChanged) == true)
                service._log.LogDebug("Playback IsPlaying {IsPlaying}", service._player.IsPlaying);
            if (events?.Contains(EventVolumeChanged) == true)
                service._log.LogDebug("Sleep timer volume {Volume:F4}", service._player.Volume);
#endif
        });

        public void PlayerFailed(PlaybackException? error)
        {
            if (error is null)
                return;

            var issue = error.ErrorCode is PlaybackException.ErrorCodeIoFileNotFound or PlaybackException.ErrorCodeIoNoPermission
                ? PlaybackIssue.FileMissing : PlaybackIssue.DecodeFailed;
            var id = EntryForError(error);
            var play = service._player.PlayWhenReady;
            service._log.LogWarning("Media3 playback error {Code}, entry {Entry}", error.ErrorCode, id);
            service.Post(() =>
            {
                if (error.Equals(service._player.PlayerError))
                    service._engine.OnPlayerError(issue, id, play);
            });
        }

        private long? EntryForError(PlaybackException error)
        {
            var player = service._player;
            var timeline = player.CurrentTimeline;
            if (error is ExoPlaybackException { MediaPeriodId.PeriodUid: { } uid } && timeline is not null)
            {
                var index = timeline.GetIndexOfPeriod(uid);
                if (index >= 0)
                {
                    using var period = new Timeline.Period();
                    return player.GetMediaItemAt(timeline.GetPeriod(index, period)!.WindowIndex)?.MediaMetadata?.Extras?
                        .GetLong(ReplayGainAudioProcessor.Entry);
                }
            }

            return CurrentEntryId();
        }

        private long? CurrentEntryId()
            => service._player.CurrentMediaItem?.MediaMetadata?.Extras?.GetLong(ReplayGainAudioProcessor.Entry);

        public void AudioStarted(long startTimeMs)
        {
            var elapsed = SystemClock.ElapsedRealtime() -
                (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startTimeMs);
            service._log.LogInformation("PM_PERF audio_position_advancing {ElapsedMs}", elapsed);
        }
    }
}
