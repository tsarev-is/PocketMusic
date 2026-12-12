using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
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
    private readonly Dictionary<long, PlaybackTrack> _known = [];
    private readonly Dictionary<long, long> _changedAt = [];
    private long _libraryRevision;
    private ITimer? _poll;
    private long _coverGeneration;
    private (string Ref, string Path)? _previewCover;
    private readonly Core.Preview.PreviewController? _previews;
    private (string Title, string Artist)? _pending;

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
    public PlaybackSession(IPlaybackService playback, ITrackInfoSource tracks, TimeProvider clock, LibraryEvents? events = null,
        Core.Preview.PreviewController? previews = null)
    {
        _events = events;
        _previews = previews;
        if (previews is not null)
        {
            previews.PendingChanged += OnPendingPreview;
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

        Apply(playback.State, automatic: false);
    }

    /// <summary>
    /// Raised when the current track changes; the argument tells whether the player moved on by itself (crossfade the cover)
    /// rather than on a swipe or a button.
    /// </summary>
    public event Action<bool>? TrackChanged;

    /// <summary>
    /// Raised on the UI thread for every playback message.
    /// </summary>
    public event Action<PlaybackMessage>? Message;

    /// <summary>
    /// Gets the playback service.
    /// </summary>
    public IPlaybackService Playback { get; }

    /// <summary>
    /// Gets whether a track is selected (the queue is not empty).
    /// </summary>
    public bool HasCurrent => _pending is not null || State.Episode is not null || State.Queue.Current is not null || State.Preview is not null || State.Radio is not null;

    /// <summary>
    /// <see langword="true"/> while a fragment of a found copy plays instead of the queue (the queue itself is untouched).
    /// </summary>
    public bool IsPreview => State.Preview is not null;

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
    /// Gets the queue.
    /// </summary>
    public PlaybackQueue Queue => State.Queue;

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

        var found = await _tracks.GetTracksAsync(missing).ConfigureAwait(false);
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

        _poll?.Dispose();
    }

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
        _ = OnUi(() => Apply(state, automatic: true));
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

            // During a preview the queue's cover comes back when the preview ends, read afresh then.
            if (State.Episode is null && State.Preview is null && State.Radio is null && State.Queue.Current?.TrackId is { } current && change.TrackIds.Contains(current))
            {
                _ = LoadCurrentAsync(current, ++_coverGeneration);
            }
        });
    }

    private void OnMessage(object? sender, PlaybackMessage message)
    {
        _ = OnUi(() => Message?.Invoke(message));
    }

    private void Apply(PlaybackState state, bool automatic)
    {
        var previous = State.Queue.Current?.TrackId;
        var previewChanged = (State.Preview is null) != (state.Preview is null);
        var previewReplaced = state.Preview is not null && State.Preview is not null && state.Preview.Ref != State.Preview.Ref;
        var radioChanged = (State.Radio is null) != (state.Radio is null) || (State.Episode is null) != (state.Episode is null);
        State = state;
        PositionMs = state.PositionMs;
        var current = state.Queue.Current?.TrackId;
        UpdatePoll();
        if (state.Episode is not null || state.Radio is not null)
        {
            // A station has no cover of its own in the player: the cover of the saved queue comes back when the radio ends.
            if (radioChanged)
            {
                ++_coverGeneration;
                ReplaceCover(null);
            }

            return;
        }

        if (radioChanged && current is { } resumed)
        {
            _ = LoadCurrentAsync(resumed, ++_coverGeneration);
            return;
        }
        if (previewChanged && current == previous && Current is not null)
        {
            // A preview shows the cover its page gave, or none; the queue's own cover comes back when it ends.
            var generation0 = ++_coverGeneration;
            if (state.Preview is not null)
            {
                ShowPreviewCover(state.Preview, generation0);
            }
            else if (current is { } restored)
            {
                _ = LoadCurrentAsync(restored, generation0);
            }

            return;
        }

        if (current == previous && Current is not null)
        {
            if (previewReplaced)
            {
                ShowPreviewCover(state.Preview!, ++_coverGeneration);
            }

            return;
        }

        var manual = ManualChangePending;
        ManualChangePending = false;

        // Every change of the current track starts a new cover request here, on the UI thread: an older request that
        // finishes later is dropped.
        var generation = ++_coverGeneration;
        if (current is not { } id)
        {
            Current = null;
            if (state.Preview is not null)
            {
                ShowPreviewCover(state.Preview, generation);
            }
            else
            {
                ReplaceCover(null);
            }

            return;
        }

        Current = _known.GetValueOrDefault(id);
        if (previous is not null && previous != current)
        {
            TrackChanged?.Invoke(automatic && !manual);
        }

        _ = LoadCurrentAsync(id, generation);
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
            ShowPreviewCover(preview, ++_coverGeneration);
        }
    }

    private void ShowPreviewCover(PreviewInfo preview, long generation)
    {
        ReplaceCover(null);
        if (_previewCover is { } known && known.Ref == preview.Ref)
        {
            _ = LoadPreviewCoverAsync(known.Path, preview.Ref, generation);
        }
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
        string? artwork = null;
        PlaceholderArt? placeholder = null;
        var stillCurrent = false;
        await OnUi(() =>
        {
            stillCurrent = _coverGeneration == generation && State.Episode is null && State.Preview is null && State.Radio is null && State.Queue.Current?.TrackId == trackId;
            if (stillCurrent)
            {
                Current = _known.GetValueOrDefault(trackId);
                artwork = Current?.ArtworkHash;
                placeholder = Current is { } track ? ArtworkPlaceholders.ForTrack(track.TrackId, track.ReleaseId) : null;
            }
        }).ConfigureAwait(false);
        if (!stillCurrent)
        {
            return;
        }

        var cover = await _tracks.LoadCoverAsync(artwork, ThumbnailSizes.Large).ConfigureAwait(false);
        CoverImage? image = null;
        if (cover is not null)
        {
            placeholder = null;
            image = new CoverImage(cover);
        }
        else if (placeholder is { } art)
        {
            // An album without a cover plays with its placeholder picture: the cover, the backdrop and the accent follow it. The
            // picture is the shared one, decoded once for every track.
            image = new CoverImage(await PlaceholderImages.GetAsync(art, PlaceholderImages.FullPixels).ConfigureAwait(false), owned: false);
        }

        await OnUi(() =>
        {
            if (_coverGeneration == generation && State.Episode is null && State.Preview is null && State.Radio is null && State.Queue.Current?.TrackId == trackId)
            {
                ReplaceCover(image, placeholder);
            }
            else
            {
                image?.Dispose();
            }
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
