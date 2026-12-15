using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// What plays now, for the mini player, «Сейчас играет» and the queue: the playback state, the current track's facts and cover,
/// and the position polled four times a second while something plays.
/// </summary>
public sealed partial class PlaybackSession : ObservableObject, IDisposable
{
    /// <summary>
    /// How often the position is read while playing.
    /// </summary>
    public static readonly TimeSpan PositionInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a replaced cover stays alive: longer than the 400 ms crossfade of the background.
    /// </summary>
    public static readonly TimeSpan CoverReleaseDelay = TimeSpan.FromSeconds(1);

    private readonly ITrackInfoSource _tracks;
    private readonly TimeProvider _clock;
    private readonly LibraryEvents? _events;
    private readonly ILogger<PlaybackSession>? _logger;
    private readonly Dictionary<long, PlaybackTrack> _known = [];
    private readonly Dictionary<long, long> _changedAt = [];
    private long _libraryRevision;
    private ITimer? _poll;
    private long _trackGeneration;
    private bool _readingCurrent;
    private long _coverGeneration;
    private (long TrackId, string? NetworkId, string? Hash, PlaceholderArt? Placeholder)? _trackCover;
    private (string Ref, string? Path)? _shownPreviewCover;
    private (string Ref, string Path)? _previewCover;
    private readonly Core.Preview.PreviewController? _previews;
    private readonly Core.Recommendations.Editions.EditionStore? _editions;
    private (string Title, string Artist)? _pending;
    private (long? TrackId, TrackState State) _playing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrent), nameof(IsPlaying), nameof(IsLoading), nameof(ShowsPause), nameof(Queue), nameof(IsPreview), nameof(IsRadio), nameof(Radio), nameof(Title), nameof(Artist), nameof(ArtistLine), nameof(DurationMs), nameof(Progress))]
    private PlaybackState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Artist), nameof(ArtistLine), nameof(DurationMs), nameof(Progress))]
    private PlaybackTrack? _current;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress))]
    private long _positionMs;

    [ObservableProperty]
    private CoverImage? _cover;

    /// <summary>
    /// The placeholder picture that <see cref="Cover"/> shows when the current track's album has no cover; set before the cover changes.
    /// </summary>
    [ObservableProperty]
    private PlaceholderArt? _coverPlaceholder;

    /// <summary>
    /// Creates the session and follows the playback service.
    /// </summary>
    /// <param name="playback">
    /// The playback service.
    /// </param>
    /// <param name="tracks">
    /// Track facts and covers.
    /// </param>
    /// <param name="clock">
    /// Time source of the position poll.
    /// </param>
    /// <param name="events">
    /// Library change events: what the library learns about a track (new tags, a new cover) reaches what is shown.
    /// </param>
    /// <param name="previews">
    /// The previews: one pressed and still looking for its stream is shown as loading from the press.
    /// </param>
    /// <param name="logger">
    /// Records failed reads of track facts and artwork.
    /// </param>
    /// <param name="editions">
    /// The generated lists: a mix that plays is called by the number its card has.
    /// </param>
    public PlaybackSession(IPlaybackService playback, ITrackInfoSource tracks, TimeProvider clock, LibraryEvents? events = null,
        Core.Preview.PreviewController? previews = null, ILogger<PlaybackSession>? logger = null, Core.Recommendations.Editions.EditionStore? editions = null)
    {
        _events = events;
        _logger = logger;
        _previews = previews;
        if (previews is not null)
        {
            previews.PendingChanged += OnPendingPreview;
        }

        _editions = editions;
        if (editions is not null)
        {
            editions.NumbersChanged += OnMixNumbers;
        }

        Playback = playback;
        _tracks = tracks;
        _clock = clock;
        _state = playback.State;
        _positionMs = playback.State.PositionMs;
        playback.StateChanged += OnStateChanged;
        playback.Message += OnMessage;
        if (_events is not null)
        {
            _events.Changed += OnLibraryChanged;
        }

        Apply(playback.State, initial: true);
    }

    /// <summary>
    /// Raised when the current track changes; the argument tells whether the player moved on by itself (crossfade the cover)
    /// rather than on a swipe or a button.
    /// </summary>
    public event Action<bool>? TrackChanged;

    /// <summary>
    /// Raised when another track of the queue sounds, or the same one starts or pauses: the rows of the lists ask <see cref="StateOf"/> again.
    /// </summary>
    public event Action? PlayingChanged;

    /// <summary>
    /// Raised when the library changed tracks: what was read about them before is out of date.
    /// </summary>
    public event Action<IReadOnlyCollection<long>>? TracksChanged;

    /// <summary>
    /// Raised on the UI thread for every playback message.
    /// </summary>
    public event Action<PlaybackMessage>? Message;

    /// <summary>
    /// Gets the playback service.
    /// </summary>
    public IPlaybackService Playback { get; }

    /// <summary>
    /// Gets the source of the facts and the covers of tracks.
    /// </summary>
    internal ITrackInfoSource Tracks => _tracks;

    /// <summary>
    /// Gets whether a track is selected (the queue is not empty).
    /// </summary>
    public bool HasCurrent => _pending is not null || State.Episode is not null || State.Queue.Current is not null || State.Preview is not null || State.Radio is not null;

    /// <summary>
    /// <see langword="true"/> while a fragment of a found copy plays instead of the queue (the queue itself is untouched).
    /// </summary>
    public bool IsPreview => State.Preview is not null;

    /// <summary>
    /// <see langword="true"/> while a pressed preview still looks for its stream: the players show it, and the music under it goes on.
    /// </summary>
    public bool IsPreviewPending => _pending is not null;

    /// <summary>
    /// <see langword="true"/> while a station plays instead of the queue (the queue itself is kept for later).
    /// </summary>
    public bool IsRadio => State.Radio is not null;

    /// <summary>
    /// Gets the station that plays, its state and its song on air.
    /// </summary>
    public RadioInfo? Radio => State.Radio;

    /// <summary>
    /// Gets whether the track plays.
    /// </summary>
    public bool IsPlaying => State.IsPlaying;

    /// <summary>
    /// Gets whether a track from the network or a preview was started and does not sound yet: the player says «Загружается».
    /// </summary>
    public bool IsLoading => _pending is not null || State.IsLoading;

    /// <summary>
    /// Gets the second line of the player: «Загружается» while the track loads, else the artist.
    /// </summary>
    public string ArtistLine => IsLoading ? NetworkTrackTexts.Loading : Artist;

    /// <summary>
    /// Gets whether the play button shows a pause: the track plays or loads, or the owner wants the station to sound while it connects,
    /// reconnects or waits for the network. A press then pauses it, so the network coming back opens nothing.
    /// </summary>
    public bool ShowsPause => _pending is not null || (State.Radio is { } radio ? radio.Wanted : State.IsPlaying || State.IsLoading);

    /// <summary>
    /// Gets whether «следующий» does anything: at the end of an album without autoplay or repeat nothing follows, and a preview that
    /// loads has nothing after it either.
    /// </summary>
    public bool CanSkipNext => _pending is null && (State.Episode is not null || State.Preview is not null
        || (State.Radio is { } radio ? radio.CanSkip : State.Queue.CanSkipNext));

    /// <summary>
    /// Gets whether «предыдущий» does anything.
    /// </summary>
    public bool CanSkipPrevious => _pending is null && (State.Radio?.CanSkip ?? true);

    /// <summary>
    /// Gets the queue.
    /// </summary>
    public PlaybackQueue Queue => State.Queue;

    /// <summary>
    /// Gets the numbers the mixes are called by now, for the name of a mix the queue plays.
    /// </summary>
    public Core.Recommendations.Editions.MixNumbers Mixes => _editions?.Numbers ?? Core.Recommendations.Editions.MixNumbers.None;

    /// <summary>
    /// Gets the title of the current track.
    /// </summary>
    public string Title => _pending?.Title ?? State.Episode?.Title ?? State.Radio?.Station.Name ?? State.Preview?.Title ?? Current?.Title ?? string.Empty;

    /// <summary>
    /// Gets the artist of the current track.
    /// </summary>
    public string Artist => _pending is { } pending ? pending.Artist : State.Episode is { } episode ? episode.Show : State.Radio is { } radio ? RadioTexts.Line(radio) : State.Preview is { } preview ? preview.Artist ?? string.Empty : Current?.Artist ?? string.Empty;

    /// <summary>
    /// Gets the duration of the current track.
    /// </summary>
    public long DurationMs => State.Episode is { } episode ? episode.Duration : State.Radio is not null ? 0 : State.Preview is { } preview ? preview.DurationMs ?? 0 : Current?.DurationMs ?? 0;

    /// <summary>
    /// Gets the played part of the current track, 0 to 1.
    /// </summary>
    public double Progress => DurationMs > 0 ? Math.Clamp((double)PositionMs / DurationMs, 0, 1) : 0;

    /// <summary>
    /// Set before a switch by a swipe or a button, so the next track change is not taken for an automatic one.
    /// </summary>
    internal bool ManualChangePending { get; set; }

    /// <summary>
    /// Gets whether a track is the one the queue plays now. During a preview, a station or an episode no track of the queue is.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The state to mark its rows with.
    /// </returns>
    public TrackState StateOf(long trackId) => _playing.TrackId == trackId ? _playing.State : TrackState.Idle;

    /// <summary>
    /// The button «играть/пауза» of every player: a preview that still loads is cancelled, anything else plays or pauses.
    /// </summary>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    public Task TogglePlaybackAsync() =>
        _pending is not null ? _previews!.CloseAsync() : ShowsPause ? Playback.Pause() : Playback.Play();

    /// <summary>
    /// The buttons and the swipes «следующий» and «предыдущий». While a preview loads they do nothing: the queue under it is not what the
    /// player shows.
    /// </summary>
    /// <param name="next">
    /// The direction.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    public Task SkipAsync(bool next)
    {
        if (_pending is not null)
        {
            return Task.CompletedTask;
        }

        ManualChangePending = true;
        return next ? Playback.Next() : Playback.Previous();
    }

    /// <summary>
    /// Gets a known track by ID.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/> while it is being read.
    /// </returns>
    public PlaybackTrack? Track(long trackId)
    {
        return _known.GetValueOrDefault(trackId);
    }

    /// <summary>
    /// Reads the facts of tracks the queue shows.
    /// </summary>
    /// <param name="trackIds">
    /// Track IDs.
    /// </param>
    /// <returns>
    /// A task that completes when they are known.
    /// </returns>
    public async Task EnsureTracksAsync(IReadOnlyList<long> trackIds)
    {
        // The cache of known tracks belongs to the UI thread.
        List<long> missing = [];
        var started = 0L;
        await OnUi(() =>
        {
            missing = trackIds.Where(id => !_known.ContainsKey(id)).Distinct().ToList();
            started = _libraryRevision;
        }).ConfigureAwait(false);
        if (missing.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<long, PlaybackTrack> found;
        try
        {
            found = await _tracks.GetTracksAsync(missing).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger?.LogWarning(exception, "Could not read playback tracks.");
            return;
        }

        await OnUi(() =>
        {
            foreach (var (id, track) in found)
            {
                // A read that started before the library changed the track is stale: the next read gets the new facts.
                if (_changedAt.GetValueOrDefault(id) <= started)
                {
                    _known[id] = track;
                }
            }
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Playback.StateChanged -= OnStateChanged;
        Playback.Message -= OnMessage;
        if (_previews is not null)
        {
            _previews.PendingChanged -= OnPendingPreview;
        }

        if (_events is not null)
        {
            _events.Changed -= OnLibraryChanged;
        }

        if (_editions is not null)
        {
            _editions.NumbersChanged -= OnMixNumbers;
        }

        _poll?.Dispose();
    }

    private void OnMixNumbers() => _ = OnUi(() => OnPropertyChanged(nameof(Mixes)));

    // A preview pressed and looking for its stream: the players show it, loading, from the press until it plays, is cancelled or fails.
    private void OnPendingPreview() => _ = OnUi(() =>
    {
        var copy = _previews?.PendingCopy;
        _pending = copy is null ? null : (copy.Title, string.Join(", ", copy.Artists));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(HasCurrent));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(ShowsPause));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Artist));
        OnPropertyChanged(nameof(ArtistLine));
    });

    private void OnStateChanged(object? sender, PlaybackState state)
    {
        _ = OnUi(() => Apply(state));
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        if (change.Kind is not (LibraryChangeKind.Added or LibraryChangeKind.Updated))
        {
            return;
        }

        _ = OnUi(() =>
        {
            // What was read about a track is stale once the library changed it (identification gave it new tags or a cover): it is read again,
            // and the current track shows its new facts and cover without a change of the track.
            // A read still in flight is marked stale too, so the current track is read again even before it reached the cache.
            _libraryRevision++;
            foreach (var id in change.TrackIds)
            {
                _known.Remove(id);
                _changedAt[id] = _libraryRevision;
            }

            TracksChanged?.Invoke(change.TrackIds);

            // During a preview the queue's cover comes back when the preview ends, read afresh then.
            if (State.Episode is null && State.Preview is null && State.Radio is null && State.Queue.Current?.TrackId is { } current && change.TrackIds.Contains(current))
            {
                ReadCurrent(current);
            }
        });
    }

    private void OnMessage(object? sender, PlaybackMessage message)
    {
        _ = OnUi(() => Message?.Invoke(message));
    }

    private void Apply(PlaybackState state, bool initial = false)
    {
        var previous = State.Queue.Current?.TrackId;
        var current = state.Queue.Current?.TrackId;
        var wasWithoutCover = State.Episode is not null || State.Radio is not null;
        var withoutCover = state.Episode is not null || state.Radio is not null;
        var wasPreview = State.Preview is not null;
        State = state;
        PositionMs = state.PositionMs;
        UpdatePoll();
        UpdatePlaying();

        if (withoutCover)
        {
            if (!wasWithoutCover)
            {
                ResetCoverRequest();
                ReplaceCover(null);
            }
            return;
        }

        if (state.Preview is { } preview)
        {
            if (!wasPreview || wasWithoutCover)
                ResetCoverRequest();
            ShowPreviewCover(preview);
            return;
        }

        if (!initial && !wasWithoutCover && !wasPreview && current == previous)
        {
            if (current is { } retry && !_readingCurrent && (Current is null || Current != _known.GetValueOrDefault(retry)))
                ReadCurrent(retry);
            return;
        }

        ResetCoverRequest();
        if (current is not { } id)
        {
            Current = null;
            ReplaceCover(null);
            return;
        }

        var manual = ManualChangePending;
        ManualChangePending = false;
        Current = _known.GetValueOrDefault(id);
        if (!wasWithoutCover && !wasPreview && previous is not null && previous != id)
            TrackChanged?.Invoke(!initial && !manual);

        ReadCurrent(id);
    }

    private void UpdatePlaying()
    {
        var track = State.Preview is null && State.Radio is null && State.Episode is null ? State.Queue.Current?.TrackId : null;
        var playing = (track, track is null ? TrackState.Idle : State.IsPlaying || State.IsLoading ? TrackState.Playing : TrackState.Paused);
        if (_playing != playing)
        {
            _playing = playing;
            PlayingChanged?.Invoke();
        }
    }

    private void ReadCurrent(long trackId)
    {
        _readingCurrent = true;
        _ = LoadCurrentAsync(trackId, ++_trackGeneration);
    }

    private void ResetCoverRequest()
    {
        ++_trackGeneration;
        ++_coverGeneration;
        _readingCurrent = false;
        _trackCover = null;
        _shownPreviewCover = null;
    }

    /// <summary>
    /// Gives the cover a preview shows: the page that starts the preview of a copy knows its album's cover.
    /// </summary>
    /// <param name="reference">
    /// The reference of the previewed copy.
    /// </param>
    /// <param name="path">
    /// The cover file, or null for none.
    /// </param>
    public void SetPreviewCover(string reference, string? path)
    {
        _previewCover = path is null ? null : (reference, path);
        if (State.Preview is { } preview && preview.Ref == reference)
        {
            ShowPreviewCover(preview);
        }
    }

    private void ShowPreviewCover(PreviewInfo preview)
    {
        var path = _previewCover is { } known && known.Ref == preview.Ref ? known.Path : null;
        var key = (preview.Ref, path);
        if (_shownPreviewCover == key)
            return;

        _trackCover = null;
        _shownPreviewCover = key;
        var generation = ++_coverGeneration;
        if (path is null)
            ReplaceCover(null);
        else
            _ = LoadPreviewCoverAsync(path, preview.Ref, generation);
    }

    private async Task LoadPreviewCoverAsync(string path, string reference, long generation)
    {
        var cover = await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, ThumbnailSizes.Large);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }).ConfigureAwait(false);
        await OnUi(() =>
        {
            if (_coverGeneration == generation && State.Preview?.Ref == reference)
            {
                ReplaceCover(cover is null ? null : new CoverImage(cover));
            }
            else
            {
                cover?.Dispose();
            }
        }).ConfigureAwait(false);
    }

    private async Task LoadCurrentAsync(long trackId, long generation)
    {
        await EnsureTracksAsync([trackId]).ConfigureAwait(false);
        await OnUi(() =>
        {
            if (_trackGeneration != generation)
                return;

            _readingCurrent = false;
            if (!_known.TryGetValue(trackId, out var track))
                return;

            Current = track;
            var placeholder = ArtworkPlaceholders.ForTrack(trackId, track.ReleaseId);
            var artwork = track.ArtworkHash;
            var key = (trackId, track.NetworkId, artwork, artwork is null ? (PlaceholderArt?)placeholder : null);
            if (_trackCover == key)
                return;

            _trackCover = key;
            _ = LoadTrackCoverAsync(artwork, placeholder, ++_coverGeneration);
        }).ConfigureAwait(false);
    }

    private async Task LoadTrackCoverAsync(string? artwork, PlaceholderArt? placeholder, long generation)
    {
        Bitmap? cover = null;
        try
        {
            cover = await _tracks.LoadCoverAsync(artwork, ThumbnailSizes.Large).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger?.LogWarning(exception, "Could not load playback cover {Hash}.", artwork);
        }

        CoverImage? image = null;
        if (cover is not null)
        {
            placeholder = null;
            image = new CoverImage(cover);
        }
        else if (placeholder is { } art)
        {
            // The picture is shared by the album, its backdrop and its accent.
            try
            {
                image = new CoverImage(await PlaceholderImages.GetAsync(art, PlaceholderImages.FullPixels).ConfigureAwait(false), owned: false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger?.LogWarning(exception, "Could not load playback placeholder {Placeholder}.", art);
            }
        }

        await OnUi(() =>
        {
            if (_coverGeneration != generation)
            {
                image?.Dispose();
                return;
            }

            // A later library update can retry a thumbnail that was temporarily unavailable.
            if (image is null || artwork is not null && cover is null)
                _trackCover = null;
            ReplaceCover(image, placeholder);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Shows a new cover; the old bitmap is released once the visuals have faded it out.
    /// </summary>
    /// <param name="cover">
    /// The new cover.
    /// </param>
    /// <param name="placeholder">
    /// The placeholder picture that <paramref name="cover"/> shows, or <see langword="null"/> for a real cover or none.
    /// </param>
    private void ReplaceCover(CoverImage? cover, PlaceholderArt? placeholder = null)
    {
        var old = Cover;
        if (ReferenceEquals(old, cover))
        {
            return;
        }

        CoverPlaceholder = cover is null ? null : placeholder;
        Cover = cover;
        if (old is not null)
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (!ReferenceEquals(Cover, old))
                {
                    old.Dispose();
                }
            }, CoverReleaseDelay);
        }
    }

    private void UpdatePoll()
    {
        if (State.IsPlaying && _poll is null)
        {
            _poll = _clock.CreateTimer(_ => OnUi(() =>
            {
                // A tick already queued on the dispatcher can outlive a pause.
                if (IsPlaying)
                    PositionMs = Playback.PositionMs;
            }), null, PositionInterval, PositionInterval);
        }
        else if (!State.IsPlaying && _poll is not null)
        {
            _poll.Dispose();
            _poll = null;
        }
    }

    private static Task OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
