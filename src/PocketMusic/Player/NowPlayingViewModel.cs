using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Player;

/// <summary>
/// The sheets and pages «Сейчас играет» opens.
/// </summary>
public enum NowPlayingLayer
{
    /// <summary>
    /// The queue sheet.
    /// </summary>
    Queue,

    /// <summary>
    /// The sleep timer sheet.
    /// </summary>
    Timer,

    /// <summary>
    /// The sheet «О треке».
    /// </summary>
    About,

    /// <summary>
    /// The menu «⋮».
    /// </summary>
    Menu,

    /// <summary>
    /// The devices that can play, where the app shows them itself.
    /// </summary>
    Output,
}

/// <summary>
/// The page «Сейчас играет»: header with the source, cover, title with ♥, artist, seek bar, transport and the row of round buttons.
/// </summary>
public sealed partial class NowPlayingViewModel : ObservableObject, ITrackDetailsPresenter, IDisposable
{
    /// <summary>
    /// The step of «Перемотать на 10 с».
    /// </summary>
    public const long SeekStepMs = 10_000;

    private readonly INavigator _navigator;
    private readonly ITrackFacts? _facts;
    private readonly IHaptics? _haptics;
    private readonly Core.Analysis.AnalysisStore? _analysis;
    private readonly ITrackSoundSource? _sound;
    private readonly ITrackEnrichment? _enrichment;
    private readonly ITrackMenuPresenter? _menu;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly ILogger<NowPlayingViewModel> _logger;
    private readonly ILyricsFinder? _lyricsFinder;
    private readonly ITrackCredits? _credits;
    private readonly ITrackFileActions? _fileActions;
    private readonly TimeProvider? _clock;
    private long _factsGeneration;
    private long? _boundTrack;
    private PlaybackTrack? _shown;
    private long _lyricsRequest;
    private TimeProvider? _lyricsClock;
    private IShareText? _lyricsShare;
    private readonly InternetRadio.RadioActions? _radio;

    [ObservableProperty]
    private string _formatText = string.Empty;

    /// <summary>
    /// The equalizer of the item «Эквалайзер» of the menu.
    /// </summary>
    internal Settings.EqualizerViewModel? Equalizer { get; }

    [ObservableProperty]
    private bool _hasLyrics;

    [ObservableProperty]
    private IReadOnlyList<TrackArtist> _artists = [];

    [ObservableProperty]
    private bool _isLyricsOpen;

    /// <summary>
    /// Creates «Сейчас играет».
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="favorite">
    /// The ♥ of the current track.
    /// </param>
    /// <param name="navigator">
    /// Opens the artist, the album and the source.
    /// </param>
    /// <param name="queue">
    /// The queue sheet.
    /// </param>
    /// <param name="facts">
    /// The file, the artist, the lyrics.
    /// </param>
    /// <param name="haptics">
    /// Tactile feedback.
    /// </param>
    /// <param name="menu">
    /// The track menu, for «В плейлист...».
    /// </param>
    /// <param name="announcer">
    /// TalkBack announcements.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public NowPlayingViewModel(
        PlaybackSession session,
        FavoriteStateViewModel favorite,
        INavigator navigator,
        QueueSheetViewModel queue,
        ITrackFacts? facts = null,
        IHaptics? haptics = null,
        ITrackMenuPresenter? menu = null,
        IAccessibilityAnnouncer? announcer = null,
        ILogger<NowPlayingViewModel>? logger = null,
        ISourceLinkLauncher? sourceLauncher = null,
        ITrackEnrichment? enrichment = null,
        ILyricsFinder? lyricsFinder = null,
        ITrackCredits? credits = null,
        ITrackFileActions? fileActions = null,
        TimeProvider? clock = null,
        Core.Analysis.AnalysisStore? analysis = null,
        RecommendationActions? recommendations = null,
        Settings.EqualizerViewModel? equalizer = null,
        InternetRadio.RadioActions? radio = null,
        ITrackSoundSource? sound = null,
        NetworkTracks.NetworkTrackActions? network = null,
        Sharing.TrackShareActions? share = null,
        Func<Health.TagEditorViewModel>? tagEditor = null,
        Core.Sync.RemotePlayback? remote = null)
    {
        Remote = remote;
        if (remote is not null)
        {
            remote.Changed += OnRemote;
        }

        _share = share;
        NewTagEditor = tagEditor;
        Network = network;
        _radio = radio;
        _sound = sound;
        Recommendations = recommendations;
        Equalizer = equalizer;
        _lyricsFinder = lyricsFinder;
        _credits = credits;
        _fileActions = fileActions;
        _clock = clock;
        _analysis = analysis;
        SourceLauncher = sourceLauncher;
        _enrichment = enrichment;
        Session = session;
        Favorite = favorite;
        Queue = queue;
        _navigator = navigator;
        _facts = facts;
        _haptics = haptics;
        _menu = menu;
        _announcer = announcer;
        _logger = logger ?? NullLogger<NowPlayingViewModel>.Instance;
        session.PropertyChanged += OnSessionChanged;
        if (_facts is not null)
        {
            _facts.LyricsChanged += OnLyricsChanged;
        }

        if (share is not null)
        {
            share.Changed += BindShare;
        }

        Bind();
        BindAnswers();
        if (recommendations is not null)
        {
            recommendations.Reactions.AnswersChanged += OnReactionsChanged;
        }
    }

    /// <summary>
    /// Raised to close the page («⌄», «назад», a transition to another screen).
    /// </summary>
    public event Action? CloseRequested;

    internal ISourceLinkLauncher? SourceLauncher { get; }

    /// <summary>
    /// Raised to open a sheet or the menu over the page.
    /// </summary>
    public event Action<NowPlayingLayer, long?>? LayerRequested;

    /// <summary>
    /// Raised to show the full title for three seconds.
    /// </summary>
    public event Action? TitleTipRequested;

    /// <summary>
    /// Raised on a double tap on the cover that adds to the favorites (the heart rises over the cover).
    /// </summary>
    public event Action? HeartRequested;

    /// <summary>
    /// Gets what plays.
    /// </summary>
    public PlaybackSession Session { get; }

    /// <summary>
    /// Gets the ♥ of the current track.
    /// </summary>
    public FavoriteStateViewModel Favorite { get; }

    /// <summary>
    /// Gets the queue sheet.
    /// </summary>
    public QueueSheetViewModel Queue { get; }

    /// <summary>
    /// Gets or sets the lyrics page while it is open.
    /// </summary>
    public LyricsViewModel? Lyrics { get; set; }

    /// <summary>
    /// Gets «Играет из альбома "..."».
    /// </summary>
    public string PlayingFrom => ShellTexts.PlayingFrom(Session.Queue.Source, Session.Mixes);

    /// <summary>
    /// Gets the screen of the source, if the app has one.
    /// </summary>
    public NavRef? SourceTarget => Source(Session.Queue.Source) is { } target && _navigator.CanOpen(target) ? target : null;

    /// <summary>
    /// Gets whether «К альбому» can open.
    /// </summary>
    public bool CanOpenAlbum => !IsRadio && Session.State.Episode is null && Session.Current?.ReleaseId is { } id && _navigator.CanOpen(new AlbumRef(id));

    /// <summary>
    /// Gets whether «К исполнителю» can open.
    /// </summary>
    public bool CanOpenArtist => NetworkTrack is not null ? Network is not null : !IsRadio && Session.State.Episode is null && Artists is [var first, ..] && _navigator.CanOpen(new ArtistRef(first.Id));

    /// <summary>
    /// Gets whether «В плейлист...» can open.
    /// </summary>
    public bool CanAddToPlaylist => NetworkTrack is null && !IsRadio && Session.State.Episode is null && _menu is not null;

    /// <summary>
    /// Gets the track whose title the owner may change: the current one, when it is a track of the collection and nothing else plays instead of it.
    /// </summary>
    internal long? RenamedTrack => !IsRadio && Session is { IsPreview: false, IsPreviewPending: false, State.Episode: null, Current.TrackId: > 0 and var id } ? id : null;

    /// <summary>
    /// Makes the editor that saves the new title.
    /// </summary>
    internal Func<Health.TagEditorViewModel>? NewTagEditor { get; }

    /// <summary>
    /// The actions of the tracks outside the collection.
    /// </summary>
    internal NetworkTracks.NetworkTrackActions? Network { get; }

    /// <summary>
    /// Gets the negative number of the current track when it is outside the collection and plays by a stream.
    /// </summary>
    public long? NetworkTrack => !Session.IsRadio && !Session.IsPreview && !Session.IsPreviewPending && Session.State.Episode is null && Session.Queue.Current is { IsNetwork: true } current ? current.TrackId : null;

    /// <summary>
    /// <see langword="true"/> while a station plays: «В эфире» replaces the seek bar, the controls of a queue are hidden.
    /// </summary>
    public bool IsRadio => Session.IsRadio;

    /// <summary>
    /// Gets the action the state of the station offers: «Повторить», «Изменить», or <see langword="null"/>.
    /// </summary>
    public string? RadioAction => Session.Radio is { } radio ? RadioTexts.Action(radio.Status) : null;

    /// <summary>
    /// Gets whether «В желаемое» can take the song on air.
    /// </summary>
    public bool CanAddRadioSong => _radio is not null && Session.Radio is { Status: RadioStatus.OnAir, NowPlaying: not null };

    /// <summary>
    /// «Повторить» opens the station again; «Изменить» opens «Внешние сервисы» with «Радио только по Wi-Fi».
    /// </summary>
    public void RunRadioAction()
    {
        switch (Session.Radio?.Status)
        {
            case RadioStatus.Unavailable:
                _ = Session.Playback.Play();
                break;
            case RadioStatus.WifiOnly:
                Close();
                _navigator.Open(new Settings.SettingsExternalServicesRef());
                break;
        }
    }

    /// <summary>
    /// «В желаемое»: the song on air goes into «Желаемое» with «из радио».
    /// </summary>
    public void AddRadioSong()
    {
        if (_radio is not null && Session.Radio?.NowPlaying is { } song)
        {
            _haptics?.Perform(Haptic.Confirm);
            _ = _radio.AddSongAsync(song);
        }
    }

    /// <summary>
    /// Gets whether shuffle is on.
    /// </summary>
    public bool Shuffle => Session.Queue.Shuffle;

    /// <summary>
    /// Gets the repeat mode.
    /// </summary>
    public Core.Playback.RepeatMode Repeat => Session.Queue.Repeat;

    /// <summary>
    /// Gets the caption of the timer button: «Таймер», «28 мин» or «Трек».
    /// </summary>
    public string TimerText => Session.State.Episode is not null && Session.State.Sleep.Choice == SleepChoice.EndOfTrack
        ? Strings.Player_TimerEndOfEpisode : PlaybackTexts.Timer(Session.State.Sleep);

    /// <summary>
    /// Gets whether the sleep timer runs.
    /// </summary>
    public bool IsTimerActive => Session.State.Sleep.Choice != SleepChoice.Off;

    /// <summary>
    /// Gets the icon of the output button.
    /// </summary>
    public string OutputGlyph => Session.State.Remote is not null ? Remote?.Chosen is { IsComputer: false } ? Icons.Smartphone : Icons.Computer : Session.State.Output.Kind switch
    {
        OutputKind.Car or OutputKind.Bluetooth => Icons.Bluetooth,
        OutputKind.Wired => Icons.Headphones,
        OutputKind.Speaker => Icons.VolumeUp,
        _ => Icons.Speaker,
    };

    /// <summary>
    /// Gets the name TalkBack reads for the output button.
    /// </summary>
    public string OutputName => ShellTexts.OutputName(Session.State.Output);

    /// <summary>
    /// Gets the caption of the output button: the name of the computer while one plays.
    /// </summary>
    public string OutputText => Remote?.Asked is not null ? Strings.Player_OutputConnecting
        : Session.State.Remote is not { } remote ? ShellTexts.Output : remote.IsReachable ? remote.Device : Strings.Player_OutputLost;

    /// <summary>
    /// Gets the remote control of the paired computers; <see langword="null"/> where there is none.
    /// </summary>
    internal Core.Sync.RemotePlayback? Remote { get; }

    /// <summary>
    /// Gets the colour of the album without a cover.
    /// </summary>
    public Rgb AlbumColor => ArtworkScrim.AlbumColor(Session.Current?.Album ?? Session.Current?.Title ?? string.Empty);

    /// <summary>
    /// Closes the page.
    /// </summary>
    public void Close()
    {
        CloseRequested?.Invoke();
    }

    /// <summary>
    /// Plays or pauses.
    /// </summary>
    public void PlayPause() => _ = Session.TogglePlaybackAsync();

    /// <summary>
    /// The button or the swipe «следующий».
    /// </summary>
    public void Next() => _ = Session.SkipAsync(next: true);

    /// <summary>
    /// The button or the swipe «предыдущий».
    /// </summary>
    public void Previous() => _ = Session.SkipAsync(next: false);

    /// <summary>
    /// A swipe over the cover past the threshold.
    /// </summary>
    /// <param name="next">
    /// <see langword="true"/> for a swipe to the left.
    /// </param>
    public void Swiped(bool next)
    {
        if (Session.IsPreviewPending)
        {
            return;
        }

        _haptics?.Perform(Haptic.Confirm);
        _ = Session.SkipAsync(next);
    }

    /// <summary>
    /// A double tap on the cover: adds to the favorites, never removes.
    /// </summary>
    /// <returns>
    /// A task that completes when the favorite is saved.
    /// </returns>
    public Task DoubleTapCoverAsync()
    {
        // A station or a preview that loads is no track of the queue: the one behind it is not touched.
        if (IsRadio || Session.IsPreviewPending || Session.State.Episode is not null)
            return Task.CompletedTask;
        HeartRequested?.Invoke();
        return Favorite.AddFromDoubleTapAsync();
    }

    /// <summary>
    /// Switches shuffle.
    /// </summary>
    public void ToggleShuffle()
    {
        _ = Session.Playback.SetShuffle(!Shuffle);
    }

    /// <summary>
    /// Cycles the repeat mode «выкл > все > один».
    /// </summary>
    public void CycleRepeat()
    {
        _ = Session.Playback.CycleRepeat();
    }

    /// <summary>
    /// Seeks on release of the seek bar.
    /// </summary>
    /// <param name="positionMs">
    /// The position.
    /// </param>
    public void SeekTo(long positionMs)
    {
        _ = Session.Playback.SeekTo(Math.Max(0, positionMs));
    }

    /// <summary>
    /// «Перемотать на 10 с назад» or «вперёд».
    /// </summary>
    /// <param name="forward">
    /// The direction.
    /// </param>
    public void SeekBy(bool forward)
    {
        var position = Session.Playback.PositionMs;
        var target = position + (forward ? SeekStepMs : -SeekStepMs);
        if (Session.DurationMs > 0)
        {
            target = Math.Min(target, Session.DurationMs);
        }

        SeekTo(Math.Max(0, target));
    }

    /// <summary>
    /// A touch on the title: the full title in a tip for three seconds.
    /// </summary>
    public void ShowTitleTip()
    {
        TitleTipRequested?.Invoke();
    }

    /// <summary>
    /// «К исполнителю» and a touch on the artist: the only one of the track, or the first of several.
    /// </summary>
    public void OpenArtist()
    {
        if (NetworkTrack is { } outside)
        {
            Network?.OpenArtist(outside);
            return;
        }

        if (CanOpenArtist)
        {
            OpenArtist(Artists[0]);
        }
    }

    /// <summary>
    /// Opens one of the artists of the track.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    public void OpenArtist(TrackArtist artist) => _navigator.Open(new ArtistRef(artist.Id));

    /// <summary>
    /// «К альбому».
    /// </summary>
    public void OpenAlbum()
    {
        if (!IsRadio && Session.State.Episode is null && Session.Current?.ReleaseId is { } id)
        {
            _navigator.Open(new AlbumRef(id));
        }
    }

    /// <summary>
    /// A touch on «Играет из ...».
    /// </summary>
    public void OpenSource()
    {
        if (SourceTarget is { } target)
        {
            _navigator.Open(target);
        }
    }

    /// <summary>
    /// «В плейлист...»: the track menu of the library screens.
    /// </summary>
    public void AddToPlaylist()
    {
        if (!IsRadio && Session.State.Episode is null && Session.Queue.Current is { } current)
        {
            _menu?.Show(current.TrackId, TrackMenuContext.NowPlaying);
        }
    }

    /// <summary>
    /// Gets what builds the menu of a track of the library.
    /// </summary>
    internal ITrackMenuPresenter? TrackMenu => _menu;

    /// <summary>
    /// Opens a sheet or the menu.
    /// </summary>
    /// <param name="layer">
    /// Which one.
    /// </param>
    public void OpenLayer(NowPlayingLayer layer)
    {
        LayerRequested?.Invoke(layer, Session.Queue.Current?.TrackId);
    }

    /// <summary>
    /// Opens the lyrics page.
    /// </summary>
    /// <param name="clock">
    /// Time source of the follow state.
    /// </param>
    /// <param name="share">
    /// The share sheet.
    /// </param>
    /// <returns>
    /// The page's view model: the lyrics of the current track, or the state that says why it has none («Текста нет» with «Найти
    /// текст», «Инструментальный трек»). <see langword="null"/> when nothing plays or another request came meanwhile.
    /// </returns>
    /// <exception cref="IOException">
    /// The lyrics could not be read.
    /// </exception>
    public async Task<LyricsViewModel?> OpenLyricsAsync(TimeProvider clock, IShareText? share)
    {
        if (_facts is null || Session.Queue.Current is not { } current)
        {
            return null;
        }

        // A later request, «назад» or another track while the file is read make this one stale.
        var request = ++_lyricsRequest;
        var state = await ReadLyricsAsync(current.TrackId);
        if (request != _lyricsRequest || Session.Queue.Current?.TrackId != current.TrackId)
        {
            return null;
        }

        if (state is null) throw new IOException("The lyrics could not be read.");
        _lyricsClock = clock;
        _lyricsShare = share;
        Lyrics?.Dispose();
        Lyrics = NewLyrics(state, clock);
        IsLyricsOpen = true;
        return Lyrics;
    }

    private LyricsViewModel NewLyrics(LyricsState? state, TimeProvider clock) =>
        new(Session, state, clock, _lyricsShare, _announcer, finder: _lyricsFinder, facts: _facts, logger: _logger);

    /// <summary>
    /// «Назад» while the lyrics are open: a selection of lines goes first, then the page.
    /// </summary>
    public void BackFromLyrics()
    {
        if (Lyrics?.HandleBack() != true)
        {
            CloseLyrics();
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the lyrics stand beside the cover as a part of the player, not on a page over it.
    /// </summary>
    internal bool LyricsBeside { get; set; }

    /// <summary>
    /// Gets a value indicating whether «назад» belongs to the lyrics: they are a page of their own, or lines of them are selected.
    /// </summary>
    internal bool LyricsTakeBack => IsLyricsOpen && (!LyricsBeside || Lyrics?.IsSelecting == true);

    /// <summary>
    /// Raised when the open lyrics page moved on to the lyrics of the next track.
    /// </summary>
    public event Action<LyricsViewModel>? LyricsReplaced;

    /// <summary>
    /// Closes the lyrics page, and drops a request still reading the file.
    /// </summary>
    public void CloseLyrics()
    {
        _lyricsRequest++;
        Lyrics?.Dispose();
        Lyrics = null;
        IsLyricsOpen = false;
    }

    /// <summary>
    /// The track changed under the open lyrics page. The page never closes on its own: it turns to the new track at once (its
    /// title and cover, no lines of the old track) and shows its lyrics, or «Текста нет» with «Найти текст», when they are read.
    /// </summary>
    /// <param name="trackId">
    /// The new track; <see langword="null"/> when the queue ended and nothing is left to show lyrics for.
    /// </param>
    private async Task FollowTrackWithLyricsAsync(long? trackId)
    {
        var request = ++_lyricsRequest;
        if (trackId is not { } id || _lyricsClock is null)
        {
            CloseLyrics();
            return;
        }

        Lyrics?.Dispose();
        var page = Lyrics = NewLyrics(null, _lyricsClock);
        LyricsReplaced?.Invoke(page);
        var state = await ReadLyricsAsync(id);
        if (request == _lyricsRequest && IsLyricsOpen && ReferenceEquals(Lyrics, page))
        {
            // Lyrics that could not be read are lyrics that are not there: the page says so and stays.
            page.Show(state ?? LyricsState.Unchecked);
        }
    }

    private async Task<LyricsState?> ReadLyricsAsync(long trackId)
    {
        try
        {
            return await _facts!.GetLyricsStateAsync(trackId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Lyrics of track {Track} could not be read.", trackId);
            return null;
        }
    }

    /// <summary>
    /// «Вывод звука»: the output switcher of the system, where the paired computers are too; a refusal comes back as a snackbar message.
    /// A computer has none for the phones: the app shows its own list there.
    /// </summary>
    public void ShowOutputSwitcher()
    {
        if (HostFeatures.Current.IsPhone || Remote is null)
            _ = Session.Playback.ShowOutputSwitcher();
        else
            OpenLayer(NowPlayingLayer.Output);
    }

    /// <summary>
    /// Opens the page where a phone is paired.
    /// </summary>
    public void OpenPairing() => _navigator.Open(new Sync.DeviceSyncRef());

    private void OnRemote() => UiThread.Run(() =>
    {
        OnPropertyChanged(nameof(OutputGlyph));
        OnPropertyChanged(nameof(OutputName));
        OnPropertyChanged(nameof(OutputText));
    });

    /// <summary>
    /// Sets the sleep timer and closes its sheet.
    /// </summary>
    /// <param name="choice">
    /// The choice; <see cref="SleepChoice.Off"/> is «Выключить таймер».
    /// </param>
    public void SetTimer(SleepChoice choice)
    {
        _ = choice == SleepChoice.Off ? Session.Playback.CancelSleepTimer() : Session.Playback.SetSleepTimer(choice);
    }

    /// <inheritdoc />
    void ITrackDetailsPresenter.Show(long trackId)
    {
        LayerRequested?.Invoke(NowPlayingLayer.About, trackId);
    }

    /// <summary>
    /// Builds the sheet «О треке» for a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The sheet's sections.
    /// </returns>
    public async Task<TrackInfo> LoadTrackInfoAsync(long trackId)
    {
        TrackFileDetails? details = null;
        try
        {
            details = _facts is null ? null : await _facts.GetDetailsAsync(trackId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Details of track {Track} could not be read.", trackId);
        }

        var loudness = Session.Queue.Current?.TrackId == trackId ? Session.State.Loudness : (LoudnessInfo?)null;
        MusicBrainzRowModel? row = null;
        try
        {
            if (_enrichment is not null && await _enrichment.GetStatusAsync(trackId) is { } status)
            {
                row = new MusicBrainzRowModel(trackId, status, _enrichment);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The MusicBrainz state of track {Track} could not be read.", trackId);
        }

        TrackSoundSection? sound = null;
        try
        {
            sound = _sound is null || details is null ? null : await _sound.GetAsync(trackId, details.AnalysisState);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The sound of track {Track} could not be read.", trackId);
        }

        // The credits and the playlists are read from the phone; the network is asked only by «Загрузить кредиты».
        CreditsSectionModel? credits = null;
        IReadOnlyList<TrackPlaylist>? playlists = null;
        try
        {
            if (_credits is not null)
            {
                credits = new CreditsSectionModel(trackId, await _credits.GetAsync(trackId), _credits, Clock: _clock);
            }

            playlists = _facts is null ? null : await _facts.GetPlaylistsAsync(trackId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The credits or the playlists of track {Track} could not be read.", trackId);
        }

        return TrackInfo.Build(details, loudness, Session.State.LoudnessMode) with
        {
            TrackId = trackId,
            MusicBrainz = row,
            Credits = credits,
            Playlists = playlists,
            Sound = sound,
            CheckAgain = details is not null && (details.AnalysisState is Core.Analysis.AnalysisState.Failed or Core.Analysis.AnalysisState.Unsupported || sound?.CanRetry == true) && _analysis != null ? () => _analysis.CheckAgainAsync(details.FileId) : null,
            Recognize = details is { CanRecognize: true } && _analysis != null ? () => _analysis.RecognizeAsync(details.FileId) : null,
        };
    }

    /// <summary>
    /// Gets what the sheet «О треке» can do: open a playlist or an artist in the stack of the current tab (the navigation closes
    /// «Сейчас играет»), «В плейлист...», and the file actions when something provides them.
    /// </summary>
    public TrackSheetActions SheetActions => new(
        target => _navigator.Open(target),
        _menu is null ? null : trackId => _menu.Show(trackId, TrackMenuContext.NowPlaying),
        _fileActions);

    /// <inheritdoc />
    public void Dispose()
    {
        Session.PropertyChanged -= OnSessionChanged;
        if (Remote is not null)
        {
            Remote.Changed -= OnRemote;
        }

        if (_share is not null)
        {
            _share.Changed -= BindShare;
        }

        if (Recommendations is not null)
        {
            Recommendations.Reactions.AnswersChanged -= OnReactionsChanged;
        }

        if (_facts is not null)
        {
            _facts.LyricsChanged -= OnLyricsChanged;
        }

        Lyrics?.Dispose();
    }

    private static NavRef? Source(QueueSource? source)
    {
        if (source is null)
        {
            return null;
        }

        if (Core.Recommendations.Editions.EditionCatalog.IssueOf(source) is { } issue)
            return new Editions.EditionRef(source.Type, IssueId: issue);

        long.TryParse(source.Id, out var id);
        return source.Type switch
        {
            PlaybackSurfaces.Album when id > 0 => new AlbumRef(id),
            PlaybackSurfaces.Playlist when id > 0 => new PlaylistRef(id),
            PlaybackSurfaces.Artist when id > 0 => new ArtistRef(id),
            PlaybackSurfaces.Folder when !string.IsNullOrEmpty(source.Id) => new FolderRef(source.Id),
            PlaybackSurfaces.Favorites => new FavoritesRef(),
            _ when id > 0 && Core.Recommendations.Editions.EditionCatalog.Find(source.Type) is { } list => new Editions.EditionRef(list.Generator, PlaylistId: id),
            _ => null,
        };
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlaybackSession.State):
                OnPropertyChanged(nameof(IsRadio));
                OnPropertyChanged(nameof(RadioAction));
                OnPropertyChanged(nameof(CanAddRadioSong));
                OnPropertyChanged(nameof(PlayingFrom));
                OnPropertyChanged(nameof(SourceTarget));
                OnPropertyChanged(nameof(Shuffle));
                OnPropertyChanged(nameof(Repeat));
                OnPropertyChanged(nameof(TimerText));
                OnPropertyChanged(nameof(IsTimerActive));
                OnPropertyChanged(nameof(OutputGlyph));
                OnPropertyChanged(nameof(OutputName));
                OnPropertyChanged(nameof(OutputText));
                BindAnswers();
                if (Session.Queue.Current?.TrackId != Favorite.TrackId)
                {
                    Bind();
                    if (IsLyricsOpen && Lyrics?.TrackId != Session.Queue.Current?.TrackId)
                    {
                        _ = FollowTrackWithLyricsAsync(Session.Queue.Current?.TrackId);
                    }
                }

                break;
            case nameof(PlaybackSession.Current):
                OnPropertyChanged(nameof(CanOpenAlbum));
                OnPropertyChanged(nameof(AlbumColor));
                // The same track under another artist: the pages of its artists are other ones too.
                var (shown, current) = (_shown, Session.Current);
                _shown = current;
                if (shown is not null && current is not null && shown.TrackId == current.TrackId && shown.Artist != current.Artist)
                {
                    Bind();
                }

                break;
            case nameof(PlaybackSession.Mixes):
                OnPropertyChanged(nameof(PlayingFrom));
                break;
        }
    }

    private void OnLyricsChanged(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(Bind);
    }

    private void Bind()
    {
        var trackId = Session.Queue.Current?.TrackId;
        Favorite.BindTrack(trackId);
        BindShare();
        var generation = Interlocked.Increment(ref _factsGeneration);
        if (trackId != _boundTrack)
        {
            // The format, the button «Текст» and the link of the artist belong to the track: those of the previous one go at once, not when
            // the new facts arrive.
            _boundTrack = trackId;
            FormatText = string.Empty;
            HasLyrics = false;
            Artists = [];
            OnPropertyChanged(nameof(CanOpenArtist));
        }

        if (trackId is not { } id || _facts is null)
        {
            FormatText = string.Empty;
            HasLyrics = false;
            Artists = [];
            return;
        }

        _ = LoadFactsAsync(id, generation);
    }

    private async Task LoadFactsAsync(long trackId, long generation)
    {
        try
        {
            var details = await _facts!.GetDetailsAsync(trackId).ConfigureAwait(false);
            var lyrics = await _facts.GetLyricsAsync(trackId).ConfigureAwait(false);
            var artists = await _facts.GetArtistsAsync(trackId).ConfigureAwait(false);
            UiThread.Run(() =>
            {
                if (Interlocked.Read(ref _factsGeneration) != generation)
                {
                    return;
                }

                FormatText = details is null ? string.Empty : FormatLabel.Of(details.Codec, details.BitrateKbps);
                HasLyrics = lyrics is { Exists: true };
                Artists = artists;
                OnPropertyChanged(nameof(CanOpenArtist));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Facts of track {Track} could not be read.", trackId);
        }
    }
}
