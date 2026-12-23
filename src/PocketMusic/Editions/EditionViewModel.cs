using PocketMusic.Core.Analysis.Sound;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Editions;

/// <summary>
/// An edition of a generated list: the current one, or a given one.
/// </summary>
/// <param name="Generator">
/// The list (<see cref="EditionList.Generator"/>).
/// </param>
/// <param name="Slot">
/// The number of a mix, 0 for the others.
/// </param>
/// <param name="IssueId">
/// The edition of «Прошлый выпуск».
/// </param>
/// <param name="PlaylistId">
/// The tracks a queue was started from, for «Играет из».
/// </param>
public sealed record EditionRef(string Generator, int Slot = 0, long? IssueId = null, long? PlaylistId = null) : NavRef
{
    internal bool FromHome { get; init; }
}

/// <summary>
/// A row of the page. Equal rows look the same; the key stays with the place.
/// </summary>
internal abstract record EditionItem(string Key);

internal sealed record HeaderItem(string Info, string? Subtitle, bool HasSubtitle, bool CanPlay, bool HasPrevious, bool Loading = false) : EditionItem("header")
{
    /// <summary>
    /// Whether a playlist of the owner would have a track.
    /// </summary>
    internal bool CanSave { get; init; }
}

internal sealed record SkeletonItem(int Index) : EditionItem("row." + Index);

internal sealed record TrackItem(EditionRow Row) : EditionItem("row." + Row.Position)
{
    /// <summary>
    /// What keeps a track of the network from playing now.
    /// </summary>
    internal NetworkTrackRefusal Refusal { get; init; }
}

internal sealed record HintItem(string Title, string Text, bool HasPrevious) : EditionItem("hint");

internal sealed record HeadingItem(string Text) : EditionItem("heading");

internal sealed record NoteItem(string Text) : EditionItem("note");

internal sealed record OfferItem(string Key, string Title, string Detail, string? Status, OfferStatus State, bool Busy, ReleaseOffer Offer, string ListId) : EditionItem(Key)
{
    /// <summary>
    /// The owner excluded its artist after the edition came out.
    /// </summary>
    internal bool Excluded { get; init; }

    /// <summary>
    /// The owner wants nothing of it: the row stays and asks for nothing more.
    /// </summary>
    internal bool Refused => Excluded || State == OfferStatus.Dismissed;

    // The copy inside an offer is read anew every time: what the row shows decides.
    public bool Equals(OfferItem? other) => other is not null && (Key, Title, Detail, Status, State, Busy) == (other.Key, other.Title, other.Detail, other.Status, other.State, other.Busy);

    public override int GetHashCode() => HashCode.Combine(Key, Status, State, Busy);
}

/// <summary>
/// One edition on the screen. It is chosen when the page opens and stays until the page is opened again, whatever comes out meanwhile;
/// only the files behind its rows and the downloads of its releases change under the finger.
/// </summary>
public sealed class EditionViewModel : ObservableObject
{
    private const int SkeletonRows = 8;

    // A download reports many times a second; a row does not have to.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    private readonly EditionRef _target;
    private readonly EditionStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<EditionViewModel> _logger;
    private readonly DiscoveryShelf? _shelf;
    private readonly OfferActions? _offers;
    private readonly LibraryEvents? _library;
    private readonly SoundModelInstaller? _soundModel;
    private readonly TasteReactions? _reactions;
    private long? _issue, _seen;
    private EditionState? _state;
    private Edition? _edition;
    private ShelfView? _shelfView;
    private readonly EditionTimer _timer;
    private bool _active, _scheduled, _loading, _again, _failed, _progressing, _progressed;
    private int? _slot;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="target">
    /// What to show.
    /// </param>
    /// <param name="store">
    /// The editions.
    /// </param>
    /// <param name="clock">
    /// The clock of the phone.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="shelf">
    /// «Можно скачать» under «Открытия недели».
    /// </param>
    /// <param name="offers">
    /// The buttons of the releases outside the collection.
    /// </param>
    /// <param name="library">
    /// Tells when files come and go.
    /// </param>
    /// <param name="network">
    /// The actions of the tracks outside the collection, and whether they can play now.
    /// </param>
    /// <param name="soundModel">
    /// Availability of the analysis required by the weekly mood.
    /// </param>
    public EditionViewModel(EditionRef target, EditionStore store, TimeProvider clock, ILogger<EditionViewModel> logger, DiscoveryShelf? shelf = null, OfferActions? offers = null,
        LibraryEvents? library = null, NetworkTrackActions? network = null, SoundModelInstaller? soundModel = null, TasteReactions? reactions = null)
    {
        Network = network;
        _target = target;
        _store = store;
        _clock = clock;
        _logger = logger;
        _shelf = target.Generator == EditionCatalog.Discoveries.Generator && (target.IssueId is null || target.FromHome) ? shelf : null;
        _offers = offers;
        _library = library;
        _soundModel = soundModel;
        _reactions = reactions;
        List = EditionCatalog.Find(target.Generator) ?? EditionCatalog.Mix;
        _timer = new EditionTimer(clock, Refresh);
    }

    internal EditionList List { get; }

    internal int Slot => _edition?.Slot ?? _slot ?? _target.Slot;

    internal TimeProvider Clock => _clock;

    internal OfferActions? Offers => _offers;

    /// <summary>
    /// The actions of the tracks outside the collection.
    /// </summary>
    internal NetworkTrackActions? Network { get; }

    /// <summary>
    /// What keeps the tracks of the network from playing now.
    /// </summary>
    internal NetworkTrackRefusal Refusal => Network?.Refusal ?? NetworkTrackRefusal.Off;

    /// <summary>
    /// The name of the list. A mix is called by the number its card has: of the edition read, else as the store last knew it.
    /// </summary>
    public string Title => List.TitleOf(_edition?.Number ?? _state?.Number ?? _store.Numbers.Of(Slot));

    // The line under the title: the style and the artists of a mix, the name of «Настроение недели».
    private bool HasSubtitle => List == EditionCatalog.Mix || List == EditionCatalog.WeeklyMood;

    /// <summary>
    /// The edition on the screen.
    /// </summary>
    internal Edition? Edition => _edition;

    internal ObservableCollection<EditionItem> Items { get; } = [];

    /// <summary>
    /// The edition to open with «Прошлый выпуск» from here.
    /// </summary>
    internal long? Previous { get; private set; }

    /// <summary>
    /// Whether the page could not be read.
    /// </summary>
    internal bool Failed => _failed;

    /// <summary>
    /// The work that reads the page now, for tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The work that follows the downloads of the rows, for tests.
    /// </summary>
    internal Task Progress { get; private set; } = Task.CompletedTask;

    internal void Activate()
    {
        if (_active)
        {
            return;
        }

        _active = true;
        _jobs = new Dictionary<long, DownloadJob>();
        _timer.Start();
        _store.Changed += Schedule;
        if (List == EditionCatalog.WeeklyMood && _soundModel is { MayDownload: false }) _soundModel.Changed += Schedule;
        if (_offers is not null)
        {
            _offers.Offers.DownloadsChanged += OnDownloads;
            _offers.Changed += Render;
        }

        if (Network is not null)
        {
            Network.Changed += Render;
            Network.Moved += Schedule;
        }

        if (_library is not null)
        {
            _library.Changed += OnLibrary;
        }

        if (_reactions is not null)
        {
            _reactions.AnswersChanged += Schedule;
        }

        Refresh();
    }

    internal void Deactivate()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        _timer.Stop();
        _store.Changed -= Schedule;
        if (List == EditionCatalog.WeeklyMood && _soundModel is { MayDownload: false }) _soundModel.Changed -= Schedule;
        if (_offers is not null)
        {
            _offers.Offers.DownloadsChanged -= OnDownloads;
            _offers.Changed -= Render;
        }

        if (Network is not null)
        {
            Network.Changed -= Render;
            Network.Moved -= Schedule;
        }

        if (_library is not null)
        {
            _library.Changed -= OnLibrary;
        }

        if (_reactions is not null)
        {
            _reactions.AnswersChanged -= Schedule;
        }
    }

    internal void Refresh()
    {
        if (_loading)
        {
            _again = true;
            return;
        }

        _loading = true;
        Pending = LoadAsync();
    }

    /// <summary>
    /// The queue of the edition: its tracks that have files.
    /// </summary>
    /// <param name="position">
    /// The row to begin with, or <see langword="null"/> for the first one.
    /// </param>
    /// <param name="shuffle">
    /// Whether in a random order.
    /// </param>
    /// <param name="exposures">
    /// Finds the places of the rows in the journal of exposures.
    /// </param>
    /// <param name="refusal">
    /// What keeps the tracks of the network from playing: an edition of nothing else has nothing to play then.
    /// </param>
    /// <param name="network">
    /// Knows which of them are on the phone whole.
    /// </param>
    /// <returns>
    /// The queue, or <see langword="null"/> when nothing can be played.
    /// </returns>
    internal static async Task<QueueContext?> QueueAsync(Edition? edition, int? position, bool shuffle, ExposureLog? exposures,
        NetworkTrackRefusal refusal = NetworkTrackRefusal.None, NetworkTrackActions? network = null)
    {
        // The tracks of the network stay in the queue without a network: they are passed over, and play again when it returns.
        if (edition is null || !CanPlay(edition, refusal, network, position))
        {
            return null;
        }

        // A disliked track stays in its place and is passed over by the player: it plays only when its own row was pressed.
        var rows = edition.Rows.Where(r => r is { Playable: true, TrackId: not null }).ToArray();
        var start = position is { } at ? Array.FindIndex(rows, r => r.Position == at) : 0;
        if (rows.Length == 0 || start < 0)
        {
            return null;
        }

        var ids = rows.Select(r => r.TrackId!.Value).ToArray();
        var source = EditionCatalog.Source(edition);
        var context = new QueueContext(source, ids, start, shuffle, OriginSurface: PlaybackSurfaces.Playlist) { AsWhole = position is null };
        return edition.PlaylistId is { } playlist && exposures is not null && await exposures.EditionAsync(playlist, ids) is { } places
            ? context with { ListId = places.ListId, ListRows = places.Rows } : context;
    }

    /// <summary>
    /// Keeps the edition as a playlist of the owner.
    /// </summary>
    /// <param name="playlists">
    /// The playlists.
    /// </param>
    /// <returns>
    /// The new playlist, or <see langword="null"/> when the edition has no tracks of the collection.
    /// </returns>
    internal static async Task<long?> SaveAsync(Edition? edition, PlaylistService playlists) =>
        edition is not null && TracksToSave(edition) is { Length: > 0 } tracks
            ? await playlists.CreateAsync(EditionTexts.PlaylistName(edition), tracks) : null;

    private static long[] TracksToSave(Edition edition) => [.. edition.Rows.Where(r => r is { TrackId: not null, NetworkId: null, PassedOver: false }).Select(r => r.TrackId!.Value)];

    /// <summary>
    /// Says that an edition was saved, and how many tracks of the network stayed out of the playlist.
    /// </summary>
    internal static string SavedText(Edition? edition) =>
        edition?.Rows.Count(r => r is { NetworkId: not null, PassedOver: false }) is > 0 and var outside ? NetworkTrackTexts.SavedWithout(outside) : EditionTexts.Saved;

    private static bool CanPlay(Edition edition, NetworkTrackRefusal refusal, NetworkTrackActions? network, int? pressed = null) =>
        edition.Rows.Any(r => r.Playable && (!r.PassedOver || r.Position == pressed) && RefusalOf(r.NetworkId, refusal, network) == NetworkTrackRefusal.None);

    /// <summary>
    /// The offers with these numbers, with the list each stands in.
    /// </summary>
    internal IEnumerable<IGrouping<string, ReleaseOffer>> OffersOf(IReadOnlyCollection<long> ids) =>
        Items.OfType<OfferItem>().Where(i => ids.Contains(i.Offer.Id)).GroupBy(i => i.ListId, i => i.Offer);

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    // A track whose stream is here plays without a network.
    private static NetworkTrackRefusal RefusalOf(string? networkId, NetworkTrackRefusal refusal, NetworkTrackActions? network) =>
        networkId is null || refusal == NetworkTrackRefusal.NoNetwork && network?.IsReady(networkId) == true ? NetworkTrackRefusal.None : refusal;

    private void OnLibrary(object? sender, LibraryChange change) => Schedule();

    // Only an edition that waits for a download listens, and reads nothing but its state: the edition itself is read again when one ends.
    private void OnDownloads() => UiThread.Run(() =>
    {
        if (!_active || !Items.OfType<OfferItem>().Any(i => i.State == OfferStatus.Queued))
        {
            return;
        }

        _progressed = true;
        if (!_progressing)
        {
            Progress = FollowAsync();
        }
    });

    private async Task FollowAsync()
    {
        _progressing = true;
        try
        {
            while (_progressed && _active && _offers is not null)
            {
                _progressed = false;
                var pending = Items.OfType<OfferItem>().Where(i => i.State == OfferStatus.Queued).ToArray();
                var previous = _jobs;
                var progress = await JobsAsync(pending.Select(item => item.Offer), refresh: true);
                if (!_active || previous != _jobs) continue;
                _jobs = progress;
                foreach (var item in pending)
                {
                    if (item.Offer.JobId is not long id) continue;
                    var before = previous.GetValueOrDefault(id);
                    var now = progress.GetValueOrDefault(id);
                    if (now?.IsFinished == true && before?.IsFinished != true)
                    {
                        Schedule();
                    }
                    else if (Items.IndexOf(item) is >= 0 and var index && Offer(item.Key, item.Offer, item.ListId, item.Excluded) is var row && !row.Equals(item))
                    {
                        Items[index] = row;
                    }
                }

                await Task.Delay(ProgressInterval, _clock);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads of an edition could not be read.");
        }
        finally
        {
            _progressing = false;
        }
    }

    private void Schedule() => UiThread.Post(() =>
    {
        if (_scheduled || !_active)
        {
            return;
        }

        _scheduled = true;
        UiThread.Post(() =>
        {
            _scheduled = false;
            if (_active)
            {
                Refresh();
            }
        });
    });

    private async Task LoadAsync()
    {
        try
        {
            do
            {
                _again = false;
                var read = ReadAsync();
                if (_edition is null && _state is null)
                {
                    await new DelayedLoading(_clock).RunAsync(read, on =>
                    {
                        if (on)
                        {
                            ShowSkeletons();
                        }
                    });
                }

                await read;
                _failed = false;
                Render();
                if (_active && _edition is { } opened && _seen != opened.Id)
                {
                    await _store.MarkSeenAsync(opened.Id);
                    _seen = opened.Id;
                }
            }
            while (_again);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "An edition could not be read.");
            _failed = Items.Count == 0 || Items.OfType<SkeletonItem>().Any();
            OnPropertyChanged(nameof(Failed));
        }
        finally
        {
            _loading = false;
        }
    }

    private IReadOnlyDictionary<long, DownloadJob> _jobs = new Dictionary<long, DownloadJob>();

    private async Task<bool> ReadAsync()
    {
        if (_slot is null)
        {
            _issue = _target.IssueId ?? (_target.PlaylistId is { } playlist ? await _store.IssueOfPlaylistAsync(playlist) : null);
            _slot = _issue is { } known && await _store.OpenAsync(known) is { } opened ? opened.Slot : _target.Slot;
        }

        // The schedule under the title is of now; the edition is the one the page was opened with, whatever has come out since.
        _state = await _store.StateAsync(List, _slot.Value);
        _issue ??= _state.IssueId;
        _edition = _issue is { } id ? await _store.OpenAsync(id) : null;
        Previous = _issue is null ? _state.LastIssueId : _edition?.PreviousId;
        _shelfView = _shelf is null ? null : await _shelf.LoadAsync(_shelfView?.Week);
        _jobs = await JobsAsync((_edition?.Rows.Select(r => r.Offer).OfType<ReleaseOffer>() ?? []).Concat(_shelfView?.Offers ?? []));
        return true;
    }

    private async Task<IReadOnlyDictionary<long, DownloadJob>> JobsAsync(IEnumerable<ReleaseOffer> offers, bool refresh = false)
    {
        var ids = offers.Where(o => o.Status == OfferStatus.Queued).Select(o => o.JobId).OfType<long>().Distinct().ToArray();
        // Marking an edition seen publishes it again. The progress subscription already follows these jobs.
        if (!refresh && ids.Length == _jobs.Count && ids.All(_jobs.ContainsKey)) return _jobs;
        if (_offers is null || ids.Length == 0) return new Dictionary<long, DownloadJob>();
        return await _offers.Offers.DownloadsAsync(ids);
    }

    private void ShowSkeletons()
    {
        List<EditionItem> items = [Header(null), .. Enumerable.Range(0, SkeletonRows).Select(i => new SkeletonItem(i))];
        KeyedRows.Apply(Items, items, item => item.Key);
        OnPropertyChanged(nameof(Items));
    }

    private void Render()
    {
        if (_state is null)
        {
            return;
        }

        // Asked once for the whole page: on the phone every answer is a call to the system.
        var refusal = Refusal;
        var items = new List<EditionItem>();
        if (_edition is { } edition)
        {
            items.Add(Header(edition, refusal));
            items.AddRange(edition.Rows.Select(row => row.Offer is { } offer && row.TrackId is null
                ? Offer("row." + row.Position, offer, "issue:" + edition.Id, row.Excluded) : (EditionItem)new TrackItem(row) { Refusal = RefusalOf(row.NetworkId, refusal, Network) }));
        }
        else
        {
            var (title, text) = EditionTexts.Hint(_state, _soundModel?.IsOffered == true);
            items.Add(new HintItem(title, text, Previous is not null));
        }

        if (_shelfView is { } shelf)
        {
            if (shelf.State != ShelfState.Off)
            {
                items.Add(new HeadingItem(EditionTexts.Shelf));
            }

            if (shelf.State == ShelfState.Ready && shelf.Offers.Count > 0)
            {
                items.AddRange(shelf.Offers.Select(o => Offer("offer." + o.Id, o, "shelf:" + shelf.Week.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))));
            }
            else
            {
                items.Add(new NoteItem(shelf.State switch
                {
                    ShelfState.Off => EditionTexts.ShelfOff, ShelfState.Waiting => EditionTexts.ShelfWaiting, _ => EditionTexts.ShelfEmpty,
                }));
            }
        }

        KeyedRows.Apply(Items, items, item => item.Key);
        OnPropertyChanged(nameof(Items));
    }

    // The lines that are not known yet keep their places, so that the tracks appear exactly where their skeletons stood.
    private HeaderItem Header(Edition? edition, NetworkTrackRefusal refusal = NetworkTrackRefusal.None)
    {
        var subtitle = HasSubtitle;
        if (edition is null)
        {
            // The line the schedule leads to expect takes as many rows as the real one, also with a large font.
            var local = _clock.GetLocalNow().DateTime;
            var next = EditionSchedule.NextAt(List, local);
            var schedule = new EditionState(List, 0, null, null) { Next = DateOnly.FromDateTime(next), NextHour = List.Every is null ? null : next.Hour };
            var expected = EditionTexts.Day(EditionSchedule.Due(List, local), Today) + (_target.IssueId is null ? " · " + EditionTexts.Next(schedule, Today) : string.Empty);
            return new HeaderItem(expected + "\n ", subtitle ? " " : null, subtitle, false, false, Loading: true);
        }

        var first = EditionTexts.Day(edition.Day, Today) + (edition.Hour is { } hour ? ", " + EditionTexts.Hour(hour) : string.Empty);
        if (edition.Id == _state!.IssueId)
        {
            first += " · " + (_state.Delayed ? EditionTexts.Delayed : EditionTexts.Next(_state, Today));
        }

        return new HeaderItem(first + "\n" + (edition.FirstBySound ? EditionTexts.FirstBySound + (edition.ColdStart ? "\n" + EditionTexts.ColdStart : "") : edition.ColdStart ? EditionTexts.ColdStart : " "), subtitle ? edition.Subtitle ?? " " : null, subtitle,
            CanPlay(edition, refusal, Network), Previous is not null) { CanSave = TracksToSave(edition).Length > 0 };
    }

    private OfferItem Offer(string key, ReleaseOffer offer, string list, bool excluded = false)
    {
        // What the owner has asked for already goes on.
        excluded &= offer.Status == OfferStatus.Offered;
        var busy = _offers?.BusyWith(offer);
        var reason = offer.Reason is { } why ? RecommendationTexts.Reason(why) : EditionTexts.NotInCollection;
        return new OfferItem(key, offer.Title ?? offer.Artist, offer.Title is null ? reason : TextFormat.JoinParts(offer.Artist, reason),
            busy ?? (excluded ? RecommendationTexts.ArtistExcluded : EditionTexts.Status(offer, offer.JobId is long id ? _jobs.GetValueOrDefault(id) : null)), offer.Status, busy is not null, offer, list) { Excluded = excluded };
    }
}
