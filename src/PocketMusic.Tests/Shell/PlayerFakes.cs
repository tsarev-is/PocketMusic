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
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// <see cref="IPlaybackService"/> over the real queue logic of the playback service, with a fake player; records commands.
/// </summary>
internal sealed class CoordinatorPlayback : IPlaybackService
{
    public CoordinatorPlayback(int trackCount = 0)
    {
        Engine = new PlaybackCoordinator(Player, Catalogue, Playlists, new MemorySnapshots(), Clock, NullLogger<PlaybackCoordinator>.Instance);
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

    public Task PlayContext(QueueContext context) => Do($"PlayContext({context.Source.Type})", () => Engine.PlayContext(context));

    public Task ReplaceQueue(QueueContext context) => Do("ReplaceQueue", () => Engine.PlayContext(context, replace: true));

    public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => Do($"PlayNext({string.Join(',', trackIds)})", () => Engine.Insert(trackIds, true, title));

    public Task AddToEnd(IReadOnlyList<long> trackIds) => Do($"AddToEnd({string.Join(',', trackIds)})", () => Engine.Insert(trackIds, false));

    public Task Remove(long entryId) => Do($"Remove({entryId})", () => Engine.Remove(entryId));

    public Task MoveUp(long entryId) => Do($"MoveUp({entryId})", () => Engine.MoveBy(entryId, -1));

    public Task MoveDown(long entryId) => Do($"MoveDown({entryId})", () => Engine.MoveBy(entryId, 1));

    public Task Move(long entryId, int upcomingIndex) => Do($"Move({entryId}→{upcomingIndex})", () => Engine.Move(entryId, upcomingIndex));

    public Task Clear() => Do("Clear", Engine.Clear);

    public Task JumpTo(long entryId) => Do($"JumpTo({entryId})", () => Engine.JumpTo(entryId));

    public Task Next() => Do("Next", Engine.Next);

    public Task Previous() => Do("Previous", Engine.Previous);

    public Task SeekTo(long positionMs) => Do($"SeekTo({positionMs})", () => Engine.SeekTo(positionMs));

    public Task Play() => Do("Play", Engine.Play);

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

        public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds) =>
            trackIds.Distinct().ToDictionary(id => id, Track);

        public PlaybackTrack Track(long id) => new(id, $"Трек {id}", id.ToString(), ReleaseId: Releases.GetValueOrDefault(id, 7),
            Artist: "Исполнитель", Album: "Альбом", ArtworkHash: WithArtwork ? "art" + id : null, DurationMs: 240_000)
            { IsDownloadedWebm = DownloadedWebm.Contains(id) };

        public bool FileExists(string path) => !Missing.Contains(long.Parse(path));

        public Task RescanAsync() => Task.CompletedTask;
    }

    internal sealed class FakePlayer : IPlaybackPlayer, IPreviewPlayer
    {
        public PreviewItem? Preview { get; private set; }

        public void PlayPreview(PreviewItem item, long positionMs)
        {
            Preview = item;
            Items = [];
            CurrentIndex = -1;
            PositionMs = positionMs;
            IsPlaying = WantsPlayback = true;
        }

        public List<WindowItem> Items { get; private set; } = [];
        public int CurrentIndex { get; private set; } = -1;
        public long PositionMs { get; set; }
        public long? DurationMs => 240_000;
        public bool IsPlaying { get; set; }
        public bool WantsPlayback { get; private set; }
        public bool LoudnessAvailable { get; set; } = true;

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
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
        public void Play() => IsPlaying = WantsPlayback = Items.Count > 0;
        public void SetRepeatOne(bool enabled) { }
        public void SetPauseAtEnd(bool enabled) { }
        public void SetVolume(float volume) { }
        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) { }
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
        public Task CreateAsync(string name, IReadOnlyList<long> trackIds)
        {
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
    public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds) =>
        Task.FromResult(catalogue.GetTracks(trackIds));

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

    public Dictionary<long, long> Artists { get; } = [];

    public Dictionary<long, LyricsText> Lyrics { get; } = [];

    public event EventHandler? LyricsChanged;

    public Task<TrackFileDetails?> GetDetailsAsync(long trackId) => Task.FromResult(Details.GetValueOrDefault(trackId));

    public Task<long?> GetArtistIdAsync(long trackId) => Task.FromResult(Artists.TryGetValue(trackId, out var id) ? id : (long?)null);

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

internal sealed class RecordingMenu : ITrackMenuPresenter
{
    public List<(long TrackId, TrackMenuContext Context)> Shown { get; } = [];

    public void Show(long trackId, TrackMenuContext context) => Shown.Add((trackId, context));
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

internal sealed class MemoryPlaylists(CoordinatorPlayback playback) : IPlaylistLookup
{
    public Task<long?> FindByNameAsync(string name)
    {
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
