using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Home;

/// <summary>
/// What the home screen shows.
/// </summary>
/// <param name="TrackCount">
/// Visible tracks of the collection.
/// </param>
/// <param name="Continue">
/// Up to six objects with a saved place.
/// </param>
/// <param name="Recent">
/// Recently added albums.
/// </param>
/// <param name="FavoritesCount">
/// Tracks marked ♥.
/// </param>
public sealed record HomeSnapshot(long TrackCount, IReadOnlyList<ContinueItem> Continue, IReadOnlyList<RecentAlbum> Recent, int FavoritesCount)
{
    internal bool HasPlayable { get; init; } = TrackCount > 0;
    internal bool ContinuePending { get; init; }
    internal bool RecentPending { get; init; }

    /// <summary>
    /// Gets the shelf «Итоги»: the recap of the last month and of the year, while they are shown.
    /// </summary>
    public IReadOnlyList<RecapSummary> Recaps { get; init; } = [];

    internal static HomeSnapshot Loading { get; } = new(0, [], [], 0) { ContinuePending = true, RecentPending = true };
    /// <summary>
    /// Gets an empty home screen.
    /// </summary>
    public static HomeSnapshot Empty { get; } = new(0, [], [], 0);
}

/// <summary>
/// The data of the home screen.
/// </summary>
public interface IHomeSource
{
    /// <summary>
    /// Raised when the collection, «Продолжить» or the favorites change.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads the home screen.
    /// </summary>
    /// <returns>
    /// The snapshot.
    /// </returns>
    Task<HomeSnapshot> LoadAsync();

    /// <summary>
    /// Reads the sections and publishes any available startup sections while the remaining reads finish.
    /// </summary>
    /// <param name="sectionReady">
    /// Receives the sections that have finished loading.
    /// </param>
    /// <returns>
    /// The completed snapshot.
    /// </returns>
    Task<HomeSnapshot> LoadAsync(Action<HomeSnapshot> sectionReady) => LoadAsync();

    /// <summary>
    /// Plays an object from its saved place.
    /// </summary>
    /// <param name="target">
    /// The object.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the object is gone.
    /// </returns>
    Task<bool> ResumeAsync(ContinueObjectRef target);

    /// <summary>
    /// Finds the small thumbnail of a cover.
    /// </summary>
    /// <param name="artworkId">
    /// Artwork ID.
    /// </param>
    /// <returns>
    /// Path of the thumbnail, or <see langword="null"/>.
    /// </returns>
    Task<string?> GetThumbnailAsync(long artworkId);

    /// <summary>
    /// Follows the clock while the screen is open: what has had its days raises <see cref="Changed"/>.
    /// </summary>
    /// <returns>
    /// Ends the watch, or <see langword="null"/> when nothing depends on the time.
    /// </returns>
    IDisposable? WatchClock() => null;
}

/// <summary>
/// The home screen over the library, the listening journal and the favorites.
/// </summary>
public sealed class LibraryHomeSource : IHomeSource, IDisposable
{
    /// <summary>
    /// How many albums «Недавно добавлено» shows.
    /// </summary>
    public const int RecentLimit = 20;

    /// <summary>
    /// How many tiles «Продолжить» shows.
    /// </summary>
    public const int ContinueLimit = 6;

    private readonly ShellQueries _queries;
    private readonly IContinueProvider _continue;
    private readonly IFavoritesService _favorites;
    private readonly ILibraryListSource<ListRow> _favoriteTracks;
    private readonly LibraryEvents _events;
    private readonly IArtworkProvider _artwork;
    private readonly LibraryDbWriter? _writer;
    private readonly RecapStore? _recaps;
    private ContinueItem[]? _continueShown;

    /// <summary>
    /// Creates the source.
    /// </summary>
    /// <param name="queries">
    /// Library reads.
    /// </param>
    /// <param name="continueProvider">
    /// «Продолжить».
    /// </param>
    /// <param name="favorites">
    /// The favorites.
    /// </param>
    /// <param name="catalogue">
    /// The lists of the library, for the number of favorites.
    /// </param>
    /// <param name="events">
    /// Library changes.
    /// </param>
    /// <param name="artwork">
    /// Thumbnails.
    /// </param>
    /// <param name="writer">
    /// Readiness of the current library database.
    /// </param>
    /// <param name="recaps">
    /// The recaps of months and years.
    /// </param>
    public LibraryHomeSource(ShellQueries queries, IContinueProvider continueProvider, IFavoritesService favorites, LibraryCatalogue catalogue, LibraryEvents events,
        IArtworkProvider artwork, LibraryDbWriter? writer = null, RecapStore? recaps = null)
    {
        _queries = queries;
        _continue = continueProvider;
        _favorites = favorites;
        _favoriteTracks = catalogue.List(new(Section.Tracks, new(ListSort.Liked, true), Favorites: true));
        _events = events;
        _artwork = artwork;
        _writer = writer;
        _recaps = recaps;
        _continue.Changed += OnContinueChanged;
        _favorites.Changed += OnChanged;
        _events.Changed += OnLibraryChanged;
        if (_recaps is not null) _recaps.Changed += OnRecapsChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public Task<HomeSnapshot> LoadAsync() => ReadAsync(null);

    /// <inheritdoc />
    public Task<HomeSnapshot> LoadAsync(Action<HomeSnapshot> sectionReady) => ReadAsync(sectionReady);

    private async Task<HomeSnapshot> ReadAsync(Action<HomeSnapshot>? sectionReady)
    {
        if (_writer is not null) await _writer.Ready.ConfigureAwait(false);
        var count = _queries.CountVisibleTracksAsync();
        var playable = _queries.HasPlayableAsync();
        var recent = _queries.GetRecentlyAddedAlbumsAsync(RecentLimit);
        var resume = _continue.GetRecentAsync(ContinueLimit);
        if (sectionReady is not null)
        {
            await Task.WhenAny(recent, resume).ConfigureAwait(false);
            sectionReady(await SnapshotAsync().ConfigureAwait(false));
        }
        await Task.WhenAll(count, recent, resume, playable).ConfigureAwait(false);
        if (sectionReady is not null)
            sectionReady(await SnapshotAsync().ConfigureAwait(false));
        await _favorites.EnsureLoadedAsync().ConfigureAwait(false);
        var favorites = await _favoriteTracks.CountAsync().ConfigureAwait(false);
        var recaps = _recaps is null ? [] : await _recaps.ShelfAsync().ConfigureAwait(false);
        return new(await count.ConfigureAwait(false), await resume.ConfigureAwait(false), await recent.ConfigureAwait(false), favorites)
        { HasPlayable = await playable.ConfigureAwait(false), Recaps = recaps };

        async Task<HomeSnapshot> SnapshotAsync() => new(
            count.IsCompletedSuccessfully ? await count.ConfigureAwait(false) : 0,
            resume.IsCompletedSuccessfully ? await resume.ConfigureAwait(false) : [],
            recent.IsCompletedSuccessfully ? await recent.ConfigureAwait(false) : [], 0)
        {
            ContinuePending = !resume.IsCompletedSuccessfully,
            RecentPending = !recent.IsCompletedSuccessfully,
        };
    }

    /// <inheritdoc />
    public Task<bool> ResumeAsync(ContinueObjectRef target) => _continue.ResumeAsync(target);

    /// <inheritdoc />
    public Task<string?> GetThumbnailAsync(long artworkId) => _artwork.GetThumbnailAsync(artworkId, ThumbnailSizes.Small);

    /// <inheritdoc />
    public IDisposable? WatchClock() => _recaps?.WatchShelf();

    /// <inheritdoc />
    public void Dispose()
    {
        _continue.Changed -= OnContinueChanged;
        _favorites.Changed -= OnChanged;
        _events.Changed -= OnLibraryChanged;
        if (_recaps is not null) _recaps.Changed -= OnRecapsChanged;
    }

    // The position is saved every few seconds of playback and «Главная» does not show it: reading everything again for it
    // would redraw the screen, also in the middle of a scroll.
    private void OnContinueChanged(object? sender, IReadOnlyList<ContinueItem> e)
    {
        var visible = e.Select(item => item with { PositionMs = 0, Finished = false, UpdatedAtUtc = 0 }).ToArray();
        if (Interlocked.Exchange(ref _continueShown, visible) is { } before && before.SequenceEqual(visible)) return;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnRecapsChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private void OnLibraryChanged(object? sender, LibraryChange e) => Changed?.Invoke(this, EventArgs.Empty);
}
