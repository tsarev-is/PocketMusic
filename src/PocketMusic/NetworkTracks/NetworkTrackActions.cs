using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Recommendations;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.NetworkTracks;

/// <summary>
/// What the owner can do with a track outside the collection wherever it stands: ♥, «Скачать», its menu. Every screen shows the same state.
/// </summary>
public sealed class NetworkTrackActions : IDisposable
{
    private readonly NetworkTrackStore _tracks;
    private readonly NetworkTrackKeeper _keeper;
    private readonly DownloadJobStore _jobs;
    private readonly INetworkTrackAccess _access;
    private readonly IFavoritesService _favorites;
    private readonly WishlistStore _wishlist;
    private readonly INavigator _navigator;
    private readonly SnackbarQueue _messages;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkTrackActions> _logger;
    private readonly RecommendationActions? _recommendations;
    private readonly IHaptics? _haptics;
    private readonly INetworkPlayback? _network;
    private readonly Downloads.MobileDownloadPrompt? _mobile;
    private readonly Sharing.TrackShareActions? _share;
    private readonly ITrackInfoSource? _covers;
    private readonly SongAlbumFlow? _albums;
    private readonly Dictionary<long, int> _watched = [];
    private IReadOnlyDictionary<long, NetworkDownloadState> _states = new Dictionary<long, NetworkDownloadState>();
    private bool _reading, _again;
    private IReadOnlySet<long> _disliked = new HashSet<long>();
    private int _answerRead;

    /// <summary>
    /// Begins to follow the downloads, the hearts and the network.
    /// </summary>
    /// <param name="tracks">
    /// The tracks outside the collection.
    /// </param>
    /// <param name="keeper">
    /// Downloads them.
    /// </param>
    /// <param name="jobs">
    /// The downloads.
    /// </param>
    /// <param name="access">
    /// Tells whether they can play now.
    /// </param>
    /// <param name="favorites">
    /// The hearts.
    /// </param>
    /// <param name="wishlist">
    /// «Желаемое».
    /// </param>
    /// <param name="navigator">
    /// Opens the artist and the downloads.
    /// </param>
    /// <param name="messages">
    /// The snackbars.
    /// </param>
    /// <param name="clock">
    /// The time of a wish.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="recommendations">
    /// The reactions of the menu.
    /// </param>
    /// <param name="haptics">
    /// Confirms a ♥.
    /// </param>
    /// <param name="network">
    /// Asks for the address of a track the owner is about to start.
    /// </param>
    /// <param name="mobile">
    /// Asks about a download that waits for Wi-Fi.
    /// </param>
    /// <param name="share">
    /// «Поделиться» of the menu.
    /// </param>
    /// <param name="covers">
    /// The picture of the menu.
    /// </param>
    public NetworkTrackActions(NetworkTrackStore tracks, NetworkTrackKeeper keeper, DownloadJobStore jobs, INetworkTrackAccess access, IFavoritesService favorites,
        WishlistStore wishlist, INavigator navigator, SnackbarQueue messages, TimeProvider clock, ILogger<NetworkTrackActions> logger,
        RecommendationActions? recommendations = null, IHaptics? haptics = null, INetworkPlayback? network = null,
        Downloads.MobileDownloadPrompt? mobile = null, Sharing.TrackShareActions? share = null, ITrackInfoSource? covers = null,
        SongAlbumFlow? albums = null)
    {
        (_share, _covers, _albums) = (share, covers, albums);
        (_tracks, _keeper, _jobs, _access, _favorites, _wishlist) = (tracks, keeper, jobs, access, favorites, wishlist);
        (_navigator, _messages, _clock, _logger, _recommendations, _haptics, _network, _mobile) = (navigator, messages, clock, logger, recommendations, haptics, network, mobile);
        _access.Changed += OnAccess;
        _favorites.Changed += OnFavorites;
        _jobs.Changed += OnJobs;
        _jobs.NetworkTrackAdopted += OnAdopted;
        if (recommendations is not null)
        {
            recommendations.Reactions.Changed += OnReactions;
            recommendations.Reactions.AnswersChanged += OnAnswers;
        }
    }

    /// <summary>
    /// Raised on the UI thread when a row may look different.
    /// </summary>
    internal event Action? Changed;

    /// <summary>
    /// Raised on the UI thread when an open list has to be read again: a download has become a track of the collection, or the owner has answered
    /// about a track.
    /// </summary>
    internal event Action? Moved;

    /// <summary>
    /// What keeps the tracks from playing now.
    /// </summary>
    internal NetworkTrackRefusal Refusal => _access.Refusal;

    /// <summary>
    /// Whether the whole stream of a track is here, so it plays without a network.
    /// </summary>
    /// <param name="networkId">
    /// The stable ID.
    /// </param>
    internal bool IsReady(string networkId) => _network?.IsWhole(networkId) == true;

    /// <summary>
    /// The last reading of the downloads, for the tests.
    /// </summary>
    internal Task Reading { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The last action, for the tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The last reading of a track the owner touched, for the tests.
    /// </summary>
    internal Task Intending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The latest reading of the answers, for tests.
    /// </summary>
    internal Task Answering { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Whether «Не рекомендовать такое» can be answered here.
    /// </summary>
    internal bool CanAnswer => _recommendations is not null;

    /// <summary>
    /// Whether the app must not recommend a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> after the answer of the owner.
    /// </returns>
    internal bool IsDisliked(long trackId) => _disliked.Contains(trackId);

    /// <summary>
    /// What stands beside «Скачать» of a track. ♥ downloads it as well, so an empty heart would be the same button twice: it shows only when it
    /// is given, and until then the place belongs to «Не рекомендовать такое».
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the heart, <see langword="false"/> for the thumb down.
    /// </returns>
    internal bool ShowsHeart(long trackId) => !CanAnswer || IsFavorite(trackId) && !IsDisliked(trackId);

    /// <summary>
    /// «Не рекомендовать такое»: the app no longer suggests the track, and skips it when it plays. The same press again takes it back.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="surface">
    /// Where it was pressed.
    /// </param>
    /// <param name="host">
    /// Where the message can ask which artist to exclude.
    /// </param>
    internal void Dislike(long trackId, string surface, SheetHost? host)
    {
        if (_recommendations is { } recommendations)
            recommendations.Run(() => recommendations.DislikeAsync(trackId, surface, host));
    }

    /// <summary>
    /// The owner touched the row of a track or opened its menu: its address is asked for now, so that a press finds it. Nothing is asked
    /// when «Новое из сети» does not allow the current network.
    /// </summary>
    /// <param name="trackId">
    /// The negative number of the track.
    /// </param>
    internal void Intend(long trackId)
    {
        if (_network is not null && _access.Refusal == NetworkTrackRefusal.None)
        {
            Intending = IntendAsync(trackId);
        }
    }

    internal bool IsFavorite(long trackId) => _favorites.IsTrackFavorite(trackId);

    internal NetworkDownloadState StateOf(long trackId) => _states.GetValueOrDefault(trackId) ?? NetworkDownloadState.Idle;

    /// <summary>
    /// A row came onto a screen: its download is followed until <see cref="Leave"/>.
    /// </summary>
    internal void Watch(long trackId)
    {
        if (_watched.Count == 0)
            ReadAnswers();
        _watched[trackId] = _watched.GetValueOrDefault(trackId) + 1;
        Read();
    }

    internal void Leave(long trackId)
    {
        if (_watched.TryGetValue(trackId, out var count) && count > 1)
        {
            _watched[trackId] = count - 1;
        }
        else
        {
            _watched.Remove(trackId);
        }
    }

    /// <summary>
    /// Puts a ♥ on a track or takes it back. A ♥ keeps the track: the keeper downloads it.
    /// </summary>
    internal void ToggleFavorite(long trackId, string surface) => Run(async () =>
    {
        if ((await _favorites.ToggleAsync(trackId, surface)).IsFavorite)
        {
            _haptics?.Perform(Haptic.Confirm);
        }
    });

    /// <summary>
    /// «Скачать»; a download that is already under way opens the downloads instead.
    /// </summary>
    internal void Download(long trackId)
    {
        var state = StateOf(trackId);
        if (state is { Phase: NetworkPhase.Held, JobId: { } held } && _mobile is { } mobile)
        {
            Run(() => mobile.AskAsync(held));
            return;
        }

        if (state.Phase is NetworkPhase.Held or NetworkPhase.Choice or NetworkPhase.Blocked or NetworkPhase.Waiting or NetworkPhase.Downloading)
        {
            OpenDownloads(state.JobId);
            return;
        }

        Run(async () =>
        {
            var job = await _keeper.KeepAsync(trackId);
            Read();
            _messages.Show(job is null ? new(EditionTexts.AlreadyOwned)
                : new(EditionTexts.DownloadStarted, ActionLabel: OnlineSearchTexts.Open, Action: () => OpenDownloads(job)));
        });
    }

    private void OpenDownloads(long? job) => _navigator.Open(new Downloads.DownloadsRef(Downloads.DownloadSegment.Downloads, job));

    /// <summary>
    /// Opens the menu of a track.
    /// </summary>
    /// <param name="host">
    /// Where the sheet stands.
    /// </param>
    /// <param name="trackId">
    /// The negative number of the track.
    /// </param>
    /// <param name="surface">
    /// The list the reactions belong to.
    /// </param>
    /// <param name="why">
    /// The reason of the recommendation, when the row has one.
    /// </param>
    /// <param name="returnTo">
    /// Takes the focus when the menu closes.
    /// </param>
    /// <returns>
    /// A task that completes when the menu is open.
    /// </returns>
    internal async Task ShowMenuAsync(SheetHost host, long trackId, string surface, Control? returnTo = null)
    {
        if ((await _tracks.ReadAsync([trackId])).FirstOrDefault() is { } track)
        {
            Intend(track);
            var sheet = ActionMenu.Create(track.Title, track.Artist + ", " + NetworkTrackTexts.FromNetwork, null, await MenuAsync(host, track, surface, returnTo), host, _messages,
                Core.Presentation.ArtworkPlaceholders.ForTrack(trackId, null), art => NetworkThumbnail.Bind(art, _covers, NetworkCovers.KeyOf(track)));
            host.Show(sheet, returnTo);
        }
    }

    /// <summary>
    /// The actions of a track for a menu that has others too; none for a track that is gone. The player puts the answers to the track at the
    /// end of its menu by itself.
    /// </summary>
    internal async Task<IReadOnlyList<IEnumerable<MenuAction>>> MenuAsync(SheetHost host, long trackId, string surface, Control? returnTo = null, bool answers = true)
    {
        if ((await _tracks.ReadAsync([trackId])).FirstOrDefault() is not { } track)
        {
            return [];
        }

        Intend(track);
        return await MenuAsync(host, track, surface, returnTo, answers);
    }

    private async Task<IReadOnlyList<IEnumerable<MenuAction>>> MenuAsync(SheetHost host, NetworkTrack track, string surface, Control? returnTo, bool answers = true)
    {
        await _favorites.EnsureLoadedAsync();
        var trackId = track.TrackId;
        var liked = IsFavorite(trackId);
        List<IEnumerable<MenuAction>> groups =
        [
            [
                Item(LibraryLabels.Action(liked ? Core.Library.Ui.LibraryAction.Unlike : Core.Library.Ui.LibraryAction.Like), Icons.Favorite, () => ToggleFavorite(trackId, surface)),
                Item(NetworkTrackTexts.Download, Icons.Download, () => Download(trackId)),
                Item(NetworkTrackTexts.Wish, Icons.Add, () => Run(() => WishAsync(track))),
                .. _albums is { } albums ? [Item(ShellTexts.ToAlbum, Icons.Album, () => Run(() => albums.OpenOfTrackAsync(trackId)))] : Array.Empty<MenuAction>(),
                Item(ShellTexts.ToArtist, Icons.Person, () => OpenArtist(track)),
                .. _share is { } share ? [await share.ItemAsync(trackId)] : Array.Empty<MenuAction>(),
            ],
        ];
        if (answers && _recommendations is { } recommendations)
        {
            groups.Add(await recommendations.AnswerItemsAsync(host, trackId, surface, returnTo));
        }

        return groups;
    }

    /// <summary>
    /// Opens the artist of a track: the one of the collection, or the page of the network.
    /// </summary>
    internal void OpenArtist(long trackId) => Run(async () =>
    {
        if ((await _tracks.ReadAsync([trackId])).FirstOrDefault() is { } track)
        {
            OpenArtist(track);
        }
    });

    /// <inheritdoc />
    public void Dispose()
    {
        _access.Changed -= OnAccess;
        _favorites.Changed -= OnFavorites;
        _jobs.Changed -= OnJobs;
        _jobs.NetworkTrackAdopted -= OnAdopted;
        if (_recommendations is not null)
        {
            _recommendations.Reactions.Changed -= OnReactions;
            _recommendations.Reactions.AnswersChanged -= OnAnswers;
        }
    }

    private async Task IntendAsync(long trackId)
    {
        try
        {
            if ((await _tracks.ReadAsync([trackId])).FirstOrDefault() is { } track)
            {
                Intend(track);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogInformation("The address of a network track was not asked for ahead ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void Intend(NetworkTrack track)
    {
        if (_access.Refusal == NetworkTrackRefusal.None)
        {
            _network?.Intend(track.Id);
        }
    }

    private void OpenArtist(NetworkTrack track) => _navigator.Open(track.ArtistId is { } own ? new ArtistRef(own)
        : new NetworkArtistRef(string.Empty, track.Artist, Mbid: track.ArtistMbid));

    private async Task WishAsync(NetworkTrack track)
    {
        var copy = NetworkTrackKeeper.CopyOf(track);
        var added = await _wishlist.AddAsync(new WishlistItem(0, copy.Raw.Source, copy.Raw.Id, NetworkDownloads.UrlOf(copy.Raw), track.Title, track.Artist, track.Album,
            track.DurationMs > 0 ? track.DurationMs : null, _clock.GetUtcNow()));
        _messages.Show(new(added ? OnlineSearchTexts.AddedToWishlist : OnlineSearchTexts.AlreadyInWishlist, ActionLabel: OnlineSearchTexts.Open,
            Action: () => _navigator.Open(new Downloads.DownloadsRef(Downloads.DownloadSegment.Wishlist))));
    }

    /// <summary>
    /// Runs work of a screen with a track of the network; a failure is told with a snackbar.
    /// </summary>
    internal void Try(Func<Task> work) => Run(work);

    private static MenuAction Item(string label, string glyph, Action act) => new(label, glyph, () =>
    {
        act();
        return null;
    });

    private void Run(Func<Task> work) => Pending = RunAsync(work);

    private async Task RunAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "An action with a network track failed.");
            _messages.Show(new(EditionTexts.Failed));
        }
    }

    private void OnAccess() => UiThread.Run(() => Changed?.Invoke());

    private void OnFavorites(object? sender, EventArgs e) => UiThread.Run(() => Changed?.Invoke());

    private void OnAdopted(long from, long to) => UiThread.Run(() => Moved?.Invoke());

    private void OnAnswers() => UiThread.Run(ReadAnswers);

    private void OnReactions() => UiThread.Run(() => Moved?.Invoke());

    // One reading holds the answers to every track: they change by a press, not with the downloads.
    private void ReadAnswers()
    {
        if (_recommendations is not { } recommendations)
            return;
        Answering = ReadAnswersAsync(recommendations, ++_answerRead);
    }

    private async Task ReadAnswersAsync(RecommendationActions recommendations, int read)
    {
        try
        {
            var disliked = await recommendations.Reactions.DislikedAsync();
            UiThread.Run(() =>
            {
                if (read != _answerRead || _disliked.SetEquals(disliked))
                    return;
                _disliked = disliked;
                Changed?.Invoke();
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The answers about the tracks could not be read.");
        }
    }

    private void OnJobs() => UiThread.Run(Read);

    // The store reports many times a second while something downloads: one reading at a time, and only for the rows on a screen.
    private void Read()
    {
        if (_watched.Count == 0)
        {
            return;
        }

        if (_reading)
        {
            _again = true;
            return;
        }

        _reading = true;
        Reading = ReadAsync();
    }

    private async Task ReadAsync()
    {
        try
        {
            do
            {
                _again = false;
                var found = await _jobs.OfNetworkTracksAsync(_watched.Keys.ToArray());
                var states = found.ToDictionary(pair => pair.Key, pair => NetworkSearchActions.StateOf(pair.Value));
                if (states.Count != _states.Count || states.Any(pair => !pair.Value.Equals(_states.GetValueOrDefault(pair.Key))))
                {
                    _states = states;
                    Changed?.Invoke();
                }
            }
            while (_again);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads of network tracks could not be read.");
        }
        finally
        {
            _reading = false;
        }
    }
}
