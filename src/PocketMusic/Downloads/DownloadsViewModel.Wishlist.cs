using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources;
using PocketMusic.Search;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

public sealed partial class DownloadsViewModel
{
    private WishlistStore? _wishlistStore;
    private WishlistDownloads? _wishlistDownloads;
    private readonly HashSet<long> _findingWishlist = [];
    private bool _findingAll;
    internal bool IsDownloadingAll { get; private set; }
    private int _wishlistRefresh;

    internal bool IsFindingAll => _findingAll;
    internal bool IsFinding(WishlistItem item) => _findingWishlist.Contains(item.Id);

    /// <summary>
    /// The items of the segment «Желаемое», the newest first.
    /// </summary>
    public IReadOnlyList<WishlistItem> WishlistItems { get; private set; } = [];

    /// <summary>
    /// <see langword="true"/> when the segment «Желаемое» keeps a list.
    /// </summary>
    public bool HasWishlist => _wishlistStore is not null;

    internal void AttachWishlist(WishlistStore? store, WishlistDownloads? downloads)
    {
        _wishlistStore = store;
        _wishlistDownloads = downloads;
        if (store is null)
        {
            return;
        }

        store.Changed += () => UiThread.Run(() => _ = LoadWishlistAsync());
        _ = LoadWishlistAsync();
    }

    /// <summary>
    /// Reads the list of the wishlist.
    /// </summary>
    /// <returns>
    /// A task that completes when the list is read.
    /// </returns>
    public async Task LoadWishlistAsync()
    {
        if (_wishlistStore is not { } store)
        {
            return;
        }

        try
        {
            var revision = ++_wishlistRefresh;
            var items = await store.ListAsync().ConfigureAwait(true);
            if (_wishlistRefresh == revision)
            {
                WishlistItems = items;
                OnPropertyChanged(nameof(WishlistItems));
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The wishlist could not be read.");
        }
    }

    internal async Task FindWishlistAsync(WishlistItem item)
    {
        if (_wishlistDownloads is not { } downloads || !_findingWishlist.Add(item.Id))
            return;
        OnPropertyChanged(nameof(WishlistItems));
        try
        {
            await downloads.FindAsync(item).ConfigureAwait(true);
            await LoadWishlistAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(ex, "Wishlist copies could not be saved.");
        }
        finally
        {
            _findingWishlist.Remove(item.Id);
            OnPropertyChanged(nameof(WishlistItems));
        }
    }

    internal async Task FindAllWishlistAsync()
    {
        if (_findingAll)
            return;
        _findingAll = true;
        OnPropertyChanged(nameof(WishlistItems));
        try
        {
            foreach (var item in WishlistItems)
                await FindWishlistAsync(item).ConfigureAwait(true);
        }
        finally
        {
            _findingAll = false;
            OnPropertyChanged(nameof(WishlistItems));
        }
    }

    internal async Task<string?> DownloadAllWishlistAsync()
    {
        if (_wishlistDownloads is not { } downloads || IsDownloadingAll)
            return null;

        var started = 0;
        var noSpace = 0;
        var failed = 0;
        IsDownloadingAll = true;
        OnPropertyChanged(nameof(WishlistItems));
        try
        {
            foreach (var item in WishlistItems.Where(i => i.SearchState == WishlistSearchState.Found))
            {
                try
                {
                    switch (await downloads.DownloadFoundAsync(item).ConfigureAwait(true))
                    {
                        case WishlistOutcome.Started: started++; break;
                        case WishlistOutcome.NoSpace: noSpace++; break;
                        default: failed++; break;
                    }
                }
                catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or SourceSearchException)
                {
                    _logger.LogWarning(ex, "A wishlist download could not be queued.");
                    failed++;
                }
            }
        }
        finally
        {
            IsDownloadingAll = false;
            OnPropertyChanged(nameof(WishlistItems));
        }

        var summary = new List<string> { $"В очереди: {started}" };
        if (noSpace > 0)
            summary.Add($"не хватает места: {noSpace}");
        if (failed > 0)
            summary.Add($"не удалось: {failed}");
        return string.Join(" · ", summary);
    }

    internal void UndoRemoveWishlist(WishlistItem item)
    {
        if (_wishlistStore is { } store)
            _ = store.RestoreAsync(item);
    }

    /// <summary>
    /// Downloads a remembered copy of a wishlist item.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <returns>
    /// The text for the snackbar, or <see langword="null"/> when the download started.
    /// </returns>
    public async Task<string?> DownloadWishlistAsync(WishlistItem item)
    {
        if (_wishlistDownloads is not { } downloads)
        {
            return null;
        }

        try
        {
            return await downloads.DownloadFoundAsync(item, allowChoice: true).ConfigureAwait(true) switch
            {
                WishlistOutcome.NoSpace => "Не хватает места",
                WishlistOutcome.NoSource => OnlineSearchTexts.WishlistNoSource,
                WishlistOutcome.NeedsChoice => OnlineSearchTexts.WishlistNeedsChoice,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or SourceSearchException)
        {
            _logger.LogWarning(ex, "A wishlist download could not be queued.");
            return OnlineSearchTexts.Unreachable;
        }
    }

    /// <summary>
    /// Removes an item from the wishlist.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <returns>
    /// A task that completes when the item is removed.
    /// </returns>
    public async Task RemoveWishlistAsync(WishlistItem item)
    {
        if (_wishlistStore is { } store)
        {
            await store.RemoveAsync(item.Id).ConfigureAwait(true);
        }
    }
}
