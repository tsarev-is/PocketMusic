using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.InternetRadio;

/// <summary>
/// The section «Радио» of «Библиотека».
/// </summary>
public sealed record RadioRef : NavRef;

/// <summary>
/// The segments of «Радио» while nothing is searched.
/// </summary>
public enum RadioSegment
{
    /// <summary>
    /// «Избранные».
    /// </summary>
    Favorites,

    /// <summary>
    /// «Недавние».
    /// </summary>
    Recent,
}

/// <summary>
/// The section «Радио»: «Избранные» and «Недавние», the search of the catalog by name, genre and country with a pause of 400 ms after
/// typing, and «Добавить по ссылке». Without the consent «Интернет-радио» nothing is asked of the catalog.
/// </summary>
public sealed partial class RadioViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// The pause after the last letter before the search starts.
    /// </summary>
    public static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(400);

    private readonly RadioStations _stations;
    private readonly RadioBrowserClient _catalog;
    private readonly RadioActions _actions;
    private readonly TimeProvider _time;
    private readonly RadioLinkCheck? _link;
    private readonly ISourceLinkLauncher? _launcher;
    private readonly PlaybackSession? _session;
    private readonly ILogger<RadioViewModel> _logger;
    private CancellationTokenSource? _search;
    private int _version;
    private int _nextOffset;
    private bool _listsLoaded;
    private int _filtersLoading;
    private int _pages;
    // Where the page of the search that is read now starts, and the one that waits for the next opening.
    private int _reading;
    private int? _waits;

    /// <summary>
    /// Creates the section.
    /// </summary>
    /// <param name="consent">
    /// The consent «Интернет-радио».
    /// </param>
    /// <param name="stations">
    /// The favourite and recent stations.
    /// </param>
    /// <param name="catalog">
    /// The catalog of Radio Browser.
    /// </param>
    /// <param name="actions">
    /// Plays a station.
    /// </param>
    /// <param name="time">
    /// The clock of the pause after typing.
    /// </param>
    /// <param name="link">
    /// «Добавить по ссылке».
    /// </param>
    /// <param name="launcher">
    /// Opens the site of a station.
    /// </param>
    /// <param name="session">
    /// What plays now.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public RadioViewModel(RadioConsentViewModel consent, RadioStations stations, RadioBrowserClient catalog, RadioActions actions, TimeProvider time,
        RadioLinkCheck? link = null, ISourceLinkLauncher? launcher = null, PlaybackSession? session = null, ILogger<RadioViewModel>? logger = null)
    {
        Consent = consent;
        _stations = stations;
        _catalog = catalog;
        _actions = actions;
        _time = time;
        _link = link;
        _launcher = launcher;
        _session = session;
        _logger = logger ?? NullLogger<RadioViewModel>.Instance;
        consent.Changed += OnConsentChanged;
        stations.Changed += OnStationsChanged;
        if (session is not null)
            session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>
    /// Gets the consent «Интернет-радио».
    /// </summary>
    public RadioConsentViewModel Consent { get; }

    /// <summary>
    /// Gets whether the consent is given: the section shows its stations, otherwise the explanation and «Включить интернет-радио».
    /// </summary>
    public bool IsOn => Consent.IsOn;

    /// <summary>
    /// Gets the segment shown while nothing is searched.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown))]
    public partial RadioSegment Segment { get; set; }

    /// <summary>
    /// Gets the favourite stations in the owner's order.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown))]
    public partial IReadOnlyList<RadioStation> Favorites { get; private set; } = [];

    /// <summary>
    /// Gets the last stations played, the newest first.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown))]
    public partial IReadOnlyList<RadioStation> Recent { get; private set; } = [];

    /// <summary>
    /// Gets the keys of the favourite stations.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlySet<string> FavoriteKeys { get; private set; } = new HashSet<string>();

    /// <summary>
    /// Gets the found stations, page after page.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown))]
    public partial IReadOnlyList<RadioStation> Results { get; private set; } = [];

    /// <summary>
    /// Gets whether the catalog has more stations for the search.
    /// </summary>
    [ObservableProperty]
    public partial bool HasMore { get; private set; }

    /// <summary>
    /// Gets whether a page of the search is being read.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>
    /// Gets whether no server of the catalog answered: «Каталог станций недоступен · Повторить».
    /// </summary>
    [ObservableProperty]
    public partial bool IsCatalogUnavailable { get; private set; }

    /// <summary>
    /// Gets whether the genres or the countries could not be read: «Каталог станций недоступен · Повторить» over the favourites.
    /// </summary>
    [ObservableProperty]
    public partial bool AreFiltersUnavailable { get; private set; }

    /// <summary>
    /// Gets the genres of the chips, the most common first.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<RadioTag> Tags { get; private set; } = [];

    /// <summary>
    /// Gets the countries of the catalog.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<RadioCountry> Countries { get; private set; } = [];

    /// <summary>
    /// Gets the chosen genre.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(Shown))]
    public partial string? Genre { get; private set; }

    /// <summary>
    /// Gets the code of the chosen country.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(Shown), nameof(CountryLabel))]
    public partial string? Country { get; private set; }

    /// <summary>
    /// Gets the text of the search.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(Shown))]
    public partial string Query { get; private set; } = "";

    /// <summary>
    /// Gets whether a search is shown instead of the segments.
    /// </summary>
    public bool IsSearching => !CurrentQuery.IsEmpty;

    /// <summary>
    /// Gets the stations of the list as it is now.
    /// </summary>
    public IReadOnlyList<RadioStation> Shown => IsSearching ? Results : Segment == RadioSegment.Favorites ? Favorites : Recent;

    /// <summary>
    /// Gets the name of the chosen country, «Любая страна» for none.
    /// </summary>
    public string CountryLabel => Country is { } code
        ? Texts.RadioTexts.CountryName(code, Countries.FirstOrDefault(c => c.Code == code)?.Name)
        : Texts.RadioTexts.AnyCountry;

    /// <summary>
    /// Gets the key of the station that plays, if any.
    /// </summary>
    public string? PlayingKey => _session?.Radio?.Station.Key;

    /// <summary>
    /// Gets whether «Добавить по ссылке» is available.
    /// </summary>
    public bool CanAddLink => _link is not null;

    private RadioQuery CurrentQuery => new(string.IsNullOrWhiteSpace(Query) ? null : Query.Trim(), Genre, Country);

    /// <summary>
    /// Reads the stations of the phone, and with the consent the genres and the countries of the catalog.
    /// </summary>
    /// <returns>
    /// A task that completes when they are shown.
    /// </returns>
    public async Task LoadAsync()
    {
        await ReadStationsAsync().ConfigureAwait(true);
        _listsLoaded = true;
        await Consent.Ready.ConfigureAwait(true);
        await LoadFiltersAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// The page is on the screen: reads what it shows, and answers the search that waited for it.
    /// </summary>
    public void Open()
    {
        _pages++;
        _ = LoadAsync();
        if (_waits is { } offset)
            _ = ReadPageAsync(offset);
    }

    /// <summary>
    /// The page has left the screen: nothing more is asked, and what was not answered yet waits for the next opening.
    /// </summary>
    public void Close()
    {
        // The next page can be on the screen before this one has left it.
        if (--_pages > 0 || !IsLoading)
            return;
        _waits = _reading;
        _version++;
        _search?.Cancel();
        IsLoading = false;
    }

    // The genres and the countries, each read on its own: a list that is there is not asked again, a failed one is asked by «Повторить».
    private async Task LoadFiltersAsync()
    {
        if (!IsOn || Interlocked.Exchange(ref _filtersLoading, 1) == 1)
            return;
        try
        {
            var failed = false;
            if (Tags.Count == 0)
            {
                var tags = await ReadFilterAsync(_catalog.TagsAsync).ConfigureAwait(true);
                failed |= tags is null;
                if (tags is not null && IsOn)
                    Tags = tags;
            }

            if (Countries.Count == 0)
            {
                var countries = await ReadFilterAsync(_catalog.CountriesAsync).ConfigureAwait(true);
                failed |= countries is null;
                if (countries is not null && IsOn)
                {
                    Countries = countries;
                    OnPropertyChanged(nameof(CountryLabel));
                }
            }

            AreFiltersUnavailable = failed && IsOn;
        }
        finally
        {
            Volatile.Write(ref _filtersLoading, 0);
        }
    }

    private async Task<IReadOnlyList<T>?> ReadFilterAsync<T>(Func<CancellationToken, Task<IReadOnlyList<T>>> read)
    {
        try
        {
            return await read(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is RadioCatalogUnavailableException or RadioConsentRequiredException or OperationCanceledException)
        {
            _logger.LogInformation("A list of the catalog could not be read ({ErrorType}).", exception.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Takes a letter of the search: the catalog is asked 400 ms after the last one.
    /// </summary>
    /// <param name="text">
    /// The text of the search.
    /// </param>
    public void SetQuery(string text)
    {
        if (text == Query)
            return;
        Query = text;
        // An emptied search shows the segments at once; letters wait for the pause.
        _ = CurrentQuery.IsEmpty ? ReadPageAsync(0) : SearchAfterPauseAsync();
    }

    /// <summary>
    /// Chooses a genre chip, or «Все жанры» for <see langword="null"/>.
    /// </summary>
    /// <param name="tag">
    /// The genre.
    /// </param>
    /// <returns>
    /// A task that completes when the first page is shown.
    /// </returns>
    public Task SelectGenreAsync(string? tag)
    {
        Genre = tag;
        return SearchAsync();
    }

    /// <summary>
    /// Chooses a country, or «Любая страна» for <see langword="null"/>.
    /// </summary>
    /// <param name="code">
    /// The code of the country.
    /// </param>
    /// <returns>
    /// A task that completes when the first page is shown.
    /// </returns>
    public Task SelectCountryAsync(string? code)
    {
        Country = code;
        return SearchAsync();
    }

    /// <summary>
    /// Reads the first page of the search, or clears it when nothing is searched.
    /// </summary>
    /// <returns>
    /// A task that completes when it is shown.
    /// </returns>
    public Task SearchAsync() => ReadPageAsync(0);

    /// <summary>
    /// Reads the next page when the list is scrolled to its end.
    /// </summary>
    /// <returns>
    /// A task that completes when it is shown.
    /// </returns>
    public Task MoreAsync() => _pages > 0 && HasMore && !IsLoading ? ReadPageAsync(_nextOffset) : Task.CompletedTask;

    /// <summary>
    /// «Повторить» of «Каталог станций недоступен».
    /// </summary>
    /// <returns>
    /// A task that completes when the search is shown again.
    /// </returns>
    public async Task RetryAsync()
    {
        // The search does not wait for the lists: with a server that is silent they take a minute.
        var search = IsSearching ? SearchAsync() : Task.CompletedTask;
        if (Tags.Count == 0 || Countries.Count == 0)
            await LoadFiltersAsync().ConfigureAwait(true);
        await search.ConfigureAwait(true);
    }

    /// <summary>
    /// Plays a station in the main player.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// A task that completes when the command is sent.
    /// </returns>
    public Task PlayAsync(RadioStation station) => _actions.PlayAsync(station);

    /// <summary>
    /// «В избранное» or «Убрать из избранного».
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// A task that completes when it is stored.
    /// </returns>
    public async Task ToggleFavoriteAsync(RadioStation station)
    {
        if (FavoriteKeys.Contains(station.Key))
            await _stations.RemoveFavoriteAsync(station.Key).ConfigureAwait(true);
        else
            await _stations.AddFavoriteAsync(station).ConfigureAwait(true);
        await ReadStationsAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Gets whether the station has a site to open.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for an <c>http</c> or <c>https</c> site.
    /// </returns>
    public bool HasSite(RadioStation station) => Site(station) is not null && _launcher is not null;

    /// <summary>
    /// «Открыть сайт станции» in the browser of the phone.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    public void OpenSite(RadioStation station)
    {
        if (Site(station) is { } site)
            _launcher?.Open(site);
    }

    /// <summary>
    /// «Добавить по ссылке»: the link is checked, the station joins the favourites and plays.
    /// </summary>
    /// <param name="link">
    /// The address of the stream or the playlist.
    /// </param>
    /// <param name="name">
    /// The name the owner gave.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<RadioLinkResult> AddLinkAsync(string link, string? name, CancellationToken token = default)
    {
        if (_link is null)
            return new(RadioLinkOutcome.NoConsent);
        var result = await _link.AddAsync(link, name, token).ConfigureAwait(true);
        if (result is { Outcome: RadioLinkOutcome.Added, Station: { } station })
        {
            Segment = RadioSegment.Favorites;
            await ReadStationsAsync().ConfigureAwait(true);
            await PlayAsync(station).ConfigureAwait(true);
        }

        return result;
    }

    /// <summary>
    /// Reads the logo of a found station from its address.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The picture, or <see langword="null"/>.
    /// </returns>
    public async Task<byte[]?> LogoAsync(RadioStation station, CancellationToken token)
    {
        if (!IsOn || station.FaviconUrl is not { } url)
            return null;
        try
        {
            return await _catalog.LogoAsync(url, token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Consent.Changed -= OnConsentChanged;
        _stations.Changed -= OnStationsChanged;
        if (_session is not null)
            _session.PropertyChanged -= OnSessionChanged;
        _search?.Cancel();
        _search?.Dispose();
    }

    private static Uri? Site(RadioStation station) =>
        Uri.TryCreate(station.Homepage, UriKind.Absolute, out var site) && site.Scheme is "http" or "https" ? site : null;

    private async Task SearchAfterPauseAsync()
    {
        var version = ++_version;
        _reading = 0;
        // The typed letters are a search already: neither «Nothing found» nor the next page of the search before belongs to them.
        IsLoading = IsOn;
        try
        {
            await Task.Delay(TypingPause, _time).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (version == _version)
            await SearchWhileOpenAsync().ConfigureAwait(true);
    }

    // Nobody sees an answer while the page is closed, so nothing is asked: the search waits for the next opening.
    private Task SearchWhileOpenAsync()
    {
        if (_pages > 0)
            return SearchAsync();
        _waits = 0;
        IsLoading = false;
        return Task.CompletedTask;
    }

    private async Task ReadPageAsync(int offset)
    {
        _waits = null;
        _reading = offset;
        var version = ++_version;
        _search?.Cancel();
        _search?.Dispose();
        var search = _search = new CancellationTokenSource();
        var query = CurrentQuery;
        if (query.IsEmpty || !IsOn)
        {
            Results = [];
            HasMore = false;
            IsLoading = false;
            IsCatalogUnavailable = false;
            return;
        }

        IsLoading = true;
        IsCatalogUnavailable = false;
        if (offset == 0)
            Results = [];
        try
        {
            var page = await _catalog.SearchAsync(query, offset, search.Token).ConfigureAwait(true);
            if (version != _version)
                return;
            // A station the catalog repeats is shown once; the next page starts where the catalog stopped, counting every entry it gave.
            var known = offset == 0 ? new HashSet<string>() : Results.Select(r => r.Key).ToHashSet();
            var fresh = page.Stations.Where(s => known.Add(s.Key)).ToList();
            Results = offset == 0 ? fresh : [.. Results, .. fresh];
            HasMore = page.HasMore;
            _nextOffset = page.NextOffset;
        }
        catch (RadioCatalogUnavailableException)
        {
            if (version == _version)
                IsCatalogUnavailable = true;
        }
        catch (RadioConsentRequiredException)
        {
            // The consent was withdrawn while the search went: nothing more is asked.
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
        }
        finally
        {
            if (version == _version)
                IsLoading = false;
        }
    }

    private async Task ReadStationsAsync()
    {
        try
        {
            Favorites = await _stations.FavoritesAsync().ConfigureAwait(true);
            Recent = await _stations.RecentAsync().ConfigureAwait(true);
            FavoriteKeys = Favorites.Select(s => s.Key).ToHashSet();
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            _logger.LogWarning("The stations could not be read ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void OnConsentChanged()
    {
        OnPropertyChanged(nameof(IsOn));
        if (IsOn)
        {
            _ = LoadAsync();
            if (IsSearching)
                _ = SearchWhileOpenAsync();
        }
        else
        {
            _waits = null;
            _search?.Cancel();
            Results = [];
            HasMore = false;
            IsLoading = false;
            IsCatalogUnavailable = false;
            AreFiltersUnavailable = false;
        }
    }

    private void OnStationsChanged()
    {
        if (_listsLoaded)
            UiThread.Run(() => _ = ReadStationsAsync());
    }

    private void OnSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaybackSession.State))
            OnPropertyChanged(nameof(PlayingKey));
    }
}
