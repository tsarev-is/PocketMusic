using PocketMusic.Core.Settings;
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
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.InternetRadio;
using AndroidX.Media3.DataSource;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;
using static AndroidX.Media3.Common.BasePlayer.InterfaceConsts;
using MediaLibrarySession = AndroidX.Media3.Session.MediaLibraryService.MediaLibrarySession;

namespace PocketMusic.Android.Playback;

[Service(Name = JavaName, Exported = true, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeMediaPlayback)]
public sealed class PlaybackService : PlaybackLibraryService
{
    internal const string JavaName = "com.pocketmusic.playback.PlaybackService";

    /// <summary>
    /// The action of ▶ on the home widget: a play or pause press that may start the process.
    /// </summary>
    internal const string WidgetPlayAction = "com.pocketmusic.playback.WIDGET_PLAY";

    private const string Channel = "playback";
    private static readonly TimeSpan WidgetStartLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How much of a stream is buffered again after a stall before it plays on.
    /// </summary>
    private const int StreamRebufferMs = 2000;

    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly CancellationTokenSource _measurementLifetime = new();
    private readonly Lock _snapshotLock = new();
    private PlaybackCoordinator _engine = null!;
    private PlaybackFileLeases _fileLeases = null!;
    private Media3Player _adapter = null!;
    private CrossfadePlayer _decks = null!;
    private MediaLibrarySession? _session;
    private QueueForwardingPlayer[] _forwarding = [];
    private ReplayGainAudioProcessor[] _gains = [];
    private SoftFader _fader = null!;
    private ISettingsStore _settings = null!;
    private LibrarySessionCallbacks _callbacks = null!;
    private LibraryCallback _callback = null!;
    private PlaybackObserver[] _observations = [];
    private PlayerObserver[] _observers = [];
    private QueueCommands _commands = null!;
    private AudioOutputMonitor _output = null!;
    private Widget.WidgetRenderer _widget = null!;
    private EqualizerEffect _equalizerEffect = null!;
    private EqualizerController _equalizer = null!;
    private PlaybackSessionState _stream = null!;
    private Core.Sync.RemotePlayback _remote = null!;
    private RemoteOutputSession _remoteSession = null!;
    private ComputerRouting _routing = null!;
    private LibraryEvents _library = null!;
    private IStorageAccess _access = null!;
    private IPlaybackSnapshotStore _store = null!;
    private IPreviewMarker? _previewMarker;
    private RadioStreamGuard _radioGuard = null!;
    private RadioStations _radioStations = null!;
    private StreamingConsents _consents = null!;
    private INetworkStatus _network = null!;
    private INetworkPlayback _networkTracks = null!;
    private NetworkLoudness? _networkLoudness;
    private Core.Acquisition.DownloadJobStore _downloads = null!;
    private Task<(RadioStation? Station, IReadOnlyList<RadioStation> Favorites)>? _radioSession;
    private int _radioFavoritesTurn;
    private ILogger _log = null!;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PlaceholderArt, global::Android.Net.Uri> _placeholderUris = new();
    private global::Android.Net.Uri _notePlaceholder = null!;
    private ThumbnailCache _thumbnails = null!;
    private ListeningJournal _journal = null!;
    private ResumePointStore _resumePoints = null!;
    private readonly CarRequests _requests = new();
    private CarPlayback _car = null!;
    private CarGrants _grants = null!;
    private CarHeart _heart = null!;
    private IFavoritesService _favorites = null!;
    private Core.Recommendations.Control.TasteReactions _reactions = null!;
    private IContinueProvider _continue = null!;
    private EditionStore _editions = null!;
    private PlaylistService _playlists = null!;
    private CarButtons? _buttons;
    private PodcastDownloads _episodeDownloads = null!;
    private PodcastStore _podcasts = null!;
    private bool _episodeButtons;
    private bool _treeRefreshScheduled;
    private Java.Lang.Runnable _tick = null!;
    private Java.Lang.Runnable _pauseTimeout = null!;
    private Java.Lang.Runnable _fadeStep = null!;
    private Java.Lang.Runnable _crossfadeStep = null!;
    private Java.Lang.Runnable _widgetStartCheck = null!;
    private Java.Lang.Runnable _treeRefresh = null!;
    private int? _widgetStart;
    private long _crossfadeDue = long.MaxValue;
    private Task<PlaybackSnapshot>? _snapshot;
    private int _scheduledTickDelay;
    private bool _pauseTimeoutScheduled;
    private bool _restored;
    private volatile bool _destroyed;
    private bool _readable;
#if DEBUG
    private LoudnessInfo? _reportedGain;
    private PcmCapture[] _captures = [];
    private PlaybackState? _debugState;
#endif

    private sealed class DocumentResolver(Storage.AndroidPublishFileSystem documents) : Java.Lang.Object, PlaybackSources.IResolver
    {
        public global::Android.Net.Uri? Resolve(global::Android.Net.Uri? direct) =>
            direct is null ? null : documents.ResolvePlaybackUri(direct);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        if (MainActivity.Current is null)
            (Application as MainApplication)?.RequestLibraryStart();
        var services = MainApplication.Services;
        _log = services.GetRequiredService<ILogger<PlaybackService>>();
        _library = services.GetRequiredService<LibraryEvents>();
        _access = services.GetRequiredService<IStorageAccess>();
        _readable = _access.HasCollectionAccess && _access.IsMounted;
        _stream = services.GetRequiredService<PlaybackSessionState>();
        Choices = services.GetRequiredService<PlaybackChoices>();
        _widget = services.GetRequiredService<Widget.WidgetRenderer>();
        _journal = services.GetRequiredService<ListeningJournal>();
        _resumePoints = services.GetRequiredService<ResumePointStore>();
        _store = services.GetRequiredService<IPlaybackSnapshotStore>();
        _previewMarker = services.GetService<IPreviewMarker>();
        _podcasts = services.GetRequiredService<PodcastStore>();
        _radioGuard = services.GetRequiredService<RadioStreamGuard>();
        _radioStations = services.GetRequiredService<RadioStations>();
        _consents = services.GetRequiredService<StreamingConsents>();
        _network = services.GetRequiredService<INetworkStatus>();
        _ = EnsureSnapshotAsync();
        _radioSession = ReadRadioSessionAsync();

        var documents = services.GetRequiredService<Storage.AndroidPublishFileSystem>();
        // One audio session for the life of the service: the equalizer is an effect of this session, on both players.
        var audio = (global::Android.Media.AudioManager)GetSystemService(AudioService)!;
        var audioSession = audio.GenerateAudioSessionId();
        var attributes = new AudioAttributes.Builder().SetUsage(C.UsageMedia)!
            .SetContentType(C.AudioContentTypeMusic)!.Build()!;
        _gains = [new ReplayGainAudioProcessor(), new ReplayGainAudioProcessor()];
#if DEBUG
        _captures = [new PcmCapture(), new PcmCapture()];
#endif
        // Two players for crossfades: each has its own decoder and ReplayGain processor.
        var players = new IExoPlayer[2];
        for (var index = 0; index < players.Length; index++)
        {
#if DEBUG
            using var factory = new PlaybackRenderersFactory(this, _gains[index], _captures[index]);
#else
            using var factory = new PlaybackRenderersFactory(this, _gains[index], null);
#endif
            using var builder = new ExoPlayerBuilder(this, factory);
            using var sources = PlaybackSources.Create(this, new DocumentResolver(documents),
                services.GetRequiredService<PlaybackSources.IPreviewFactory>(), services.GetRequiredService<NetworkTrackCache>());
            builder.SetMediaSourceFactory(sources!);
            // A stream (network track, preview, radio) sounds after 0.75 s of buffered audio instead of 1 s; files of the collection keep
            // the thresholds of Media3 for local playback.
            using var load = new DefaultLoadControl.Builder().SetBufferDurationsMsForStreaming(DefaultLoadControl.DefaultMinBufferMs,
                DefaultLoadControl.DefaultMaxBufferMs, (int)PocketMusic.Core.Sources.YouTube.StartFormat.Buffer.TotalMilliseconds,
                StreamRebufferMs)!.Build()!;
            builder.SetLoadControl(load);
            var player = builder.Build()!;
            if (audioSession > 0)
                player.SetAudioSessionId(audioSession);
            // Unplugged headphones pause both at once; the one that fades out is released with the pause.
            player.SetHandleAudioBecomingNoisy(true);
            player.SetWakeMode(C.WakeModeLocal);
            player.ShuffleModeEnabled = false;
            players[index] = player;
        }

#if DEBUG
        _decks = new(players, attributes, _captures);
#else
        _decks = new(players, attributes, null);
#endif

        var thumbnails = services.GetRequiredService<ThumbnailCache>();
        var artwork = new MediaSessionArtwork(hash => thumbnails.GetPath(hash, ThumbnailSizes.Small), () => thumbnails.Generation,
            TimeProvider.System);
        _notePlaceholder = MakePlaceholder();
        _adapter = new(_decks, _gains, artwork, _notePlaceholder, PlaceholderUri, documents.MediaUri,
            new PreviewRequests(services.GetRequiredService<PocketMusic.Core.Preview.PreviewStreamGuard>()), () => new RadioRequests(_radioGuard.Ticket),
            services.GetRequiredService<EpisodeStream>(),
            services.GetService<PocketMusic.Core.NetworkTracks.NetworkStartTimeline>() is { } timeline
                ? reference => timeline.Mark(reference, PocketMusic.Core.NetworkTracks.NetworkStartStage.Bytes) : null);
        var settings = services.GetRequiredService<ISettingsStore>();
        _settings = settings;
        var mode = settings.Get(SettingsKeys.LoudnessMode);
        var preamp = (double)settings.Get(SettingsKeys.Preamp);
        _fileLeases = services.GetRequiredService<PlaybackFileLeases>();
        _engine = new(_adapter, services.GetRequiredService<IPlaybackCatalogue>(), services.GetService<IPlaylistRepository>(),
            _store, AndroidElapsedClock.Instance, services.GetRequiredService<ILogger<PlaybackCoordinator>>(), mode, preamp,
            _journal, _resumePoints, _previewMarker, _fileLeases, () => settings.Get(SettingsKeys.Autoplay))
        {
            PreviewAddressPolicy = address => PreviewStreamPolicy.IsAllowed(address) || PreviewStreamPolicy.IsBandcamp(address)
                || PreviewStreamPolicy.IsStagedCopy(address, services.GetRequiredService<IAppDirectories>().StagingDirectory),
            RadioHost = _radioGuard,
            Podcasts = _podcasts,
            Network = _networkTracks = services.GetRequiredService<INetworkPlayback>(),
            // A start ends when the audio output advances, not when Media3 reports that it plays.
            HearsAudioOutput = true,
        };
        _networkTracks.Changed += OnNetworkTracks;
        _networkTracks.Unavailable += OnNetworkTrackUnavailable;
        _networkLoudness = services.GetService<NetworkLoudness>();
        if (_networkLoudness is not null) _networkLoudness.Measured += OnNetworkLoudness;
        _downloads = services.GetRequiredService<Core.Acquisition.DownloadJobStore>();
        _downloads.NetworkTrackAdopted += OnNetworkTrackAdopted;
        _engine.OnNetworkChanged(_network.IsConnected, _network.IsUnmetered);
        _network.Changed += OnNetworkChanged;
        _episodeDownloads = services.GetRequiredService<PodcastDownloads>();
        _episodeDownloads.Changed += OnEpisodeDownloads;
        _consents.Podcasts.Changed += OnPodcastConsent;
        _consents.VideoPodcasts.Changed += OnVideoConsent;
        _podcasts.Removed += OnPodcastRemoved;
        _podcasts.ProgressTaken += OnProgressTaken;
        _consents.InternetRadio.Changed += OnRadioConsent;
        _radioStations.Changed += OnRadioStations;
        _ = RefreshRadioFavoritesAsync();

        _engine.SetCrossfade(settings.Get(SettingsKeys.Crossfade), settings.Get(SettingsKeys.Smooth));
        _fader = new(AndroidElapsedClock.Instance, () => Lead.IsPlaying, () => Lead.PlayWhenReady, _adapter.SetSoftGain, () => _decks.Deck.LeadEntryId)
        {
            Enabled = settings.Get(SettingsKeys.SoftFades),
        };
        settings.Changed += OnSettingChanged;
        Shell.AndroidLanguage.Changed += OnLanguageChanged;

        _commands = new(this);
        _forwarding = [.. players.Select(player => new QueueForwardingPlayer(player, _commands))];
        _car = services.GetRequiredService<CarPlayback>();
        _favorites = services.GetRequiredService<IFavoritesService>();
        _heart = new(_favorites);
        _grants = new(GrantPicture, RevokePictures);
        _callback = new LibraryCallback(this, services.GetRequiredService<CarBrowseTree>(), _requests, _grants, _log);
        _callbacks = new(_callback);
        using var launch = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
        using var sessionActivity = PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var sessionBuilder = new MediaLibrarySession.Builder(this, _forwarding[_decks.Deck.LeadIndex], _callbacks);
        _session = sessionBuilder.SetSessionActivity(sessionActivity)!.Build();
        _stream.Token = _session!.PlatformToken;
        ConfigureNotification();

        // Before the buttons: they show what the chosen device plays.
        _remote = services.GetRequiredService<Core.Sync.RemotePlayback>();
        var catalogue = services.GetRequiredService<IPlaybackCatalogue>();
        _remoteSession = new(this, _remote, catalogue.GetTracks, _adapter.Item, _adapter.OtherItem, _handler, _log);
        _remote.Changed += OnRemote;
        _remote.StateChanged += OnRemoteState;
        _remoteSession.TrackRead += OnRemoteTrack;
        _routing = services.GetRequiredService<ComputerRouting>();
        _routing.Transferred += OnTransferred;
        OnTransferred();
        ShowButtons(PlaybackState.Empty);
        OnRemote();
        _tick = new Java.Lang.Runnable(Tick);
        _pauseTimeout = new Java.Lang.Runnable(CheckPauseTimeout);
        _widgetStartCheck = new Java.Lang.Runnable(() => EndWidgetStart(resumed: false));
        _fadeStep = new Java.Lang.Runnable(FadeStep);
        _crossfadeStep = new Java.Lang.Runnable(CrossfadeStep);
        _treeRefresh = new Java.Lang.Runnable(RefreshTree);
        _decks.Deck.LeadChanged += OnLeadChanged;
        _adapter.Crossfader.Started += OnCrossfadeStarted;
        _adapter.Crossfader.Finished += OnCrossfadeFinished;
        _adapter.TransitionChanged += OnTransitionChanged;
        _engine.StateChanged += Publish;
        _engine.Message += _stream.Publish;
#if DEBUG
        _engine.Message += LogDebugMessage;
#endif
        _observers = [new(this, 0), new(this, 1)];
        _observations = [new(players[0], _observers[0]), new(players[1], _observers[1])];
        _library.Changed += OnLibraryChange;
        _library.AnalysisChanged += OnAnalysisChanged;
        _library.SoundChanged += OnSoundChanged;
        _access.Changed += OnAccessChange;
        _thumbnails = thumbnails;
        _thumbnails.Rendered += OnThumbnailRendered;
        _continue = services.GetRequiredService<IContinueProvider>();
        _editions = services.GetRequiredService<EditionStore>();
        _playlists = services.GetRequiredService<PlaylistService>();
        _reactions = services.GetRequiredService<Core.Recommendations.Control.TasteReactions>();
        _favorites.Changed += OnFavorites;
        _continue.Changed += OnContinue;
        _editions.Changed += OnTreeChanged;
        _playlists.Changed += OnTreeChanged;
        _reactions.Changed += OnReactions;
        _ = LoadFavoritesAsync();
        // Without a session of its own the effect is not created (session 0 is the global output mix): the equalizer is unavailable.
        _equalizerEffect = new(audioSession, _handler, () => Lead.IsPlaying, _adapter.SetTransitionGain, ceiling =>
        {
            foreach (var gain in _gains)
                gain.SetSourceCeiling(ceiling);
        }, _log);
        _equalizer = new(settings, _equalizerEffect, services.GetRequiredService<EqualizerStatus>(), update => _handler.Post(() =>
        {
            if (!_destroyed)
                update();
        }), _log);
        _output = services.GetRequiredService<AudioOutputMonitor>();
        _output.OutputChanged += OnOutput;
        _output.Refresh();
        _equalizer.Start();
        var cache = CacheDir!.AbsolutePath;
        _ = Task.Run(() => PreparePlaceholders(cache, documents));
    }

    protected override MediaLibrarySession? PlaybackSession => _session;

    // The player the queue plays on: the one that fades in becomes it when a crossfade starts.
    private IExoPlayer Lead => _decks.Lead;

    private void OnSettingChanged(string key)
    {
        if (key == SettingsKeys.Crossfade.Name || key == SettingsKeys.Smooth.Name || key == SettingsKeys.SoftFades.Name)
            Post(() =>
            {
                _fader.Enabled = _settings.Get(SettingsKeys.SoftFades);
                if (!_fader.Enabled)
                    _fader.Flush();
                _engine.SetCrossfade(_settings.Get(SettingsKeys.Crossfade), _settings.Get(SettingsKeys.Smooth));
            });
    }

    // The media session follows the lead: the notification, the lock screen and the headset show the track that fades in.
    private void OnLeadChanged(int lead)
    {
        _adapter.InvalidateLyricsOffset();
        if (_session is not null && _remote.Chosen is null)
            _session.Player = _forwarding[lead];
    }

    // The session controls the device that plays.
    private void OnRemote()
    {
        if (_destroyed || _session is null)
            return;
        _remoteSession.Show();
        IPlayer player = _remote.Chosen is null ? _forwarding[_decks.Deck.LeadIndex] : _remoteSession.Player;
        if (!player.Equals(_session.Player))
        {
            _session.Player = player;
            _buttons = null;
            _episodeButtons = false;
            ShowButtons(Shown);
        }
    }

    private void OnRemoteState(object? sender, PlaybackState state)
    {
        if (_destroyed || _remote.Chosen is null)
            return;
        _remoteSession.Show();
        ShowButtons(state);
    }

    private void OnTransferred() => _remoteSession.Player.UpdateController(_routing.ControllerId);

    private void OnRemoteTrack() => ShowButtons(Shown);

    // What the chosen device does: the buttons and the widget are about it.
    private PlaybackState Shown => _remote.Chosen is null ? _engine.State : _remote.State;

    private void OnCrossfadeStarted(CrossfadeStart start)
    {
#if DEBUG
        _log.LogDebug("PM_CROSSFADE start from={From} to={To} position={Position} duration={Duration}",
            start.FromEntryId, start.ToEntryId, start.StartPositionMs, start.DurationMs);
#endif
        _engine.OnCrossfadeStarted(start);
    }

    // The track that faded out is released: its file may be moved or deleted again. Posted: an interrupt raises this in the middle
    // of a queue command, before the new window is installed.
    private void OnCrossfadeFinished() => Post(() => _engine.OnCrossfadeFinished());

    private void OnTransitionChanged() => ScheduleCrossfade(TimeSpan.Zero);

    private void ScheduleCrossfade(TimeSpan? delay)
    {
        if (_destroyed || delay is not { } wait)
            return;
        var due = SystemClock.UptimeMillis() + (long)wait.TotalMilliseconds;
        if (_crossfadeDue != long.MaxValue)
        {
            if (_crossfadeDue <= due)
                return;
            _handler.RemoveCallbacks(_crossfadeStep);
        }

        _crossfadeDue = due;
        _handler.PostAtTime(_crossfadeStep, due);
    }

    private void CrossfadeStep()
    {
        _crossfadeDue = long.MaxValue;
        if (_destroyed || !_restored)
            return;
        ScheduleCrossfade(_adapter.Crossfader.Step());
    }

    // «Мягкая пауза и перемотка»: the command waits for the fade-out, the fade-in follows it.
    private void Fade(SoftFadeKind kind, Action<PlaybackCoordinator> command) => Transport(engine =>
    {
        _fader.Run(kind, () => command(engine));
        if (_fader.IsActive)
        {
            _handler.RemoveCallbacks(_fadeStep);
            _handler.PostDelayed(_fadeStep, FadeCurve.StepMs);
        }
    });

    private void FadeStep()
    {
        if (_destroyed)
            return;
        if (_fader.Step())
            _handler.PostDelayed(_fadeStep, FadeCurve.StepMs);
    }

    protected override void AttachBaseContext(Context? @base) => base.AttachBaseContext(Shell.AndroidLanguage.Wrap(@base));

    // A new interface language: the channel name, the buttons of the notification and Android Auto, the widget and the open lists of
    // the car are written again; the music goes on.
    private void OnLanguageChanged(object? sender, EventArgs args)
    {
        Post(() =>
        {
            Shell.AndroidLanguage.RenameChannel(this, Channel, PlaybackTexts.Channel);
            _buttons = null;
            _episodeButtons = false;
            ShowButtons(Shown);
        });
        OnTreeChanged();
    }

    private void OnOutput(OutputDevice device)
    {
        _engine.SetOutput(device);
        _equalizer.SetOutput(device.Kind);
    }

    /// <summary>
    /// Takes ▶ of the widget. The service was started for the foreground and has seconds to show a notification, while Media3
    /// shows its own only once a queue is loaded: a silent placeholder under the same number holds the foreground until Media3
    /// replaces it, and the press goes on as the media button it is.
    /// </summary>
    /// <param name="intent">
    /// The start request.
    /// </param>
    /// <param name="flags">
    /// How the system delivers it.
    /// </param>
    /// <param name="startId">
    /// The number of this start.
    /// </param>
    /// <returns>
    /// How the system restarts the service.
    /// </returns>
    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        if (intent?.Action != WidgetPlayAction)
            return base.OnStartCommand(intent, flags, startId);

        PromoteForWidget();
        _widgetStart = startId;
        _handler.RemoveCallbacks(_widgetStartCheck);
        _handler.PostDelayed(_widgetStartCheck, (long)WidgetStartLimit.TotalMilliseconds);
        // Pausing a station releases its media item. Only an explicit press can reopen it, never system resumption.
        if (_restored && _remote.Chosen is null && _engine.State.Radio is { } radio && Lead.MediaItemCount == 0)
        {
            _fader.Drop();
            if (radio.Wanted)
                _engine.Pause();
            else
                _engine.Play();
            return StartCommandResult.NotSticky;
        }

        using var key = new global::Android.Views.KeyEvent(global::Android.Views.KeyEventActions.Down, global::Android.Views.Keycode.MediaPlayPause);
        using var press = new Intent(this, typeof(PlaybackService)).SetAction(Intent.ActionMediaButton)!.PutExtra(Intent.ExtraKeyEvent, key);
        return base.OnStartCommand(press, flags, startId);
    }

    private void PromoteForWidget()
    {
        // The notification Media3 shows stays as it is. Without one the placeholder is deferred: Media3's own, or nothing when there
        // is nothing to play, is what the owner sees.
        const int id = DefaultMediaNotificationProvider.DefaultNotificationId;
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        if (manager.GetActiveNotifications()?.FirstOrDefault(shown => shown.Id == id)?.Notification is { } current)
        {
            StartForeground(id, current, global::Android.Content.PM.ForegroundService.TypeMediaPlayback);
            return;
        }

        using var builder = new Notification.Builder(this, Channel)
            .SetSmallIcon(Resource.Drawable.playback_note)!
            .SetForegroundServiceBehavior((int)NotificationForegroundService.Deferred)!;
        using var notification = builder.Build();
        StartForeground(id, notification, global::Android.Content.PM.ForegroundService.TypeMediaPlayback);
    }

    // A press of the widget ends when the queue is in the player (Media3 has its notification) or could not be resumed: then the
    // placeholder goes, the service stops unless something else holds it, and the widget is drawn again from what is known.
    private void EndWidgetStart(bool resumed)
    {
        if (_widgetStart is not { } startId)
            return;
        _handler.RemoveCallbacks(_widgetStartCheck);
        _widgetStart = null;
        if (resumed || Lead.MediaItemCount > 0 || _remote.Chosen is not null)
            return;
        _log.LogInformation("The widget found nothing to play.");
        StopForeground(StopForegroundFlags.Remove);
        StopSelf(startId);
        _ = _widget.Updates.RefreshAsync();
    }

    /// <summary>
    /// The app was swiped away from the recent apps: the music stops with it, as the owner closed the app, and the queue stays for «Продолжить».
    /// Media3 itself would play on while something plays.
    /// </summary>
    /// <param name="rootIntent">
    /// The intent of the task that was removed.
    /// </param>
    public override void OnTaskRemoved(Intent? rootIntent)
    {
        _log.LogInformation("The app was closed from the recent apps: the music stops.");
        // A computer plays on: only the phone lets go of it.
        _remote.Leave();
        _fader.Drop();
        if (_restored)
        {
            _engine.Pause();
            // A car may keep the service, which would go on looking for the address of an episode.
            _engine.SuspendEpisode();
        }
        PauseAllPlayersAndStopSelf();
    }

    public override void OnDestroy()
    {
        _destroyed = true;
        // Nothing the car still reads may change the queue or grant a picture after this.
        _requests.Dispose();
        _grants.Close();
        // The service is gone with its music: «Не учитывать эту сессию» ends here too.
        MainApplication.Services.GetRequiredService<ExcludedSession>().Stopped();
        _measurementLifetime.Cancel();
        _measurementLifetime.Dispose();
        _handler.RemoveCallbacks(_tick);
        _handler.RemoveCallbacks(_pauseTimeout);
        _handler.RemoveCallbacks(_fadeStep);
        _handler.RemoveCallbacks(_crossfadeStep);
        _handler.RemoveCallbacks(_widgetStartCheck);
        _handler.RemoveCallbacks(_treeRefresh);
        _settings.Changed -= OnSettingChanged;
        Shell.AndroidLanguage.Changed -= OnLanguageChanged;
        _decks.Deck.LeadChanged -= OnLeadChanged;
        _adapter.Crossfader.Started -= OnCrossfadeStarted;
        _adapter.Crossfader.Finished -= OnCrossfadeFinished;
        _adapter.TransitionChanged -= OnTransitionChanged;
        _remote.Changed -= OnRemote;
        _remote.StateChanged -= OnRemoteState;
        _remoteSession.TrackRead -= OnRemoteTrack;
        _routing.Transferred -= OnTransferred;
        _library.Changed -= OnLibraryChange;
        _library.AnalysisChanged -= OnAnalysisChanged;
        _library.SoundChanged -= OnSoundChanged;
        _access.Changed -= OnAccessChange;
        _thumbnails.Rendered -= OnThumbnailRendered;
        _favorites.Changed -= OnFavorites;
        _continue.Changed -= OnContinue;
        _editions.Changed -= OnTreeChanged;
        _playlists.Changed -= OnTreeChanged;
        _reactions.Changed -= OnReactions;
        _network.Changed -= OnNetworkChanged;
        _networkTracks.Changed -= OnNetworkTracks;
        _networkTracks.Unavailable -= OnNetworkTrackUnavailable;
        if (_networkLoudness is not null) _networkLoudness.Measured -= OnNetworkLoudness;
        _downloads.NetworkTrackAdopted -= OnNetworkTrackAdopted;
        _episodeDownloads.Changed -= OnEpisodeDownloads;
        _consents.Podcasts.Changed -= OnPodcastConsent;
        _consents.VideoPodcasts.Changed -= OnVideoConsent;
        _podcasts.Removed -= OnPodcastRemoved;
        _podcasts.ProgressTaken -= OnProgressTaken;
        _consents.InternetRadio.Changed -= OnRadioConsent;
        _radioStations.Changed -= OnRadioStations;
        _radioGuard.Close();
        _output.OutputChanged -= OnOutput;
        _equalizer.Dispose();
        _equalizerEffect.Dispose();
        _engine.StateChanged -= Publish;
        _engine.Message -= _stream.Publish;
#if DEBUG
        _engine.Message -= LogDebugMessage;
#endif
        foreach (var observation in _observations)
            observation.Detach();
        if (_restored)
        {
            _engine.Pause();
            _ = _widget.Updates.UpdateAsync(null);
        }
        _adapter.EndEpisodeRequests();
        _stream.Token = null;
        _session?.Release();
        foreach (var player in _decks.Players)
            player.Release();
        _fileLeases.Clear();
        _session?.Dispose();
        _remoteSession.Dispose();
        foreach (var forwarding in _forwarding)
            forwarding.Dispose();
        _commands.Dispose();
        _callbacks.Dispose();
        _callback.Dispose();
        foreach (var observation in _observations)
            observation.Dispose();
        foreach (var observer in _observers)
            observer.Dispose();
        foreach (var gain in _gains)
            gain.Dispose();
#if DEBUG
        foreach (var capture in _captures)
        {
            capture.Close();
            capture.Dispose();
        }
#endif
        _tick.Dispose();
        _pauseTimeout.Dispose();
        _fadeStep.Dispose();
        _crossfadeStep.Dispose();
        _treeRefresh.Dispose();
        _handler.Dispose();
        base.OnDestroy();
    }

    internal Task<bool> HandleCommandAsync(PlaybackSessionCommand command, Bundle args)
    {
        // Before the command begins a selection: one that comes late must not end the search for what was chosen after it.
        if (Choices.IsLate(args.ContainsKey("choice") ? args.GetLong("choice") : null))
            return Task.FromResult(true);
        // A cold start can await several reads. Order choices by the press, before any of them can finish.
        var selection = command.BeginSelection(_requests);
        return WithSnapshot(() =>
        {
            if (selection.IsCancellationRequested)
                return Task.FromResult(true);
            // A skip, a seek or a pause still waiting for its soft fade belongs to the queue these commands replace.
            if (selection.CanBeCanceled && command != PlaybackSessionCommand.StartEpisode ||
                command is PlaybackSessionCommand.Reset or PlaybackSessionCommand.EndPreview or PlaybackSessionCommand.Undo)
                _fader.Drop();
            return HandleCommandCoreAsync(command, args, selection);
        }).Unwrap();
    }

    private static PreviewItem ReadPreview(Bundle args)
    {
        var pairs = args.GetStringArray("headers") ?? [];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < pairs.Length; i += 2)
            headers[pairs[i]] = pairs[i + 1];
        return new PreviewItem(args.GetString("ref") ?? "", args.GetString("url") ?? "", headers, args.GetString("title") ?? "", args.GetString("artist"),
            args.ContainsKey("durationMs") ? args.GetLong("durationMs") : null)
        {
            Hls = args.GetBoolean("hls"),
        };
    }

    private static RadioStation ReadStation(Bundle args) =>
        new(args.GetString("source") == nameof(RadioSource.Url) ? RadioSource.Url : RadioSource.RadioBrowser, args.GetString("sourceId"),
            args.GetString("name") ?? "", args.GetString("url") ?? "")
        {
            Homepage = args.GetString("homepage"),
            FaviconUrl = args.GetString("favicon"),
            Tags = args.GetString("tags") ?? "",
            CountryCode = args.GetString("country"),
            Codec = args.GetString("codec"),
            Bitrate = args.ContainsKey("bitrate") ? args.GetInt("bitrate") : null,
            Hls = args.GetBoolean("hls"),
        };

    private static QueueRefill ReadRefill(Bundle args, long entry, long[] tracks)
    {
        var exposures = args.GetLongArray("exposures") ?? [];
        var rows = args.GetIntArray("listRows") ?? [];
        var surface = args.GetString("originSurface") ?? PlaybackSurfaces.Tracks;
        return new QueueRefill((QueuePart)args.GetInt("part"), args.GetString("sourceType") is { } type ? new QueueSource(type, args.GetString("sourceId")) : null, entry,
            tracks.Select((track, i) => new RefillTrack(track, new QueueOrigin(surface, args.GetString("originId"), PlaybackInitiator.Auto,
                exposures.ElementAtOrDefault(i) is > 0 and var exposure ? exposure : null, args.GetString("listId"), rows.ElementAtOrDefault(i)))).ToArray(),
            args.GetBoolean("replace"))
        {
            OnSkip = args.GetBoolean("onSkip"),
            NextSource = args.GetString("nextType") is { } next ? new QueueSource(next, args.GetString("nextId"), args.GetString("nextTitle")) : null,
            Revision = args.ContainsKey("revision") ? args.GetLong("revision") : null,
        };
    }

    private async Task<bool> HandleCommandCoreAsync(PlaybackSessionCommand command, Bundle args, CancellationToken selection)
    {
        var entry = args.GetLong("entry");
        var tracks = args.GetLongArray("tracks") ?? [];
        switch (command)
        {
            case PlaybackSessionCommand.Restore:
                break;
            case PlaybackSessionCommand.WidgetNext:
            case PlaybackSessionCommand.WidgetPrevious:
                if (_remote.Chosen is not null)
                {
                    await (command == PlaybackSessionCommand.WidgetNext ? _remote.Next() : _remote.Previous()).ConfigureAwait(false);
                    return true;
                }

                // WithSnapshot has restored the queue. Acknowledge the skip only after its checkpoint.
                if (command == PlaybackSessionCommand.WidgetNext)
                    _engine.Next();
                else
                    _engine.Previous();
                return await _engine.WaitForPendingWritesAsync().ConfigureAwait(false);
            case PlaybackSessionCommand.PlayContext:
            case PlaybackSessionCommand.ReplaceQueue:
                var source = new QueueSource(args.GetString("sourceType") ?? "tracks", args.GetString("sourceId"), args.GetString("sourceTitle"));
                _engine.PlayContext(
                    new(source, tracks, args.GetInt("index"), args.GetBoolean("shuffle"), args.GetLong("positionMs"), args.GetString("originSurface"), args.GetIntArray("sourceIndices"),
                        args.GetLongArray("exposures"), args.GetString("listId"), args.GetIntArray("listRows"), (QueueOrder)args.GetInt("order"), args.GetIntArray("inserts")) { AsWhole = args.GetBoolean("asWhole") },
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
            case PlaybackSessionCommand.Refill:
                _engine.Refill(ReadRefill(args, entry, tracks));
                break;
            case PlaybackSessionCommand.Autoplay:
                _engine.SetAutoplay(args.GetBoolean("enabled"));
                break;
            case PlaybackSessionCommand.TakeOver:
                if (_stream.Arrival is { } arrival && _engine.TakeOver(arrival.Queue))
                    arrival.IsTaken = await _engine.WaitForPendingWritesAsync().ConfigureAwait(false);
                return true;
            case PlaybackSessionCommand.GoOn:
                _fader.Drop();
                if (_stream.Arrival is { } coming && _engine.GoOn(coming.Queue, coming.Plays))
                {
                    // It is here and may sound also when it could not be written down.
                    coming.IsTaken = true;
                    await _engine.WaitForPendingWritesAsync().ConfigureAwait(false);
                }

                return true;
            case PlaybackSessionCommand.Rest:
                _fader.Drop();
                _engine.Rest();
                return true;
            case PlaybackSessionCommand.Reset:
                _engine.Reset();
                var saved = await _engine.WaitForPendingWritesAsync().ConfigureAwait(false);
                await _journal.FlushAsync().ConfigureAwait(false);
                await _resumePoints.FlushAsync().ConfigureAwait(false);
                return saved;
            case PlaybackSessionCommand.SkipForReaction:
                // «Не нравится» skips like the next button: with the soft fade, and only if the track still plays when it ends.
                Fade(SoftFadeKind.Skip, engine => engine.SkipForReaction(entry));
                break;
            case PlaybackSessionCommand.JumpTo:
                _engine.JumpTo(entry);
                break;
            case PlaybackSessionCommand.StartPreview:
                _engine.StartPreview(ReadPreview(args));
                break;
            case PlaybackSessionCommand.ReplacePreview:
                _engine.ReplacePreviewStream(ReadPreview(args));
                break;
            case PlaybackSessionCommand.EndPreview:
                _engine.EndPreview(args.GetBoolean("restore"));
                break;
            case PlaybackSessionCommand.StartEpisode:
                var episodeId = args.GetString("episode");
                var segment = (PodcastSegment)args.GetInt("segment");
                List<Episode> episodes;
                try
                {
                    episodes = await _podcasts.EpisodesAsync(selection).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException) when (selection.IsCancellationRequested)
                {
                    break;
                }
                await OnMain(() =>
                {
                    if (!selection.IsCancellationRequested && episodes.FirstOrDefault(e => e.Id == episodeId) is { } selected &&
                        (MayStream(selected) || selected.Downloaded))
                    {
                        _fader.Drop();
                        _engine.StartEpisode(selected, EpisodeQueue.For(episodes, segment, selected.PodcastId)
                            .SkipWhile(e => e.Id != episodeId).Skip(1).Where(e => MayStream(e) || e.Downloaded));
                    }
                    return true;
                }).ConfigureAwait(false);
                break;
            case PlaybackSessionCommand.ResetEpisode:
                _engine.ResetEpisode(args.GetString("episode") ?? "");
                break;
            case PlaybackSessionCommand.EpisodeSpeed:
                _engine.EpisodeSpeed(args.GetInt("speed"));
                break;
            case PlaybackSessionCommand.StartRadio:
                _engine.StartRadio(ReadStation(args));
                break;
            case PlaybackSessionCommand.EndRadio:
                _engine.EndRadio();
                break;
            case PlaybackSessionCommand.RadioNext:
            case PlaybackSessionCommand.RadioPrevious:
                // The next or the previous favourite station: a live item has no seek command for the controller to send.
                if (_engine.IsRadio)
                    Fade(SoftFadeKind.Skip, command == PlaybackSessionCommand.RadioNext ? engine => engine.Next() : engine => engine.Previous());
                break;
            case PlaybackSessionCommand.Loudness:
                var mode = (LoudnessMode)args.GetInt("mode");
                var preamp = args.GetDouble("preamp");
                _engine.SetLoudness(mode, preamp);
                break;
            case PlaybackSessionCommand.Sleep:
                _engine.SetTimer((SleepChoice)args.GetInt("mode"));
                break;
            case PlaybackSessionCommand.OutputSwitcher:
                // A computer that was paired a moment ago comes into the open list.
                _routing.Refresh();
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
                {
                    foreach (var capture in _captures)
                        capture.Close();
                }
                else if (name.Length <= 40 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    // A crossfade sounds on both players: each one writes its own file, the second one with the suffix «-b».
                    _captures[0].Arm(CacheDir!.AbsolutePath, "pm-pcm-" + name);
                    _captures[1].Arm(CacheDir!.AbsolutePath, "pm-pcm-" + name + "-b");
                }
                else
                    throw new ArgumentException("Capture name must be an ASCII label.");
                break;
            case PlaybackSessionCommand.DebugRepeat:
                _engine.SetRepeat((RepeatMode)args.GetInt("mode"));
                break;
            case PlaybackSessionCommand.DebugTimer:
                _engine.SetDebugTimer(TimeSpan.FromSeconds(Math.Max(1, args.GetInt("seconds"))));
                break;
            case PlaybackSessionCommand.DebugJournalCheckPause:
                _journal.CheckPauseTimeout();
                SchedulePauseTimeout(forceReschedule: true);
                break;
#endif
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
        return true;
    }

    internal Task<MediaSession.MediaItemsWithStartPosition> ResumeAsync(bool isForPlayback) =>
        WithSnapshot(() =>
        {
            // A resumption item carries no network URL. The play command opens the enclosure through its ticket.
            if (_engine.State.Episode is { } episode)
                return PlaybackMediaItems.Resume([Media3Player.EpisodeItem(episode, episode.MediaId)], 0, episode.Resume)!;
            var window = isForPlayback ? _engine.PrepareResumption() : _engine.Window;
            if (window.Items.IsEmpty)
            {
                if (isForPlayback)
                    Post(() => EndWidgetStart(resumed: false));
                throw new Java.Lang.UnsupportedOperationException("There is no playable saved queue.");
            }

            return PlaybackMediaItems.Resume(_adapter.Items(window.Items), window.CurrentIndex, _engine.PositionMs)!;
        }, installWindow: false);

    /// <summary>
    /// The queues of the car.
    /// </summary>
    internal CarPlayback Car => _car;

    internal PlaybackChoices Choices { get; private set; } = null!;

    /// <summary>
    /// Starts an item of the tree or a voice query of the car. The queue changes only when there is something to play and nothing newer was
    /// asked for; <paramref name="deliver"/> gets the window in the same turn of the main thread.
    /// </summary>
    /// <returns>
    /// The text of the error, or <see langword="null"/> when the window was delivered.
    /// </returns>
    internal async Task<string?> StartAsync(CarTurn turn, string? mediaId, string? query, Action<MediaSession.MediaItemsWithStartPosition> deliver)
    {
        var request = string.IsNullOrEmpty(mediaId)
            ? await _car.ResolveQueryAsync(query, () => WithSnapshot(() => _engine.State.Queue.Current is not null), turn.Token).ConfigureAwait(false)
            : await _car.ResolveAsync(mediaId, turn.Token).ConfigureAwait(false);
        if (!request.Resume && request.Queue is null)
            return request.NoRadio is { } outcome ? EditionTexts.NoRadio(outcome, Core.Recommendations.Endless.RadioSeed.MyRadio) : request.Error ?? CarTexts.Unavailable;

        return await WithSnapshot(() =>
        {
            turn.Token.ThrowIfCancellationRequested();
            // What is asked for in the car sounds in the car.
            _remote.Leave();
            _fader.Drop();
            PlaybackWindow window;
            if (request.Queue is { } queue)
            {
                _engine.PlayContext(queue, play: false);
                window = _engine.Window;
            }
            else
            {
                // «Включи музыку» means the queue, also over a station or an episode.
                window = _engine.ResumeQueue();
            }

            if (window.Items.IsEmpty)
                return CarTexts.Unavailable;
            deliver(PlaybackMediaItems.Resume(_adapter.Items(window.Items), window.CurrentIndex, _engine.PositionMs)!);
            return null;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Presses one of the <see cref="SessionButtons"/>.
    /// </summary>
    internal async Task PressAsync(string action)
    {
        if (_remote.Chosen is not null)
        {
            var there = _remote.State;
            if (action == SessionButtons.Shuffle)
                await _remote.SetShuffle(!there.Queue.Shuffle).ConfigureAwait(false);
            else if (action == SessionButtons.Repeat)
                await _remote.CycleRepeat().ConfigureAwait(false);
            else if (action == SessionButtons.Favorite)
                await _heart.PressAsync(there, _requests.Lifetime).ConfigureAwait(false);
            return;
        }

        var state = await WithSnapshot(() =>
        {
            if (action == SessionButtons.Shuffle)
                _engine.SetShuffle(!_engine.State.Queue.Shuffle);
            else if (action == SessionButtons.Repeat)
                _engine.SetRepeat(_engine.State.Queue.NextRepeat());
            return _engine.State;
        }).ConfigureAwait(false);
        if (action == SessionButtons.Favorite)
            await _heart.PressAsync(state, _requests.Lifetime).ConfigureAwait(false);
    }

    internal void OnPlayer(Action action) => Post(action);

    private void GrantPicture(string address)
    {
        using var uri = global::Android.Net.Uri.Parse(address);
        GrantUriPermission(ControllerPolicy.AndroidAutoPackage, uri, ActivityFlags.GrantReadUriPermission);
    }

    private void RevokePictures(string root)
    {
        using var uri = global::Android.Net.Uri.Parse(root);
        RevokeUriPermission(uri, ActivityFlags.GrantReadUriPermission);
    }

    private async Task LoadFavoritesAsync()
    {
        try
        {
            await _heart.LoadAsync(_requests.Lifetime).ConfigureAwait(false);
            Post(() => ShowButtons(Shown));
            // The library is open now: lists that could not be read before are asked for again.
            OnTreeChanged();
        }
        catch (System.OperationCanceledException)
        {
            // The service ended.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning(exception, "Liked could not be read for the media session.");
        }
    }

    private void ShowButtons(PlaybackState state)
    {
        if (state.Episode is not null)
        {
            if (_restored)
                _ = _widget.Updates.UpdateAsync(WidgetState.From(state, null, null));
            if (_session is not null && !_episodeButtons)
            {
                _episodeButtons = true;
                _buttons = null;
                SessionButtons.Episode(_session, CarTexts.Back15, CarTexts.Forward30);
            }
            return;
        }
        _episodeButtons = false;
        var buttons = _heart.Show(state);
        if (_restored)
        {
            var window = _engine.Window;
            var track = _remote.Chosen is not null ? _remoteSession.Track : window.CurrentIndex >= 0 ? window.Items[window.CurrentIndex].Track : null;
            _ = _widget.Updates.UpdateAsync(WidgetState.From(state, track, buttons.CanLike ? buttons.Liked : null));
        }
        if (_session is null || _buttons == buttons)
            return;
        _buttons = buttons;
        if (!buttons.CanChangeModes)
        {
            SessionButtons.Clear(_session);
            return;
        }
        SessionButtons.Show(_session, buttons.CanLike, buttons.Liked, buttons.Liked ? CarTexts.Unlike : CarTexts.Like,
            buttons.Shuffle, buttons.Shuffle ? CarTexts.ShuffleOff : CarTexts.ShuffleOn,
            (int)buttons.Repeat, state.Queue.NextRepeat() switch
            {
                RepeatMode.All => CarTexts.RepeatAll,
                RepeatMode.One => CarTexts.RepeatOne,
                _ => CarTexts.RepeatOff,
            });
    }

    private void OnFavorites(object? sender, EventArgs args)
    {
        if (!_heart.IsKnown)
            _ = LoadFavoritesAsync();
        Post(() =>
        {
            // A ♥ takes «Меньше такого» back.
            _engine.OnDislikesChanged();
            ShowButtons(Shown);
        });
        OnTreeChanged();
    }

    private void OnContinue(object? sender, IReadOnlyList<ContinueItem> items) => OnTreeChanged();

    // A scan or a download changes the library many times a second: the car hears of it at most once a second.
    // The delayed step is one object for the life of the service: a new one that waits in the queue of the looper is known only to Java,
    // and every collection of the .NET heap that meets it starts a collection of the Java heap, which the screen waits for.
    private void OnTreeChanged() => Post(() =>
    {
        if (_treeRefreshScheduled)
            return;
        _treeRefreshScheduled = true;
        _handler.PostDelayed(_treeRefresh, 1000);
    });

    private void RefreshTree()
    {
        _treeRefreshScheduled = false;
        if (_destroyed)
            return;
        // Only a browser that has the list open hears of it. The number of items is not known without reading the list.
        foreach (var list in _callback.OpenLists)
            _session?.NotifyChildrenChanged(list, int.MaxValue, null);
    }

    internal Task InsertMediaItemsAsync(IReadOnlyList<long> tracks, bool next) =>
        WithSnapshot(() =>
        {
            _engine.Insert(tracks, next);
            return true;
        });

    internal Task<MediaSession.MediaItemsWithStartPosition> SetMediaItemsAsync(long[] tracks, int index, long positionMs) =>
        WithSnapshot(() =>
        {
            _fader.Drop();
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
        var snapshot = await EnsureSnapshotAsync().ConfigureAwait(false);
        var episode = _restored ? null : await _podcasts.SessionAsync().ConfigureAwait(false);
        await _consents.Podcasts.Ready.ConfigureAwait(false);
        var radio = _restored || _radioSession is null ? default : await _radioSession.ConfigureAwait(false);
        return await OnMain(() =>
        {
            if (!_restored)
            {
                _restored = true;
                _engine.Restore(snapshot, installWindow);
                // A process that ended while a station played: the station comes back paused, its stream is not opened by itself.
                if (episode is not null && (MayStream(episode) || episode.Downloaded))
                    _engine.StartEpisode(episode, restore: true);
                else if (radio.Station is { } station)
                    _engine.RestoreRadio(station, radio.Favorites);
            }
            else if (installWindow && Lead.MediaItemCount == 0 && !_engine.Window.Items.IsEmpty)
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
        foreach (var forwarding in _forwarding)
        {
            forwarding.UpdateModes(state.IsQueueActive, state.Queue.Shuffle, (int)state.Queue.Repeat,
                state.Episode is not null || state.Radio is { CanSkip: true });
        }
        if (_remote.Chosen is null)
            ShowButtons(state);
        _stream.Publish(sender, state);
        ScheduleTick();
        SchedulePauseTimeout();
#if DEBUG
        if (_debugState is not { } previous || previous.IsPlaying != state.IsPlaying ||
            previous.Queue.Current != state.Queue.Current || previous.Queue.Repeat != state.Queue.Repeat ||
            previous.Queue.Shuffle != state.Queue.Shuffle || previous.Sleep.Choice != state.Sleep.Choice)
        {
            _log.LogDebug("PM_STATE playing={Playing} track={Track} position={Position} repeat={Repeat} shuffle={Shuffle} timer={Timer} native={Native} count={Count} wants={Wants} suppression={Suppression}",
                state.IsPlaying, state.Queue.Current?.TrackId, state.PositionMs, state.Queue.Repeat, state.Queue.Shuffle, state.Sleep.Choice,
                Lead.PlaybackState, Lead.MediaItemCount, Lead.PlayWhenReady, Lead.PlaybackSuppressionReason);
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

    private void OnSoundChanged(IReadOnlyList<long> tracks) => OnAnalysisChanged(tracks, true);

    // A network track was measured: the entries after the playing one take its gain.
    private void OnNetworkLoudness(IReadOnlyList<long> tracks) => OnAnalysisChanged(tracks, true);

    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements)
    {
        if (measurements) Post(() => { if (_restored) _ = RefreshMeasurementsAsync(tracks, _measurementLifetime.Token); });
    }

    private async Task RefreshMeasurementsAsync(IReadOnlyList<long> tracks, CancellationToken token)
    {
        try { await _engine.OnMeasurementsChangedAsync(tracks, token); }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "Could not refresh measured playback gains.");
        }
    }

    private void OnLibraryChange(object? sender, LibraryChange change) => Post(() =>
    {
        OnTreeChanged();
        if (_restored)
        {
            _adapter.InvalidateArtwork();
            _engine.OnLibraryChange(change);
        }
    });

    private void OnAccessChange(object? sender, EventArgs args) => Post(CheckAccess);

    private void CheckAccess()
    {
        var available = _access.HasCollectionAccess && _access.IsMounted;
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
        ScheduleCrossfade(_adapter.Crossfader.Step());
        ScheduleTick();
        SchedulePauseTimeout();
    }

    private void SchedulePauseTimeout(bool forceReschedule = false)
    {
        if (_destroyed)
            return;

        if (!_journal.IsOpenEventPaused)
        {
            if (_pauseTimeoutScheduled)
            {
                _handler.RemoveCallbacks(_pauseTimeout);
                _pauseTimeoutScheduled = false;
            }
            return;
        }

        if (_pauseTimeoutScheduled && !forceReschedule)
            return;

        if (_pauseTimeoutScheduled)
            _handler.RemoveCallbacks(_pauseTimeout);

        _pauseTimeoutScheduled = true;
        var delayMs = (long)Math.Max(100, _journal.Tuning.LongPauseThreshold.TotalMilliseconds + 50);
        _handler.PostDelayed(_pauseTimeout, delayMs);
    }

    private void CheckPauseTimeout()
    {
        _pauseTimeoutScheduled = false;
        if (_destroyed)
            return;

        _journal.CheckPauseTimeout();
        SchedulePauseTimeout();
    }

    private async Task<(RadioStation? Station, IReadOnlyList<RadioStation> Favorites)> ReadRadioSessionAsync()
    {
        try
        {
            await _consents.InternetRadio.Ready.ConfigureAwait(false);
            if (!_consents.InternetRadio.Enabled || await _radioStations.SessionAsync().ConfigureAwait(false) is not { } station)
                return (null, []);
            return (station, await _radioStations.FavoritesAsync().ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning("Could not read the station of the player ({ErrorType}).", exception.GetType().Name);
            return (null, []);
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) =>
        Post(() => _engine.OnNetworkChanged(_network.IsConnected, _network.IsUnmetered));

    // The network, «Новое из сети» or the switch of the source: the queue leaves out the tracks that cannot play, and the car its rows.
    private void OnNetworkTracks()
    {
        Post(() => _engine.OnNetworkTracksChanged());
        OnTreeChanged();
    }

    private void OnNetworkTrackUnavailable(string id) => Post(() => _engine.OnNetworkTrackUnavailable(id));

    private void OnNetworkTrackAdopted(long from, long to)
    {
        Post(() => _engine.OnNetworkTrackAdopted(from, to));
        OnTreeChanged();
    }

    // «Никогда» about a network track holds for the queue of a mix too.
    private void OnReactions()
    {
        Post(() => _engine.OnTracksAnswered());
        OnTreeChanged();
    }

    private async void OnEpisodeDownloads()
    {
        try
        {
            var paths = await _podcasts.DownloadPathsAsync().ConfigureAwait(false);
            Post(() => _engine.DownloadsChanged(paths));
        }
        catch (Exception ex) { _log.LogWarning("Cannot refresh podcast files ({Type}).", ex.GetType().Name); }
    }

    private bool MayStream(Episode episode) => (episode.Video is null ? _consents.Podcasts : _consents.VideoPodcasts).Enabled;

    // YouTube switched off: a video that plays from the network stops, the episodes of the feeds go on.
    private void OnVideoConsent(object? sender, EventArgs args)
    {
        if (!_consents.VideoPodcasts.Enabled)
            Post(() => _engine.RevokePodcasts(videosOnly: true));
    }

    private void OnPodcastRemoved(long show) => Post(() => _engine.PodcastRemoved(show));

    private void OnProgressTaken(PocketMusic.Core.Podcasts.Episode episode) => Post(() => _engine.EpisodeMoved(episode));

    private void OnPodcastConsent(object? sender, EventArgs args)
    {
        if (!_consents.Podcasts.Enabled)
            Post(() => _engine.RevokePodcasts());
    }

    // «Интернет-радио» switched off: the station stops at once, without the soft fade of a pause (its guard already refuses the next request).
    private void OnRadioConsent(object? sender, EventArgs e)
    {
        if (!_consents.InternetRadio.Enabled)
            Post(() =>
            {
                if (!_engine.IsRadio)
                    return;
                _fader.Drop();
                _engine.EndRadio();
            });
    }

    private void OnRadioStations() => _ = RefreshRadioFavoritesAsync();

    // «Следующий» and «предыдущий» step through the favourites as they are now; a newer read wins.
    private async Task RefreshRadioFavoritesAsync()
    {
        var turn = Interlocked.Increment(ref _radioFavoritesTurn);
        try
        {
            var favorites = await _radioStations.FavoritesAsync().ConfigureAwait(false);
            Post(() =>
            {
                if (turn == Volatile.Read(ref _radioFavoritesTurn))
                    _engine.SetRadioFavorites(favorites);
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning("Could not read the favourite stations ({ErrorType}).", exception.GetType().Name);
        }
    }

    private Task<PlaybackSnapshot> EnsureSnapshotAsync()
    {
        lock (_snapshotLock)
        {
            if (_snapshot is { IsFaulted: false, IsCanceled: false })
            {
                return _snapshot;
            }

            return _snapshot = RecoverAndReadSnapshotAsync();
        }
    }

    private async Task<PlaybackSnapshot> RecoverAndReadSnapshotAsync()
    {
        try
        {
            if (!_access.AwaitingUpgradeGrant) await _journal.RecoverAsync().ConfigureAwait(false);
            // A process that ended during a preview left the queue from before it in the saved state (nothing is written while a
            // preview plays): the queue is restored paused and the marker is deleted.
            if (_previewMarker is not null)
                await _previewMarker.ClearAsync().ConfigureAwait(false);
            return await _store.ReadAsync().ConfigureAwait(false);
        }
        catch
        {
            lock (_snapshotLock)
            {
                if (_snapshot is { IsCompleted: true } && !_snapshot.IsCompletedSuccessfully)
                {
                    _snapshot = null;
                }
            }

            throw;
        }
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

    /// <summary>
    /// The placeholder picture of an album for the MediaSession once its file is prepared; the note picture until then or when it
    /// could not be prepared. Never writes on the main looper.
    /// </summary>
    private global::Android.Net.Uri PlaceholderUri(PlaceholderArt art) =>
        _placeholderUris.TryGetValue(art, out var uri) ? uri : _notePlaceholder;

    /// <summary>
    /// Copies the cover placeholders into the cache off the main looper and makes them available to queued tracks.
    /// They are rewritten on process start to recover from an interrupted write.
    /// </summary>
    private void PreparePlaceholders(string cache, IPublishFileSystem files)
    {
        try
        {
            files.Delete(System.IO.Path.Combine(cache, "placeholder-artist.webp"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(exception, "The obsolete media session artist placeholder could not be removed.");
        }

        foreach (var art in ArtworkPlaceholders.Covers)
        {
            try
            {
                var path = System.IO.Path.Combine(cache, "placeholder-" + ArtworkPlaceholders.FileName(art));
                using (var source = PlaceholderImages.Open(art))
                using (var target = File.Create(path))
                    source.CopyTo(target);
                _placeholderUris[art] = global::Android.Net.Uri.FromFile(new Java.IO.File(path))!;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.LogWarning(exception, "Placeholder artwork {Art} could not be prepared for the media session.", art);
            }
        }

        Post(() => _engine.OnArtworkReady());
    }

    // A cover whose thumbnail was still rendering when the items were built: the lock screen gets it now, not at the next track.
    private void OnThumbnailRendered(string artworkHash) => Post(() =>
    {
        if (!_restored)
            return;
        _adapter.InvalidateArtwork();
        _engine.OnArtworkReady(artworkHash);
        if (_remote.Chosen is not null && _remoteSession.Track?.ArtworkHash == artworkHash)
            _remoteSession.Refresh();
    });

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

    private sealed class QueueCommands(PlaybackService service) : Java.Lang.Object, QueueForwardingPlayer.IQueueCommands
    {
        // Phone round 2, issue 5. Lower these transport diagnostics to Debug once the unexpected resume is traced.
        public void Play()
        {
            service._log.LogInformation("Media session received a play command");
            service.Fade(SoftFadeKind.Resume, engine => engine.Play());
        }

        public void Pause()
        {
            service._log.LogInformation("Media session received a pause command");
            service.Fade(SoftFadeKind.Pause, engine => engine.Pause());
        }

        public void Stop()
        {
            service._log.LogInformation("Media session received a stop command");
            service.Transport(engine =>
            {
                service._fader.Drop();
                engine.Stop();
            });
        }

        public void Next() => service.Fade(SoftFadeKind.Skip, engine => engine.Next());
        public void Previous() => service.Fade(SoftFadeKind.Skip, engine => engine.Previous());
        public void Seek(long positionMs) => service.Fade(SoftFadeKind.Seek, engine => engine.SeekTo(Math.Max(0, positionMs)));
        public void SetShuffle(bool enabled) => service.Transport(engine => engine.SetShuffle(enabled));
        public void SetRepeat(int repeat) => service.Transport(engine => engine.SetRepeat((RepeatMode)repeat));
    }

    // Each player has an observer. Only the events of the lead reach the queue; the other player reports whether the next track is
    // prepared or failed, and when the track that fades out has ended.
    private sealed class PlayerObserver(PlaybackService service, int index) : Java.Lang.Object, PlaybackObserver.IHost
    {
        private PauseReason? _pendingPauseReason;
        private long? _lastOutgoingPositionMs;

        private bool Leads => service._decks.Deck.IsLead(index);

        private void Side(Action<CrossfadeDeck> update)
        {
            update(service._decks.Deck);
            service.Post(() => service.ScheduleCrossfade(TimeSpan.Zero));
        }

        public void MediaTransition(long repeatedEntryId, int reason)
        {
            if (!Leads)
                return;
            var outgoingPos = _lastOutgoingPositionMs;
            _lastOutgoingPositionMs = null;
            var mediaReason = Enum.IsDefined(typeof(MediaTransitionReason), reason)
                ? (MediaTransitionReason)reason
                : MediaTransitionReason.Auto;
            service.Post(() =>
            {
                service._adapter.InvalidateLyricsOffset();
                service._engine.OnMediaTransition(repeatedEntryId > 0 ? repeatedEntryId : null, mediaReason, outgoingPos);
                service.SchedulePauseTimeout();
            });
        }

        public void PositionDiscontinuity(long fromEntryId, long fromPositionMs, long toEntryId, long toPositionMs, int reason)
        {
            if (!Leads)
                return;
            if (reason == DiscontinuityReasonAutoTransition)
            {
                _lastOutgoingPositionMs = fromPositionMs;
                service.Post(() => service._engine.OnPositionDiscontinuity(
                    fromEntryId > 0 ? fromEntryId : null,
                    fromPositionMs,
                    toEntryId > 0 ? toEntryId : null,
                    toPositionMs,
                    DiscontinuityKind.Transition));
            }
            else if (reason is DiscontinuityReasonSeek or DiscontinuityReasonSeekAdjustment && fromEntryId > 0 && fromEntryId == toEntryId)
            {
                service.Post(() => service._engine.OnPositionDiscontinuity(
                    fromEntryId,
                    fromPositionMs,
                    toEntryId,
                    toPositionMs,
                    DiscontinuityKind.Seek));
            }
        }

        public void PlayWhenReadyChanged(bool playWhenReady, int reason)
        {
            if (!Leads)
                return;
            // Phone round 2, issue 5. Lower to Debug with the media session command diagnostics.
            service._log.LogInformation("Media3 play request changed to {Play} (reason {Reason})", playWhenReady, reason);
            _pendingPauseReason = playWhenReady
                ? null
                : reason switch
                {
                    PlayWhenReadyChangeReasonAudioFocusLoss or PlayWhenReadyChangeReasonSuppressedTooLong => PauseReason.FocusLoss,
                    PlayWhenReadyChangeReasonAudioBecomingNoisy => PauseReason.Noisy,
                    PlayWhenReadyChangeReasonEndOfMediaItem => PauseReason.SleepTimer,
                    _ => PauseReason.User,
                };
        }

        public void PlayerEnded()
        {
            if (Leads)
                OnLeadEnded();
            else
                Side(deck => deck.OnState(index));
        }

        private void OnLeadEnded() => service.Post(() =>
        {
            if (service.Lead.PlaybackState == StateEnded)
                service._engine.OnEnded();
            service.SchedulePauseTimeout();
        });

        public void PausedAtEnd()
        {
            if (!Leads)
                return;
            var entry = CurrentEntryId();
            service.Post(() =>
            {
                if (!service.Lead.PlayWhenReady && CurrentEntryId() == entry)
                    service._engine.OnPauseAtEnd();
            });
        }

        public void PlayerEvents(bool stateChanged, bool interrupted, bool volumeOnly, bool playingChanged)
        {
            if (!Leads)
            {
                if (stateChanged)
                    Side(deck => deck.OnState(index));
                return;
            }

            // A pause or a transient loss of focus silences the track that fades out at once, before the queue hears of it.
            if (interrupted)
                Side(deck => deck.OnState(index));
            // The steps of a fade (10 ms) and of a crossfade change only the volume: nothing of the queue to observe.
            if (volumeOnly)
            {
#if DEBUG
                service.Post(() => service._log.LogDebug("Playback volume {Volume:F4}", service.Lead.Volume));
#endif
                return;
            }

            var reason = _pendingPauseReason;
            _pendingPauseReason = null;
            service.Post(() =>
            {
                service._engine.ObservePlayer(
                    service.Lead.PlaybackSuppressionReason == PlaybackSuppressionReasonTransientAudioFocusLoss,
                    reason);
                service.ScheduleTick();
                service.SchedulePauseTimeout();
#if DEBUG
                if (stateChanged)
                    service._log.LogDebug("PM_NATIVE state={State} position={Position} count={Count} wants={Wants} suppression={Suppression}",
                        service.Lead.PlaybackState, service.Lead.CurrentPosition, service.Lead.MediaItemCount,
                        service.Lead.PlayWhenReady, service.Lead.PlaybackSuppressionReason);
                if (playingChanged)
                    service._log.LogDebug("Playback IsPlaying {IsPlaying}", service.Lead.IsPlaying);
#endif
            });
        }

        public void PlayerFailed(PlaybackException? error)
        {
            if (error is null)
                return;
            if (!Leads)
            {
                // The next track could not be prepared, or the one that fades out failed: no crossfade, the lead plays on.
                service._log.LogWarning("Media3 error {Code} on the second player during a crossfade", error.ErrorCode);
                Side(deck => deck.OnSideError(index));
                return;
            }

            var issue = error.ErrorCode is PlaybackException.ErrorCodeIoFileNotFound or PlaybackException.ErrorCodeIoNoPermission
                ? PlaybackIssue.FileMissing : PlaybackIssue.DecodeFailed;
            var previewIssue = error.Cause switch
            {
                PlaybackSources.PreviewHttpException bandcamp => PreviewStreamPolicy.BandcampHttpFailure(bandcamp.Status),
                _ when error.ErrorCode == PlaybackException.ErrorCodeIoBadHttpStatus => PlaybackIssue.StreamExpired,
                _ => issue,
            };
            var radioIssue = RadioIssue(error, issue);
            var id = EntryForError(error);
            var play = service.Lead.PlayWhenReady;
            service._log.LogWarning("Media3 playback error {Code}, entry {Entry}", error.ErrorCode, id);
            service.Post(() =>
            {
                // The address of a preview stream that expired answers with a bad HTTP status (403): it may be resolved once more.
                if (error.Equals(service.Lead.PlayerError))
                    service._engine.OnPlayerError(service._engine.IsRadio || service._engine.State.Episode is not null
                        ? radioIssue : service._engine.IsPreviewing ? previewIssue : issue, id, play);
            });
        }

        // A station: a 4xx answer or a refused address is the station refusing (no reconnection), a lost network waits for it.
        private PlaybackIssue RadioIssue(PlaybackException error, PlaybackIssue issue)
        {
            if (error.Cause is HttpDataSourceInvalidResponseCodeException { ResponseCode: >= 400 and < 500 }
                || error.ErrorCode == PlaybackException.ErrorCodeIoNoPermission)
                return PlaybackIssue.StationRefused;
            if (!service._network.IsConnected && error.ErrorCode is PlaybackException.ErrorCodeIoNetworkConnectionFailed
                or PlaybackException.ErrorCodeIoNetworkConnectionTimeout)
                return PlaybackIssue.NetworkLost;
            return issue == PlaybackIssue.FileMissing ? PlaybackIssue.DecodeFailed : issue;
        }

        public void RadioTitle(byte[]? block, long generation)
        {
            if (block is null || generation < 0)
                return;
            service.Post(() =>
            {
                if (service._engine.State.Radio is { } radio)
                    service._engine.OnRadioTitle(IcyTitle.FromBlock(block, radio.Station.Name), generation);
            });
        }

        private long? EntryForError(PlaybackException error)
        {
            var player = service.Lead;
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
            => service.Lead.CurrentMediaItem?.MediaMetadata?.Extras?.GetLong(ReplayGainAudioProcessor.Entry);

        public void AudioStarted(long startTimeMs)
        {
            if (!Leads)
                return;
            var elapsed = SystemClock.ElapsedRealtime() -
                (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startTimeMs);
            service._log.LogInformation("PM_PERF audio_position_advancing {ElapsedMs}", elapsed);
            service.Post(() => service._engine.OnAudioPlayout());
        }
    }
}
