using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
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
    public LibraryHomeSource(ShellQueries queries, IContinueProvider continueProvider, IFavoritesService favorites, LibraryEvents events,
        IArtworkProvider artwork)
    {
        _queries = queries;
        _continue = continueProvider;
        _favorites = favorites;
        _events = events;
        _artwork = artwork;
        _continue.Changed += OnContinueChanged;
        _favorites.Changed += OnChanged;
        _events.Changed += OnLibraryChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public async Task<HomeSnapshot> LoadAsync()
    {
        var count = await _queries.CountVisibleTracksAsync().ConfigureAwait(false);
        var recent = await _queries.GetRecentlyAddedAlbumsAsync(RecentLimit).ConfigureAwait(false);
        var resume = await _continue.GetRecentAsync(ContinueLimit).ConfigureAwait(false);
        await _favorites.EnsureLoadedAsync().ConfigureAwait(false);
        var favorites = await _favorites.GetFavoriteTracksAsync().ConfigureAwait(false);
        return new(count, resume.Take(ContinueLimit).ToList(), recent, favorites.Count);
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
