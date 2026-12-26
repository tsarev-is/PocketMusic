using Android.OS;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using MediaLibrarySession = AndroidX.Media3.Session.MediaLibraryService.MediaLibrarySession;

namespace PocketMusic.Android.Playback;

/// <summary>
/// What the media session shows beside the track: the buttons of the notification and of Android Auto, with the ♥, and the news that the
/// open lists of the car have changed. Lives on the main thread; what changes in the app is posted to it.
/// </summary>
internal sealed class SessionPresentation : IDisposable
{
    private const long TreePauseMs = 1000;

    private readonly MediaLibrarySession _session;
    private readonly LibraryCallback _callback;
    private readonly Handler _handler;
    private readonly Action<Action> _post;
    private readonly Action _redraw;
    private readonly CancellationToken _lifetime;
    private readonly ILogger _log;
    private readonly CarHeart _heart;
    private readonly IFavoritesService _favorites;
    private readonly LibraryEvents _library;
    private readonly IContinueProvider _continue;
    private readonly EditionStore _editions;
    private readonly PlaylistService _playlists;
    private readonly TasteReactions _reactions;
    private readonly INetworkPlayback _networkTracks;
    private readonly DownloadJobStore _downloads;

    // One object for the life of the service: a new one that waits in the queue of the looper is known only to Java, and every collection of
    // the .NET heap that meets it starts a collection of the Java heap, which the screen waits for.
    private readonly Java.Lang.Runnable _treeRefresh;
    private bool _treeRefreshScheduled;

    // What the session has now; null when it is to be told again.
    private CarButtons? _buttons;
    private bool _episodeButtons;

    /// <summary>
    /// Follows the app until it is disposed.
    /// </summary>
    /// <param name="session">
    /// The media session.
    /// </param>
    /// <param name="callback">
    /// Knows which lists are open.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="handler">
    /// The main thread.
    /// </param>
    /// <param name="post">
    /// Runs an action on the main thread, unless the service has ended by then.
    /// </param>
    /// <param name="redraw">
    /// Shows the state again after the ♥ has changed.
    /// </param>
    /// <param name="lifetime">
    /// Ends with the service.
    /// </param>
    /// <param name="log">
    /// The log of the service.
    /// </param>
    public SessionPresentation(MediaLibrarySession session, LibraryCallback callback, IServiceProvider services, Handler handler,
        Action<Action> post, Action redraw, CancellationToken lifetime, ILogger log)
    {
        (_session, _callback, _handler, _post, _redraw, _lifetime, _log) = (session, callback, handler, post, redraw, lifetime, log);
        _favorites = services.GetRequiredService<IFavoritesService>();
        _library = services.GetRequiredService<LibraryEvents>();
        _continue = services.GetRequiredService<IContinueProvider>();
        _editions = services.GetRequiredService<EditionStore>();
        _playlists = services.GetRequiredService<PlaylistService>();
        _reactions = services.GetRequiredService<TasteReactions>();
        _networkTracks = services.GetRequiredService<INetworkPlayback>();
        _downloads = services.GetRequiredService<DownloadJobStore>();
        _heart = new(_favorites);
        _treeRefresh = new(RefreshTree);
        _favorites.Changed += OnFavorites;
        _library.Changed += OnLibrary;
        _continue.Changed += OnContinue;
        _editions.Changed += RefreshLists;
        _playlists.Changed += RefreshLists;
        _reactions.Changed += RefreshLists;
        _networkTracks.Changed += RefreshLists;
        _downloads.NetworkTrackAdopted += OnNetworkTrackAdopted;
        _ = LoadFavoritesAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _handler.RemoveCallbacks(_treeRefresh);
        _favorites.Changed -= OnFavorites;
        _library.Changed -= OnLibrary;
        _continue.Changed -= OnContinue;
        _editions.Changed -= RefreshLists;
        _playlists.Changed -= RefreshLists;
        _reactions.Changed -= RefreshLists;
        _networkTracks.Changed -= RefreshLists;
        _downloads.NetworkTrackAdopted -= OnNetworkTrackAdopted;
        _treeRefresh.Dispose();
    }

    /// <summary>
    /// The buttons of a state.
    /// </summary>
    /// <param name="state">
    /// What plays, here or on the chosen device.
    /// </param>
    /// <returns>
    /// The buttons of the track; <see langword="null"/> for an episode.
    /// </returns>
    public CarButtons? ButtonsOf(PlaybackState state) => state.Episode is null ? _heart.Show(state) : null;

    /// <summary>
    /// Gives the session the buttons of a state, if it has others.
    /// </summary>
    /// <param name="state">
    /// What plays, here or on the chosen device.
    /// </param>
    /// <param name="shown">
    /// Its buttons, as <see cref="ButtonsOf"/> gives them.
    /// </param>
    public void Show(PlaybackState state, CarButtons? shown)
    {
        if (shown is not { } buttons)
        {
            if (!_episodeButtons)
            {
                _episodeButtons = true;
                _buttons = null;
                SessionButtons.Episode(_session, CarTexts.Back15, CarTexts.Forward30);
            }

            return;
        }

        _episodeButtons = false;
        if (_buttons == buttons)
            return;
        _buttons = buttons;
        if (!buttons.CanChangeModes)
        {
            SessionButtons.Clear(_session);
            return;
        }

        SessionButtons.Show(_session, buttons.CanLike, buttons.Liked, buttons.Liked ? CarTexts.Unlike : CarTexts.Like,
            buttons.Shuffle, buttons.Shuffle ? CarTexts.ShuffleOff : CarTexts.ShuffleOn,
            (int)buttons.Repeat, state.Queue.NextRepeat() switch
            {
                RepeatMode.All => CarTexts.RepeatAll,
                RepeatMode.One => CarTexts.RepeatOne,
                _ => CarTexts.RepeatOff,
            });
    }

    /// <summary>
    /// The session has another player or the interface another language: the next <see cref="Show"/> tells the buttons again.
    /// </summary>
    public void Forget() => (_buttons, _episodeButtons) = (null, false);

    /// <summary>
    /// Presses the ♥.
    /// </summary>
    /// <param name="state">
    /// What plays.
    /// </param>
    /// <returns>
    /// A task that completes when the change is saved.
    /// </returns>
    public Task PressHeartAsync(PlaybackState state) => _heart.PressAsync(state, _lifetime);

    /// <summary>
    /// Tells the car that its lists have changed. A scan or a download changes the library many times a second: the car hears of it at most
    /// once a second.
    /// </summary>
    public void RefreshLists() => _post(() =>
    {
        if (_treeRefreshScheduled)
            return;
        _treeRefreshScheduled = true;
        _handler.PostDelayed(_treeRefresh, TreePauseMs);
    });

    private void RefreshTree()
    {
        _treeRefreshScheduled = false;
        // Only a browser that has the list open hears of it. The number of items is not known without reading the list.
        foreach (var list in _callback.OpenLists)
            _session.NotifyChildrenChanged(list, int.MaxValue, null);
    }

    private async Task LoadFavoritesAsync()
    {
        try
        {
            await _heart.LoadAsync(_lifetime).ConfigureAwait(false);
            _post(_redraw);
            // The library is open now: lists that could not be read before are asked for again.
            RefreshLists();
        }
        catch (System.OperationCanceledException)
        {
            // The service ended.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning(exception, "Liked could not be read for the media session.");
        }
    }

    private void OnFavorites(object? sender, EventArgs args)
    {
        if (!_heart.IsKnown)
            _ = LoadFavoritesAsync();
        _post(_redraw);
        RefreshLists();
    }

    private void OnLibrary(object? sender, LibraryChange change) => RefreshLists();

    private void OnContinue(object? sender, IReadOnlyList<ContinueItem> items) => RefreshLists();

    private void OnNetworkTrackAdopted(long from, long to) => RefreshLists();
}
