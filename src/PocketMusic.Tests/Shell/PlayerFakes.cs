using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// <see cref="IPlaybackService"/> over the real queue logic of the playback service, with a fake player; records commands.
/// </summary>
internal sealed class CoordinatorPlayback : IPlaybackService, IPreviewPlayback, IRadioPlayback, IPodcastPlayback
{
    public CoordinatorPlayback(int trackCount = 0, PocketMusic.Core.Playback.Journal.ListeningJournal? journal = null)
    {
        Engine = new PlaybackCoordinator(Player, Catalogue, Playlists, new MemorySnapshots(), Clock, NullLogger<PlaybackCoordinator>.Instance, journal: journal);
        Engine.StateChanged += (_, state) => StateChanged?.Invoke(this, state);
        Engine.Message += (_, message) => Message?.Invoke(this, message);
        Tracks = Enumerable.Range(1, trackCount).Select(i => (long)i).ToArray();
    }

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public FakePlayer Player { get; } = new();

    public FakeCatalogue Catalogue { get; } = new();

    public PlaylistStore Playlists { get; } = new();

    public PlaybackCoordinator Engine { get; }

    public long[] Tracks { get; }

    public List<string> Calls { get; } = [];

    /// <summary>
    /// The order of what the owner starts, numbered by the commands as in the app.
    /// </summary>
    public PlaybackChoices Choices { get; } = new();

    public List<(LoudnessMode Mode, double Preamp)> LoudnessCalls { get; } = [];

    public bool OutputSwitcherFails { get; set; }

    public PlaybackState State => Engine.State;

    public long PositionMs => Engine.PositionMs;

    public event EventHandler<PlaybackState>? StateChanged;

    public event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// Starts an album of all tracks without recording a command.
    /// </summary>
    public void StartAlbum(int index = 0, string title = "Альбом", bool play = true) =>
        Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "7", title), Tracks, index), play: play);

    /// <summary>
    /// Raises a message the way the service does.
    /// </summary>
    public void Raise(PlaybackMessage message) => Message?.Invoke(this, message);

    /// <summary>
    /// Publishes the current state again, the way a playback tick does.
    /// </summary>
    public void RaiseState() => StateChanged?.Invoke(this, Engine.State);

    /// <summary>
    /// Gets the last queue the app started or replaced, with the position it starts at.
    /// </summary>
    public QueueContext? LastContext { get; private set; }

    public Task PlayContext(QueueContext context)
    {
        LastContext = context;
        if (Choices.IsLate(context.Choice))
            return Task.CompletedTask;
        if (context.Choice is null)
            Choices.Take();
        return Do($"PlayContext({context.Source.Type})", () => Engine.PlayContext(context));
    }

    public Task ReplaceQueue(QueueContext context)
    {
        LastContext = context;
        if (Choices.IsLate(context.Choice))
            return Task.CompletedTask;
        if (context.Choice is null)
            Choices.Take();
        return Do("ReplaceQueue", () => Engine.PlayContext(context, replace: true));
    }

    public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => Do($"PlayNext({string.Join(',', trackIds)})", () => Engine.Insert(trackIds, true, title));

    public Task AddToEnd(IReadOnlyList<long> trackIds) => Do($"AddToEnd({string.Join(',', trackIds)})", () => Engine.Insert(trackIds, false));

    public Task Remove(long entryId) => Do($"Remove({entryId})", () => Engine.Remove(entryId));

    public Task MoveUp(long entryId) => Do($"MoveUp({entryId})", () => Engine.MoveBy(entryId, -1));

    public Task MoveDown(long entryId) => Do($"MoveDown({entryId})", () => Engine.MoveBy(entryId, 1));

    public Task Move(long entryId, int upcomingIndex) => Do($"Move({entryId}→{upcomingIndex})", () => Engine.Move(entryId, upcomingIndex));

    /// <summary>
    /// Runs while a refill is on its way to the player.
    /// </summary>
    public Action<QueueRefill>? Refilling { get; set; }

    public Task Refill(QueueRefill refill) => Do("Refill", () =>
    {
        Refilling?.Invoke(refill);
        Engine.Refill(refill);
    });

    public Task SetAutoplay(bool enabled) => Do($"SetAutoplay({enabled})", () => Engine.SetAutoplay(enabled));

    public Task Clear() => Do("Clear", Engine.Clear);

    public Task JumpTo(long entryId)
    {
        Choices.Take();
        return Do($"JumpTo({entryId})", () => Engine.JumpTo(entryId));
    }

    public Task Next() => Do("Next", Engine.Next);

    public Task SkipForReaction(long entryId) => Do($"SkipForReaction({entryId})", () => Engine.SkipForReaction(entryId));

    public Task Previous() => Do("Previous", Engine.Previous);

    public Task SeekTo(long positionMs) => Do($"SeekTo({positionMs})", () => Engine.SeekTo(positionMs));

    public Task Play() => Do("Play", Engine.Play);

    public Task StartPreview(PreviewItem item) => Do("StartPreview", () => Engine.StartPreview(item));

    public Task ReplacePreviewStream(PreviewItem item) => Do("ReplacePreviewStream", () => Engine.ReplacePreviewStream(item));

    public Task EndPreview(bool restore = true) => Do("EndPreview", () => Engine.EndPreview(restore));

    public Task StartRadio(PocketMusic.Core.InternetRadio.RadioStation station)
    {
        Choices.Take();
        return Do("StartRadio(" + station.Name + ")", () => Engine.StartRadio(station));
    }

    public Task StartEpisode(string id, PodcastSegment segment)
    {
        Choices.Take();
        return Do("StartEpisode", () => { });
    }

    public Task ResetEpisode(string id) => Do("ResetEpisode", () => Engine.ResetEpisode(id));

    public Task EpisodeSpeed(int tenths) => Do("EpisodeSpeed", () => Engine.EpisodeSpeed(tenths));

    public Task EndRadio() => Do("EndRadio", Engine.EndRadio);

    public Task Pause() => Do("Pause", Engine.Pause);

    public Task SetShuffle(bool enabled) => Do($"SetShuffle({enabled})", () => Engine.SetShuffle(enabled));

    public Task CycleRepeat() => Do("CycleRepeat", () => Engine.SetRepeat(Engine.State.Queue.NextRepeat()));

    public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => Do("SetLoudness", () =>
    {
        LoudnessCalls.Add((mode, preampDb));
        Engine.SetLoudness(mode, preampDb);
    });

    public Task SetSleepTimer(SleepChoice choice) => Do($"SetSleepTimer({choice})", () => Engine.SetTimer(choice));

    public Task CancelSleepTimer() => Do("CancelSleepTimer", () => Engine.SetTimer(SleepChoice.Off));

    public Task ShowOutputSwitcher() => Do("ShowOutputSwitcher", () =>
    {
        if (OutputSwitcherFails)
        {
            Engine.OutputSwitcherUnavailable();
        }
    });

    public Task Undo(Guid token) => Do("Undo", () => Engine.Undo(token));

    public Task SaveQueueAsPlaylist(string name) => Do($"SaveQueueAsPlaylist({name})", () => Engine.SaveQueueAsPlaylist(name).GetAwaiter().GetResult());

    public Task Rescan() => Do("Rescan", () => Engine.ScanLibraryAsync().GetAwaiter().GetResult());

    private Task Do(string call, Action action)
    {
        Calls.Add(call);
        action();
        return Task.CompletedTask;
    }

    internal sealed class FakeCatalogue : IPlaybackCatalogue
    {
        public Dictionary<long, long> Releases { get; } = [];

        public bool WithArtwork { get; set; }

        public HashSet<long> Missing { get; } = [];

        public HashSet<long> DownloadedWebm { get; } = [];

        public bool CanReadFiles => true;

        public IReadOnlySet<long> ExcludedTracks() => new HashSet<long>();

        public HashSet<long> Disliked { get; } = [];

        public IReadOnlySet<long> DislikedTracks() => Disliked.Union(OfExcluded).ToHashSet();

        public HashSet<long> OfExcluded { get; } = [];

        public IReadOnlySet<long> TracksOfExcludedArtists() => OfExcluded.ToHashSet();

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds) =>
            trackIds.Distinct().ToDictionary(id => id, Track);

        public Dictionary<long, (string Path, long OffsetMs)> FileVersions { get; } = [];

        /// <summary>
        /// Titles the test gives to tracks, instead of their numbers.
        /// </summary>
        public Dictionary<long, (string Title, string Artist)> Labels { get; } = [];

        public PlaybackTrack Track(long id) => Labels.TryGetValue(id, out var label) ? Numbered(id) with { Title = label.Title, Artist = label.Artist } : Numbered(id);

        /// <summary>
        /// A number below zero is a track outside the collection, as in the app.
        /// </summary>
        private PlaybackTrack Numbered(long id) => Core.NetworkTracks.NetworkTrackIds.IsNetwork(id)
            ? new(id, $"Трек сети {-id}", Core.NetworkTracks.NetworkTrackIds.UriOf(NetworkId(id)), Artist: "Чужой", ArtworkHash: WithArtwork ? "art" + id : null, DurationMs: 240_000, RecordingId: id,
                Gain: Gains.GetValueOrDefault(id)) { NetworkId = NetworkId(id), IsRefused = Refused.Contains(id) } : new(id, $"Трек {id}", FileVersions.TryGetValue(id, out var file) ? file.Path : id.ToString(), ReleaseId: Releases.GetValueOrDefault(id, 7),
            Artist: "Исполнитель", Album: "Альбом", ArtworkHash: WithArtwork ? "art" + id : null, DurationMs: 240_000)
            { IsDownloadedWebm = DownloadedWebm.Contains(id), LyricsOffsetMs = file.OffsetMs };

        public HashSet<long> Refused { get; } = [];

        /// <summary>
        /// The measured loudness of tracks, as gains relative to the reference of ReplayGain.
        /// </summary>
        public Dictionary<long, ReplayGainTags> Gains { get; } = [];

        public static string NetworkId(long id) => "YouTubeMusic:" + -id;

        public int FileReads { get; private set; }

        public bool FileExists(string path)
        {
            FileReads++;
            return !Missing.Contains(long.Parse(path));
        }

        public Task RescanAsync() => Task.CompletedTask;
    }

    internal sealed class FakePlayer : IPlaybackPlayer, IPreviewPlayer, IRadioPlayer, IEpisodePlayer
    {
        public PreviewItem? Preview { get; private set; }

        public PocketMusic.Core.InternetRadio.RadioStation? Station { get; private set; }

        public PocketMusic.Core.InternetRadio.IcyTitle? StationTitle { get; private set; }

        public bool OpenEpisode(Core.Podcasts.Episode episode, long position, bool local)
        {
            Items = [];
            PositionMs = position;
            CurrentIndex = 0;
            IsPlaying = WantsPlayback = true;
            return true;
        }

        public void CloseEpisode() => Pause();
        public void SetSpeed(int tenths) { }

        public void PlayRadio(PocketMusic.Core.InternetRadio.RadioStation station, long generation)
        {
            Station = station;
            Items = [];
            CurrentIndex = -1;
            PositionMs = 0;
            WantsPlayback = true;
            IsPlaying = false;
        }

        public void StopRadio()
        {
            Station = null;
            IsPlaying = WantsPlayback = false;
        }

        public void ShowRadioTitle(PocketMusic.Core.InternetRadio.RadioStation station, PocketMusic.Core.InternetRadio.IcyTitle? title) => StationTitle = title;

        public void PlayPreview(PreviewItem item, long positionMs, bool play)
        {
            Preview = item;
            Items = [];
            CurrentIndex = -1;
            PositionMs = positionMs;
            IsPlaying = WantsPlayback = play;
        }

        public List<WindowItem> Items { get; private set; } = [];
        public int CurrentIndex { get; private set; } = -1;
        public long PositionMs { get; set; }
        public long? DurationMs => 240_000;
        public bool IsPlaying { get; set; }
        public bool WantsPlayback { get; private set; }
        public bool LoudnessAvailable { get; set; } = true;

        /// <summary>
        /// Runs when the player gets its items: a test makes the setting of the player take its time.
        /// </summary>
        public Action? Setting { get; set; }

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Setting?.Invoke();
            Items = window.Items.ToList();
            CurrentIndex = window.CurrentIndex;
            PositionMs = positionMs;
        }

        public void AddItems(int index, IReadOnlyList<WindowItem> items)
        {
            Items.InsertRange(index, items);
            if (index <= CurrentIndex)
            {
                CurrentIndex += items.Count;
            }
        }

        public void RemoveItems(int start, int end)
        {
            Items.RemoveRange(start, end - start);
            if (start < CurrentIndex)
            {
                CurrentIndex -= end - start;
            }
        }

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Pause() => IsPlaying = WantsPlayback = false;
        public void Play()
        {
            WantsPlayback = Items.Count > 0;
            IsPlaying = WantsPlayback && !SoundsLater;
        }

        /// <summary>
        /// Whether a pressed track waits for its first sound until the test says it plays, like a stream that loads.
        /// </summary>
        public bool SoundsLater { get; set; }

        public bool RepeatOne { get; private set; }

        public void SetRepeatOne(bool enabled) => RepeatOne = enabled;
        public void SetPauseAtEnd(bool enabled) { }
        public void SetVolume(float volume) { }
        public IReadOnlyDictionary<long, LoudnessInfo> Gains { get; private set; } = new Dictionary<long, LoudnessInfo>();

        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) => Gains = gains;
    }

    internal sealed class MemorySnapshots : IPlaybackSnapshotStore
    {
        private PlaybackSnapshot _last = PlaybackSnapshot.Empty;
        public Task<PlaybackSnapshot> ReadAsync() => Task.FromResult(_last);
        public Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue)
        {
            _last = snapshot;
            return Task.CompletedTask;
        }
    }

    internal sealed class PlaylistStore : IPlaylistRepository
    {
        public List<(string Name, long[] Tracks)> Saved { get; } = [];

        public bool Fails { get; set; }

        public Task CreateAsync(string name, IReadOnlyList<long> trackIds)
        {
            if (Fails)
                throw new IOException("No space left on the device.");
            Saved.Add((name, trackIds.ToArray()));
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// Track facts from memory.
/// </summary>
internal sealed class MemoryTrackInfo(CoordinatorPlayback.FakeCatalogue catalogue) : ITrackInfoSource
{
    /// <summary>
    /// How many times facts were asked for.
    /// </summary>
    public int Reads { get; private set; }

    public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
    {
        Reads++;
        return Task.FromResult(catalogue.GetTracks(trackIds));
    }

    public List<Bitmap> Loaded { get; } = [];

    /// <summary>
    /// Gets or sets a gate the next cover loads wait for.
    /// </summary>
    public TaskCompletionSource? CoverGate { get; set; }

    public async Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
    {
        if (artworkHash is null || !catalogue.WithArtwork)
        {
            return null;
        }

        if (CoverGate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        lock (Loaded)
        {
            Loaded.Add(bitmap);
        }

        return bitmap;
    }
}

/// <summary>
/// File, artist and lyrics of tracks from memory.
/// </summary>
internal sealed class MemoryTrackFacts : ITrackFacts
{
    public Dictionary<long, TrackFileDetails> Details { get; } = [];

    public Dictionary<long, IReadOnlyList<TrackArtist>> Artists { get; } = [];

    public Dictionary<long, LyricsText> Lyrics { get; } = [];

    /// <summary>
    /// Gets the outcomes of tracks without lyrics («инструментальный трек» and the like); a track that is not here is unchecked.
    /// </summary>
    public Dictionary<long, LyricsOutcome> Outcomes { get; } = [];

    /// <summary>
    /// Gets the playlists of the owner that hold a track.
    /// </summary>
    public Dictionary<long, IReadOnlyList<TrackPlaylist>> Playlists { get; } = [];

    public event EventHandler? LyricsChanged;

    public async Task<LyricsState> GetLyricsStateAsync(long trackId)
    {
        var text = await GetLyricsAsync(trackId);
        return text is { Exists: true }
            ? new LyricsState(text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain, text, "tag")
            : new LyricsState(Outcomes.GetValueOrDefault(trackId, LyricsOutcome.Unchecked));
    }

    public Task<IReadOnlyList<TrackPlaylist>> GetPlaylistsAsync(long trackId) =>
        Task.FromResult(Playlists.GetValueOrDefault(trackId, []));

    public async Task<TrackFileDetails?> GetDetailsAsync(long trackId)
    {
        if (DetailsGate is { } gate) await gate.Task;
        return Details.GetValueOrDefault(trackId);
    }

    /// <summary>
    /// Gets or sets a gate the next reads of the details wait for.
    /// </summary>
    public TaskCompletionSource? DetailsGate { get; set; }

    public Task<IReadOnlyList<TrackArtist>> GetArtistsAsync(long trackId) => Task.FromResult(Artists.GetValueOrDefault(trackId, []));

    /// <summary>
    /// Gets or sets a gate the next reads of lyrics wait for.
    /// </summary>
    public TaskCompletionSource? LyricsGate { get; set; }

    /// <summary>
    /// Gets or sets whether reading lyrics fails.
    /// </summary>
    public bool LyricsFail { get; set; }

    public async Task<LyricsText?> GetLyricsAsync(long trackId)
    {
        if (LyricsGate is { } gate)
        {
            await gate.Task;
        }

        if (LyricsFail)
        {
            throw new IOException("The file is gone.");
        }

        return Lyrics.GetValueOrDefault(trackId);
    }

    public void RaiseLyricsChanged() => LyricsChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// ♥ in memory.
/// </summary>
internal sealed class MemoryFavorites : IFavoritesService
{
    public async Task AddManyAsync(IReadOnlyList<long> tracks, string surface)
    {
        foreach (var id in tracks) await AddAsync(id,surface);
    }

    public HashSet<long> Tracks { get; } = [];

    public event EventHandler? Changed;

    public Task EnsureLoadedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public bool IsRecordingFavorite(long recordingId) => false;

    public bool IsTrackFavorite(long trackId) => Tracks.Contains(trackId);

    public bool IsAlbumFavorite(long releaseGroupId) => false;

    public bool IsReleaseFavorite(long releaseId) => false;

    public Task<FavoriteChangeResult> ToggleAsync(long trackId, string surface, CancellationToken cancellationToken = default) =>
        Tracks.Remove(trackId) ? Result(false) : AddAsync(trackId, surface, cancellationToken);

    public Task<FavoriteChangeResult> AddAsync(long trackId, string surface, CancellationToken cancellationToken = default)
    {
        var changed = Tracks.Add(trackId);
        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.FromResult(new FavoriteChangeResult(true, changed));
    }

    public Task<FavoriteChangeResult> RemoveAsync(long trackId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new FavoriteChangeResult(false, Tracks.Remove(trackId)));

    public Task<FavoriteChangeResult> ToggleAlbumAsync(long releaseGroupId, string surface, CancellationToken cancellationToken = default) =>
        Task.FromResult(new FavoriteChangeResult(false, false));

    public Task<FavoriteChangeResult> ToggleReleaseAsync(long releaseId, string surface, CancellationToken cancellationToken = default) =>
        Task.FromResult(new FavoriteChangeResult(false, false));

    public Task<bool> UndoAsync(Guid undoToken, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<IReadOnlyList<FavoriteTrackRow>> GetFavoriteTracksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FavoriteTrackRow>>([]);

    public Task<IReadOnlyList<FavoriteAlbumRow>> GetFavoriteAlbumsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FavoriteAlbumRow>>([]);

    private Task<FavoriteChangeResult> Result(bool favorite)
    {
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(new FavoriteChangeResult(favorite, true));
    }
}

internal sealed class RecordingHaptics : IHaptics
{
    public List<Haptic> Performed { get; } = [];

    public void Perform(Haptic feedback) => Performed.Add(feedback);
}

internal sealed class ShellAnnouncer : IAccessibilityAnnouncer
{
    public List<string> Messages { get; } = [];

    public void Announce(string message) => Messages.Add(message);
}

/// <summary>
/// «Найти текст» from memory: the test says what LRCLIB answers and may hold the answer back.
/// </summary>
internal sealed class FakeLyricsFinder(MemoryTrackFacts facts) : PocketMusic.Core.Metadata.Lrclib.ILyricsFinder
{
    public bool IsEnabled { get; set; } = true;

    public List<long> Asked { get; } = [];

    public PocketMusic.Core.Metadata.Lrclib.LyricsFindResult Result { get; set; } = PocketMusic.Core.Metadata.Lrclib.LyricsFindResult.NotFound;

    /// <summary>
    /// Gets or sets the lyrics a successful search stores.
    /// </summary>
    public LyricsText? Found { get; set; }

    public TaskCompletionSource? Gate { get; set; }

    public void Enable() => IsEnabled = true;

    public async Task<PocketMusic.Core.Metadata.Lrclib.LyricsFindResult> FindAsync(long trackId, CancellationToken cancellationToken = default)
    {
        Asked.Add(trackId);
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Result == PocketMusic.Core.Metadata.Lrclib.LyricsFindResult.Found && Found is { } text)
        {
            // The real finder stores the text and tells the screens.
            facts.Lyrics[trackId] = text;
            facts.RaiseLyricsChanged();
        }

        return Result;
    }
}

/// <summary>
/// The credits of tracks from memory.
/// </summary>
internal sealed class FakeTrackCredits : PocketMusic.Core.Metadata.Credits.ITrackCredits
{
    public Dictionary<long, PocketMusic.Core.Metadata.Credits.CreditsState> States { get; } = [];

    public PocketMusic.Core.Metadata.Credits.CreditsState Loaded { get; set; } = new(PocketMusic.Core.Metadata.Credits.CreditsStatus.Unavailable);

    public Dictionary<string, long> LibraryArtists { get; } = [];

    public List<string> Calls { get; } = [];

    public TaskCompletionSource? Gate { get; set; }

    public event EventHandler? Changed;

    public Task<PocketMusic.Core.Metadata.Credits.CreditsState> GetAsync(long trackId, CancellationToken cancellationToken = default) =>
        Task.FromResult(States.GetValueOrDefault(trackId, new(PocketMusic.Core.Metadata.Credits.CreditsStatus.NotMatched)));

    public async Task<PocketMusic.Core.Metadata.Credits.CreditsState> LoadAsync(long trackId, CancellationToken cancellationToken = default)
    {
        Calls.Add("load " + trackId);
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        States[trackId] = Loaded;
        return Loaded;
    }

    public void EnableMusicBrainz()
    {
        Calls.Add("enable");
        foreach (var (track, state) in States.ToList())
        {
            if (state.Status == PocketMusic.Core.Metadata.Credits.CreditsStatus.Disabled)
            {
                States[track] = new(PocketMusic.Core.Metadata.Credits.CreditsStatus.NotLoaded);
            }
        }
    }

    public int Lookups { get; private set; }

    public Task<IReadOnlyDictionary<PocketMusic.Core.Metadata.MusicBrainz.MbRecordingCredit, long>> FindArtistsAsync(
        IReadOnlyCollection<PocketMusic.Core.Metadata.MusicBrainz.MbRecordingCredit> credits, CancellationToken cancellationToken = default)
    {
        Lookups++;
        return Task.FromResult<IReadOnlyDictionary<PocketMusic.Core.Metadata.MusicBrainz.MbRecordingCredit, long>>(
            credits.Where(credit => LibraryArtists.ContainsKey(credit.Name)).ToDictionary(credit => credit, credit => LibraryArtists[credit.Name]));
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

internal sealed class RecordingMenu : ITrackMenuPresenter
{
    public List<(long TrackId, TrackMenuContext Context)> Shown { get; } = [];

    /// <summary>
    /// What the menu of a row of the queue shows below its own actions.
    /// </summary>
    public List<string> ForQueue { get; } = [];

    /// <summary>
    /// The rows of the queue that asked for the actions of their track, and whether the track had played.
    /// </summary>
    public List<(long TrackId, bool Played)> Asked { get; } = [];

    /// <summary>
    /// The tracks a playlist was asked for.
    /// </summary>
    public List<long> ToPlaylist { get; } = [];

    public void Show(long trackId, TrackMenuContext context) => Shown.Add((trackId, context));

    public void ChoosePlaylist(long trackId) => ToPlaylist.Add(trackId);

    public void ReadForQueue(long trackId, bool played, SheetHost host, Action<IReadOnlyList<IEnumerable<MenuAction>>> show)
    {
        Asked.Add((trackId, played));
        show([ForQueue.Select(label => new MenuAction(label, Icons.Info, () => null))]);
    }
}

internal sealed class RecordingShare : IShareText
{
    public List<string> Shared { get; } = [];

    public bool Share(string text)
    {
        Shared.Add(text);
        return true;
    }
}

/// <summary>
/// A computer: no share sheet, a clipboard that may refuse.
/// </summary>
internal sealed class RecordingClipboard : IShareText, ICopyText
{
    public List<string> Copied { get; } = [];

    public bool Refuses { get; set; }

    public bool Share(string text) => throw new InvalidOperationException("A computer has no share sheet.");

    public Task<bool> CopyAsync(string text)
    {
        if (!Refuses) Copied.Add(text);
        return Task.FromResult(!Refuses);
    }
}

internal sealed class MemoryPlaylists(CoordinatorPlayback playback) : IPlaylistLookup
{
    public bool Fails { get; set; }

    public Task<long?> FindByNameAsync(string name)
    {
        if (Fails)
        {
            return Task.FromException<long?>(new IOException("The library cannot be read."));
        }

        var index = playback.Playlists.Saved.FindLastIndex(saved => saved.Name == name);
        return Task.FromResult(index < 0 ? null : (long?)(100 + index));
    }
}

/// <summary>
/// A page registry that records what was opened.
/// </summary>
internal sealed class TargetPage(NavRef target)
{
    public NavRef Target { get; } = target;
}

internal static class ShellPages
{
    /// <summary>
    /// Registers a placeholder page for every kind of target, so the navigator can open them.
    /// </summary>
    public static PageRegistry All()
    {
        var pages = new PageRegistry();
        pages.Register<ArtistRef>(target => new TargetPage(target), View);
        pages.Register<AlbumRef>(target => new TargetPage(target), View);
        pages.Register<PlaylistRef>(target => new TargetPage(target), View);
        pages.Register<FavoritesRef>(target => new TargetPage(target), View);
        pages.Register<SettingsRef>(target => new TargetPage(target), View);
        pages.Register<RecentlyAddedRef>(target => new TargetPage(target), View);
        pages.Register<PocketMusic.Library.GenreRef>(target => new TargetPage(target), View);
        pages.Register<PocketMusic.Editions.EditionRef>(target => new TargetPage(target), View);
        pages.Register<PocketMusic.Settings.SettingsSoulseekRef>(target => new TargetPage(target), View);
        pages.Register<PocketMusic.Home.MyRadioRef>(target => new TargetPage(target), View);
        return pages;
    }

    private static Avalonia.Controls.Control View(object model)
    {
        var panel = new Avalonia.Controls.StackPanel();
        for (var i = 0; i < 200; i++)
        {
            panel.Children.Add(new Avalonia.Controls.TextBlock { Text = $"{((TargetPage)model).Target} {i}", Height = 40 });
        }

        // A field low on the page, under where the keyboard opens.
        panel.Children.Insert(12, new Avalonia.Controls.TextBox { Name = "TestPageField", Height = 40 });

        return new Avalonia.Controls.ScrollViewer { Name = "TestPage", Content = new Avalonia.Controls.Border { Name = "TestPageBody", Child = panel } };
    }
}
