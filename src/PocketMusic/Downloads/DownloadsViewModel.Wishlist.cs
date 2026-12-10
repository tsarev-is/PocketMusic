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
            WishlistItems = await store.ListAsync().ConfigureAwait(true);
            OnPropertyChanged(nameof(WishlistItems));
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The wishlist could not be read.");
        }
    }

    /// <summary>
    /// Finds a copy of an item and downloads it (an explicit action of the owner).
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
            return await downloads.DownloadAsync(item).ConfigureAwait(true) switch
            {
                WishlistOutcome.NoSource => OnlineSearchTexts.WishlistNoSource,
                WishlistOutcome.NeedsChoice => OnlineSearchTexts.WishlistNeedsChoice,
                _ => null,
            };
        }
        catch (SourceSearchException)
        {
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
