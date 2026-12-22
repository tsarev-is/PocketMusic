using System.Collections.ObjectModel;
using PocketMusic.Core.Acquisition.Discography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources;
using PocketMusic.Search;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

public sealed partial class DownloadsViewModel
{
    private WishlistStore? _wishlistStore;
    private WishlistDownloads? _wishlistDownloads;
    private bool _findingAll;
    internal bool IsDownloadingAll { get; private set; }
    private int _wishlistRefresh;

    /// <summary>
    /// The switch «Перепроверять ночью» with the last pass, when the app has the nightly recheck.
    /// </summary>
    internal WishlistRecheckViewModel? Recheck { get; }

    internal bool IsFindingAll => _findingAll;

    /// <summary>
    /// Whether the track of a wish «Копия лучше» is in the collection below the target.
    /// </summary>
    internal bool IsOwnedBelowTarget(WishlistItem item) => _wishlistDownloads?.IsOwnedBelowTarget(item) == true;

    internal Task SetWishModeAsync(WishlistItem item, WishlistMode mode) =>
        _wishlistStore is { } store ? ChangeWishAsync(() => store.SetModeAsync(item.Id, mode)) : Task.CompletedTask;

    /// <summary>
    /// Reads the copies the owner chooses from for a track of «Желаемое».
    /// </summary>
    internal async Task<IReadOnlyList<WishlistOption>> WishOptionsAsync(WishlistItem item) =>
        _wishlistDownloads is { } downloads ? await downloads.OptionsAsync(item).ConfigureAwait(true) : [];

    internal async Task<string?> DownloadWishOptionAsync(WishlistItem item, WishlistOption option)
    {
        if (_wishlistDownloads is not { } downloads)
            return null;
        try
        {
            return OnlineSearchTexts.WishlistNotice(await downloads.DownloadOptionAsync(item, option).ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(exception, "A chosen wishlist copy could not be queued.");
            return OnlineSearchTexts.Unreachable;
        }
    }

    /// <summary>
    /// Reads the copies of an album with an edition the owner chooses from: each lacks some tracks.
    /// </summary>
    internal async Task<IReadOnlyList<AlbumCandidate>> AlbumWishOptionsAsync(WishlistItem item) =>
        _wishlistDownloads is { } downloads ? await downloads.AlbumOptionsAsync(item).ConfigureAwait(true) : [];

    internal async Task<string?> DownloadAlbumWishOptionAsync(WishlistItem item, AlbumCandidate copy)
    {
        if (_wishlistDownloads is not { } downloads)
            return null;
        try
        {
            return OnlineSearchTexts.WishlistNotice(await downloads.DownloadAlbumOptionAsync(item, copy).ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(exception, "A chosen album copy could not be queued.");
            return OnlineSearchTexts.Unreachable;
        }
    }

    internal Task RejectWishOptionsAsync(WishlistItem item) =>
        _wishlistDownloads is { } downloads ? ChangeWishAsync(() => downloads.RejectOptionsAsync(item)) : Task.CompletedTask;

    private async Task ChangeWishAsync(Func<Task> change)
    {
        try
        {
            await change().ConfigureAwait(true);
            await LoadWishlistAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(exception, "A wishlist item could not be changed.");
        }
    }
    internal bool IsFinding(WishlistItem item) => _wishlistDownloads?.IsFinding(item) == true;

    /// <summary>
    /// The items of the segment «Желаемое», the newest first.
    /// </summary>
    public IReadOnlyList<WishlistItem> WishlistItems { get; private set; } = [];

    /// <summary>
    /// The rows of «Желаемое». A change of one wish changes only its row.
    /// </summary>
    public ObservableCollection<WishRow> WishRows { get; } = [];

    private void RaiseWishlist()
    {
        RefreshWishRows();
        OnPropertyChanged(nameof(WishlistItems));
    }

    internal void RefreshWishRows()
    {
        var now = DateTimeOffset.Now;
        var listed = WishlistItems.Select(item => item.Id).ToHashSet();
        for (var i = WishRows.Count - 1; i >= 0; i--)
        {
            if (!listed.Contains(WishRows[i].Item.Id))
                WishRows.RemoveAt(i);
        }

        var known = WishRows.ToDictionary(row => row.Item.Id);
        for (var i = 0; i < WishlistItems.Count; i++)
        {
            var item = WishlistItems[i];
            if (!known.TryGetValue(item.Id, out var row))
            {
                row = new WishRow(item);
                WishRows.Insert(i, row);
            }
            else if (!ReferenceEquals(WishRows[i], row))
                WishRows.Move(WishRows.IndexOf(row), i);
            row.Update(item, IsFinding(item), IsOwnedBelowTarget(item), now);
        }
    }

    internal void AttachWishlist(WishlistStore? store, WishlistDownloads? downloads)
    {
        _wishlistStore = store;
        _wishlistDownloads = downloads;
        if (store is null)
        {
            return;
        }

        store.Changed += OnWishlistChanged;
        if (downloads is not null)
            downloads.SearchActivityChanged += OnWishlistSearchActivity;
        _ = LoadWishlistAsync();
    }

    private void OnWishlistChanged() => UiThread.Run(() => _ = LoadWishlistAsync());

    private void OnWishlistSearchActivity() => UiThread.Run(() => RaiseWishlist());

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
                RaiseWishlist();
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The wishlist could not be read.");
        }
    }

    internal async Task FindWishlistAsync(WishlistItem item)
    {
        if (_wishlistDownloads is not { } downloads)
            return;
        try
        {
            await downloads.FindAsync(item).ConfigureAwait(true);
            await LoadWishlistAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(ex, "Wishlist copies could not be saved.");
        }
    }

    internal async Task FindAllWishlistAsync()
    {
        if (_findingAll)
            return;
        _findingAll = true;
        RaiseWishlist();
        try
        {
            foreach (var item in WishlistItems)
                await FindWishlistAsync(item).ConfigureAwait(true);
        }
        finally
        {
            _findingAll = false;
            RaiseWishlist();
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
        RaiseWishlist();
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
            RaiseWishlist();
        }

        var summary = new List<string> { Loc.Format(Strings.Wishlist_QueuedCount, started) };
        if (noSpace > 0)
            summary.Add(Loc.Format(Strings.Wishlist_NoSpaceCount, noSpace));
        if (failed > 0)
            summary.Add(Loc.Format(Strings.Wishlist_FailedCount, failed));
        return string.Join(" · ", summary);
    }

    internal async Task UndoRemoveWishlistAsync(WishlistItem item)
    {
        if (_wishlistStore is not { } store)
            return;
        try
        {
            if (await store.RestoreAsync(item).ConfigureAwait(true))
                await LoadWishlistAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(exception, "The removed wishlist item could not be restored.");
        }
    }

    /// <summary>
    /// Reads the edition choices found for an album wish.
    /// </summary>
    internal async Task<IReadOnlyList<DiscographyEdition>> AlbumWishChoicesAsync(WishlistItem item) =>
        _wishlistDownloads is { } downloads ? await downloads.AlbumChoicesAsync(item) : [];

    /// <summary>
    /// Queues the album edition the listener selected for the wish.
    /// </summary>
    internal async Task<string?> DownloadAlbumWishChoiceAsync(WishlistItem item, string edition)
    {
        if (_wishlistDownloads is not { } downloads)
            return null;
        try
        {
            return OnlineSearchTexts.WishlistNotice(await downloads.DownloadAlbumChoiceAsync(item, edition));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or SourceSearchException)
        {
            _logger.LogWarning(exception, "A selected wishlist album could not be queued.");
            return OnlineSearchTexts.Unreachable;
        }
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
            var outcome = await downloads.DownloadFoundAsync(item, allowChoice: true).ConfigureAwait(true);
            return OnlineSearchTexts.WishlistNotice(outcome);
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
    /// The item as it was when it was removed, for <see cref="UndoRemoveWishlistAsync"/>; <see langword="null"/> when nothing was removed.
    /// </returns>
    public async Task<WishlistItem?> RemoveWishlistAsync(WishlistItem item)
    {
        WishlistItem? removed = null;
        if (_wishlistStore is { } store)
            await ActAsync(async () => removed = await store.RemoveAsync(item.Id).ConfigureAwait(true)).ConfigureAwait(true);
        return removed;
    }
}
