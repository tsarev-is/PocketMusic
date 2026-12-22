using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Health;

/// <summary>
/// "Find a better copy" of a track: the sheet with the live answers of the sources, «Скачать и заменить», «В желаемое», and the snackbars
/// «Копия заменена · Отменить» and «Альбом заменён · Отменить» once a replacement is done.
/// </summary>
public sealed class BetterCopyFlow
{
    private readonly BetterCopySearch _search;
    private readonly AlbumBetterCopy? _albums;
    private readonly SheetPresenter _sheets;
    private readonly SnackbarQueue _messages;
    private readonly WishlistStore _wishlist;
    private readonly FileSwapService _swaps;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger<BetterCopyFlow> _logger;

    /// <summary>
    /// Creates the flow and starts telling the replacements done.
    /// </summary>
    /// <param name="search">
    /// The search of candidates.
    /// </param>
    /// <param name="outcomes">
    /// The outcomes of the queued candidates.
    /// </param>
    /// <param name="sheets">
    /// The sheets of the shell.
    /// </param>
    /// <param name="messages">
    /// The snackbars.
    /// </param>
    /// <param name="wishlist">
    /// «Желаемое».
    /// </param>
    /// <param name="swaps">
    /// The replacements, for «Отменить».
    /// </param>
    /// <param name="services">
    /// The container, for the tabs.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="albums">
    /// The search of copies of whole albums.
    /// </param>
    public BetterCopyFlow(BetterCopySearch search, BetterCopyOutcomes outcomes, SheetPresenter sheets, SnackbarQueue messages, WishlistStore wishlist,
        FileSwapService swaps, IServiceProvider services, TimeProvider time, ILogger<BetterCopyFlow> logger, AlbumBetterCopy? albums = null)
    {
        _search = search;
        _albums = albums;
        _sheets = sheets;
        _messages = messages;
        _wishlist = wishlist;
        _swaps = swaps;
        _services = services;
        _time = time;
        _logger = logger;
        outcomes.Replaced += replaced => UiThread.Post(() => Replaced(replaced));
        outcomes.NotReplaced += copy => UiThread.Post(() => _messages.Show(new SnackbarMessage(HealthTexts.NotReplaced(copy),
            ActionLabel: OnlineSearchTexts.Open, Action: () => Open(DownloadSegment.Downloads))));
        outcomes.AlbumLost += () => UiThread.Post(() => _messages.Show(new SnackbarMessage(HealthTexts.AlbumLost)));
    }

    /// <summary>
    /// Opens the sheet of a track and searches while it is open.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the sheet is shown.
    /// </returns>
    public async Task OpenAsync(long trackId)
    {
        TrackCopyFacts? track;
        try
        {
            track = await _search.ReadTrackAsync(trackId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The track {Track} could not be read for Find a better copy.", trackId);
            track = null;
        }

        UiThread.Post(() =>
        {
            if (track is null)
            {
                _messages.Show(new SnackbarMessage(HealthTexts.Failed));
                return;
            }

            Show(track);
        });
    }

    /// <summary>
    /// Runs the search of one open sheet.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="update">
    /// Shows a state, on the UI thread.
    /// </param>
    /// <param name="copies">
    /// Takes the copies of the rows, keyed as the candidates.
    /// </param>
    /// <param name="token">
    /// Closing the sheet.
    /// </param>
    /// <returns>
    /// A task that completes when the sources answered or the sheet closed.
    /// </returns>
    internal async Task RunAsync(TrackCopyFacts track, Action<BetterCopyView> update, Action<IReadOnlyDictionary<string, NormalizedCopy>> copies,
        CancellationToken token)
    {
        try
        {
            await foreach (var snapshot in _search.SearchAsync(track, token).ConfigureAwait(false))
            {
                copies(snapshot.Copies);
                var view = new BetterCopyView(track.Title, snapshot.Choices, snapshot.Searching, snapshot.Offline) { Sources = snapshot.Sources };
                UiThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        update(view);
                    }
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The search of a better copy of track {Track} failed.", track.TrackId);
            UiThread.Post(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    update(new BetterCopyView(track.Title, Empty, Offline: true));
                }
            });
        }
    }

    private static BetterCopyChoices Empty => new(BetterCopyState.NoneBetter, [], [], []);

    private void Show(TrackCopyFacts track)
    {
        IReadOnlyDictionary<string, NormalizedCopy> copies = new Dictionary<string, NormalizedCopy>();
        ShowSheet(track.Title, (update, token) => RunAsync(track, update, found => copies = found, token),
            choice => copies.TryGetValue(choice.Candidate.Ref.Key, out var copy) ? Nullable(_search.ReplaceAsync(track, choice, copy)) : Task.FromResult<BetterCopyStart?>(null),
            () => _wishlist.AddAsync(new WishlistItem(0, "library", track.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                null, track.Title, track.Artists.FirstOrDefault(), track.Album, track.DurationMs, _time.GetUtcNow())));
    }

    /// <summary>
    /// Opens the sheet of an album: only copies with every track of it are offered, and the album is replaced whole.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes when the sheet is shown.
    /// </returns>
    public async Task OpenAlbumAsync(long releaseId)
    {
        if (_albums is null)
        {
            return;
        }

        AlbumCopyFacts? album;
        try
        {
            album = await _albums.ReadAlbumAsync(releaseId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The album {Release} could not be read for Find a better copy.", releaseId);
            album = null;
        }

        UiThread.Post(() =>
        {
            if (album is null)
            {
                _messages.Show(new SnackbarMessage(HealthTexts.Failed));
                return;
            }

            AlbumCopyChoices? searched = null;
            ShowSheet(album.Title, async (update, token) =>
            {
                BetterCopyView view;
                try
                {
                    var found = await _albums.SearchAsync(album, token).ConfigureAwait(false);
                    searched = found;
                    view = new BetterCopyView(album.Title, found.Choices, Offline: found.Prepared?.SearchFailed == true && found.Choices.Offered.Count == 0);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogWarning(exception, "The copies of album {Release} could not be found.", releaseId);
                    view = new BetterCopyView(album.Title, Empty, Offline: true);
                }

                UiThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        update(view);
                    }
                });
            },
            choice => searched is { } ready ? Nullable(_albums.ReplaceAsync(album, ready, choice)) : Task.FromResult<BetterCopyStart?>(null),
            () => _wishlist.AddAsync(WishlistItem.ForEdition(album.Edition)));
        });
    }

    // The sheet of a track or an album: its search runs while it is open and starts again on «Повторить».
    private void ShowSheet(string title, Func<Action<BetterCopyView>, CancellationToken, Task> run, Func<CopyChoice, Task<BetterCopyStart?>> replace,
        Func<Task<bool>> wish)
    {
        var cancel = new CancellationTokenSource();
        BottomSheet? sheet = null;
        var replacing = false;
        var gone = false;

        void Close()
        {
            if (sheet is not null && _sheets.Host?.Current == sheet)
            {
                _sheets.Host.TryCloseTop();
            }
        }

        void Start()
        {
            if (gone)
            {
                return;
            }

            cancel.Cancel();
            cancel.Dispose();
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            (sheet?.Body.Content as BetterCopyBody)?.Update(new BetterCopyView(title, Empty, Searching: true));
            _ = run(view => (sheet?.Body.Content as BetterCopyBody)?.Update(view), token);
        }

        async Task ReplaceAsync(CopyChoice choice)
        {
            if (replacing)
            {
                return;
            }

            replacing = true;
            try
            {
                if (await replace(choice).ConfigureAwait(true) is not { } start)
                {
                    return;
                }

                _messages.Show(start switch
                {
                    BetterCopyStart.Queued or BetterCopyStart.AlreadyQueued => new SnackbarMessage(
                        start == BetterCopyStart.Queued ? HealthTexts.ReplaceQueued : HealthTexts.ReplaceAlreadyQueued,
                        ActionLabel: OnlineSearchTexts.Open, Action: () => Open(DownloadSegment.Downloads)),
                    BetterCopyStart.NoAccess => new SnackbarMessage(HealthTexts.ReplaceNoAccess),
                    _ => new SnackbarMessage(HealthTexts.ReplaceChanged),
                });
                if (start is not BetterCopyStart.NoAccess)
                {
                    Close();
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The better copy of {Title} could not be queued.", title);
                _messages.Show(new SnackbarMessage(HealthTexts.Failed));
            }
            finally
            {
                replacing = false;
            }
        }

        async Task WishAsync()
        {
            try
            {
                var added = await wish().ConfigureAwait(true);
                _messages.Show(new SnackbarMessage(added ? OnlineSearchTexts.AddedToWishlist : OnlineSearchTexts.AlreadyInWishlist,
                    ActionLabel: OnlineSearchTexts.Open, Action: () => Open(DownloadSegment.Wishlist)));
                Close();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "{Title} could not be put into the wishlist.", title);
                _messages.Show(new SnackbarMessage(HealthTexts.Failed));
            }
        }

        sheet = BetterCopySheet.Create(new BetterCopyView(title, Empty, Searching: true), choice => _ = ReplaceAsync(choice), () => _ = WishAsync(), Start);
        var host = _sheets.Host;
        if (host is null || !_sheets.Show(sheet))
        {
            cancel.Dispose();
            return;
        }

        // The search ends with the sheet: closed by the owner, or detached with its host when Android recreates the activity (the host of
        // the new activity raises no «Closed» for it). Only the host that showed the sheet is let go.
        void End()
        {
            if (gone)
            {
                return;
            }

            gone = true;
            host.Closed -= Closed;
            cancel.Cancel();
            cancel.Dispose();
        }

        void Closed(BottomSheet closed)
        {
            if (closed == sheet)
            {
                End();
            }
        }

        host.Closed += Closed;
        sheet.DetachedFromVisualTree += (_, _) => End();
        Start();
    }

    private static async Task<BetterCopyStart?> Nullable(Task<BetterCopyStart> start) => await start.ConfigureAwait(true);

    private void Replaced(CopyReplaced replaced) =>
        _messages.Show(new SnackbarMessage(replaced.Album ? HealthTexts.TracksReplaced(replaced.Tracks) : HealthTexts.CopyReplaced, new SwapUndo(this, replaced.SwapId)));

    private void Open(DownloadSegment segment) => _services.GetService<INavigator>()?.Open(new DownloadsRef(segment));

    private sealed class SwapUndo(BetterCopyFlow flow, long id) : IUndoableOperation
    {
        public void Undo() => _ = Task.Run(async () =>
        {
            try
            {
                var result = await flow._swaps.UndoAsync(id).ConfigureAwait(false);
                UiThread.Post(() => flow._messages.Show(new SnackbarMessage(result.Switched ? Strings.SettingsRestored : FileSwapTexts.UndoUnavailable(result))));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                flow._logger.LogWarning(exception, "The replacement {Swap} could not be undone.", id);
                UiThread.Post(() => flow._messages.Show(new SnackbarMessage(HealthTexts.Failed)));
            }
        });
    }
}
