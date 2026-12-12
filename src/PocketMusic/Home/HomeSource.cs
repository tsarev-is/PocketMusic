using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback.Journal;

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
    private readonly LibraryEvents _events;
    private readonly IArtworkProvider _artwork;
    private readonly LibraryDbWriter? _writer;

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
    /// <param name="events">
    /// Library changes.
    /// </param>
    /// <param name="artwork">
    /// Thumbnails.
    /// </param>
    /// <param name="writer">
    /// Readiness of the current library database.
    /// </param>
    public LibraryHomeSource(ShellQueries queries, IContinueProvider continueProvider, IFavoritesService favorites, LibraryEvents events,
        IArtworkProvider artwork, LibraryDbWriter? writer = null)
    {
        _queries = queries;
        _continue = continueProvider;
        _favorites = favorites;
        _events = events;
        _artwork = artwork;
        _writer = writer;
        _continue.Changed += OnContinueChanged;
        _favorites.Changed += OnChanged;
        _events.Changed += OnLibraryChanged;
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
        var favorites = await _favorites.GetFavoriteTracksAsync().ConfigureAwait(false);
        return new(await count.ConfigureAwait(false), await resume.ConfigureAwait(false), await recent.ConfigureAwait(false), favorites.Count)
        { HasPlayable = await playable.ConfigureAwait(false) };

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
    public void Dispose()
    {
        _continue.Changed -= OnContinueChanged;
        _favorites.Changed -= OnChanged;
        _events.Changed -= OnLibraryChanged;
    }

    private void OnContinueChanged(object? sender, IReadOnlyList<ContinueItem> e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnLibraryChanged(object? sender, LibraryChange e) => Changed?.Invoke(this, EventArgs.Empty);
}
