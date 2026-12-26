using PocketMusic.Core.Analysis.Sound;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Editions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Imports;
using PocketMusic.Library;
using PocketMusic.Recommendations;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Home;

/// <summary>
/// The collection and recommendation slots of «Главная».
/// </summary>
public sealed partial class HomeViewModel : ObservableObject, ITabRoot, IDisposable
{
    internal const string LayoutKey = "home.startup-layout";
    private readonly IHomeSource _source;
    private readonly INavigator _navigator;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly HistoryImportService? _historyImports;
    private readonly AccountTransferService? _accountTransfers;
    private readonly LibraryActions? _library;
    private readonly IAppSettings? _settings;
    private string? _savedLayout;
    private int _generation;
    private volatile bool _readFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(HasContinue))]
    [NotifyPropertyChangedFor(nameof(HasRecent))]
    [NotifyPropertyChangedFor(nameof(HasFavorites))]
    [NotifyPropertyChangedFor(nameof(FavoritesText))]
    [NotifyPropertyChangedFor(nameof(HasRecaps))]
    private HomeSnapshot _snapshot = HomeSnapshot.Loading;

    [ObservableProperty]
    private bool _isLoaded;

    /// <summary>
    /// Creates the home screen.
    /// </summary>
    /// <param name="source">
    /// Its data.
    /// </param>
    /// <param name="navigator">
    /// Opens albums, the favorites and the settings in the stack of «Главная».
    /// </param>
    /// <param name="importEntry">
    /// «Добавить файлы» and «Найти музыку на телефоне».
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    /// <param name="historyImports">
    /// Reads the interrupted import status.
    /// </param>
    /// <param name="library">
    /// Opens the shared context menu for a library album.
    /// </param>
    /// <param name="settings">
    /// Stores the last section sizes for cold-start placeholders.
    /// </param>
    /// <param name="accountTransfers">
    /// Recovers interrupted account transfers.
    /// </param>
    /// <param name="recommendations">
    /// The shared slider, session and reactions.
    /// </param>
    /// <param name="editions">
    /// Published lists. A host without generated lists keeps the collection shelves alone.
    /// </param>
    /// <param name="affinities">
    /// Local artist preferences.
    /// </param>
    /// <param name="clock">
    /// Local publication times and loading delays.
    /// </param>
    /// <param name="artwork">
    /// Off-thread mosaics of local thumbnails.
    /// </param>
    /// <param name="moods">
    /// The chips of the moods of «Моё радио».
    /// </param>
    /// <param name="soundModel">
    /// Availability of the sound model required by the weekly mood.
    /// </param>
    /// <param name="setup">
    /// The offer of «Быстрая настройка».
    /// </param>
    /// <param name="questions">
    /// What the library waits for a decision about.
    /// </param>
    public HomeViewModel(IHomeSource source, INavigator navigator, ImportEntryViewModel? importEntry = null, ILogger<HomeViewModel>? logger = null,
        HistoryImportService? historyImports = null, LibraryActions? library = null, IAppSettings? settings = null,
        AccountTransferService? accountTransfers = null, RecommendationActions? recommendations = null,
        EditionStore? editions = null, AffinityStore? affinities = null, TimeProvider? clock = null, HomeArtwork? artwork = null,
        MoodChipsViewModel? moods = null, SoundModelInstaller? soundModel = null, Settings.AppUpdateViewModel? updates = null,
        Settings.QuickSetupViewModel? setup = null, LibraryQuestionsViewModel? questions = null)
    {
        Updates = updates;
        Questions = questions;
        Setup = setup;
        Moods = moods;
        _soundModel = soundModel;
        Clock = clock ?? TimeProvider.System;
        Artwork = artwork;
        _editions = editions;
        _affinities = affinities;
        if (editions is not null) _timer = new EditionTimer(Clock, ReloadEditions);
        Recommendations = recommendations;
        _source = source;
        _navigator = navigator;
        ImportEntry = importEntry;
        _logger = logger ?? NullLogger<HomeViewModel>.Instance;
        _historyImports = historyImports;
        _accountTransfers = accountTransfers;
        _library = library;
        _settings = settings;
        _savedLayout = settings?.Get(LayoutKey);
        if (_savedLayout?.Split(',') is [var resume, var recent, var favorites] &&
            int.TryParse(resume, out var resumeCount) && int.TryParse(recent, out var recentCount))
        {
            ContinueSkeletons = Math.Clamp(resumeCount, 0, LibraryHomeSource.ContinueLimit);
            RecentSkeletons = Math.Clamp(recentCount, 0, 3);
            FavoritesSkeleton = favorites == "1";
            if (ContinueSkeletons == 0 && RecentSkeletons == 0 && !FavoritesSkeleton) RecentSkeletons = 3;
        }
        _source.Changed += OnSourceChanged;
    }

    partial void OnSnapshotChanged(HomeSnapshot value) => UpdateCollectionSlots();

    partial void OnIsLoadedChanged(bool value) => UpdateCollectionSlots();

    internal int ContinueSkeletons { get; } = 2;
    internal int RecentSkeletons { get; } = 3;
    internal bool FavoritesSkeleton { get; }

    /// <summary>
    /// Raised when a repeated touch on «Главная» asks to scroll to the start.
    /// </summary>
    public event Action? ScrollToTopRequested;

    /// <summary>
    /// Gets «Добавить файлы» and «Найти музыку на телефоне».
    /// </summary>
    public ImportEntryViewModel? ImportEntry { get; }

    internal RecommendationActions? Recommendations { get; }

    internal MoodChipsViewModel? Moods { get; }

    /// <summary>
    /// The new version of the app, for its card above the sections.
    /// </summary>
    internal Settings.AppUpdateViewModel? Updates { get; }

    /// <summary>
    /// «Быстрая настройка», for its card above the sections.
    /// </summary>
    internal Settings.QuickSetupViewModel? Setup { get; }

    /// <summary>
    /// What the library waits for a decision about, for its card above the sections.
    /// </summary>
    internal LibraryQuestionsViewModel? Questions { get; }

    /// <summary>
    /// Gets the screen title.
    /// </summary>
    public string Title => ShellTexts.Home;

    /// <summary>
    /// Gets whether the collection is empty.
    /// </summary>
    public bool IsEmpty => IsLoaded && !Snapshot.HasPlayable;

    /// <summary>
    /// Gets whether «Продолжить» is shown.
    /// </summary>
    public bool HasContinue => !IsEmpty && Snapshot.Continue.Count > 0;

    /// <summary>
    /// Gets whether «Недавно добавлено» is shown.
    /// </summary>
    public bool HasRecent => !IsEmpty && Snapshot.Recent.Count > 0;

    /// <summary>
    /// Gets whether the card «Любимое» is shown.
    /// </summary>
    public bool HasFavorites => !IsEmpty && Snapshot.FavoritesCount > 0;

    /// <summary>
    /// Gets whether the shelf «Итоги» is shown.
    /// </summary>
    public bool HasRecaps => !IsEmpty && Snapshot.Recaps.Count > 0;

    /// <summary>
    /// Gets «Любимое · 124 трека».
    /// </summary>
    public string FavoritesText => ShellTexts.FavoritesCard(Snapshot.FavoritesCount);

    /// <summary>
    /// Gets whether the settings button is shown.
    /// </summary>
    public bool CanOpenSettings => _navigator.CanOpen(new SettingsRef());

    internal void OpenStatistics() => _navigator.Open(new Stats.StatisticsRef());

    /// <summary>
    /// Gets whether the empty state offers «Импорт истории». The page is registered by this change; older hosts do not show the button.
    /// </summary>
    public bool CanOpenHistoryImport => _navigator.CanOpen(new HistoryImportRef());

    /// <summary>
    /// Gets whether an import was interrupted and the banner should show.
    /// </summary>
    public bool ImportInterrupted { get; private set; }

    [ObservableProperty]
    private bool _transferInterrupted;

    public void OpenAccountTransfer() => _navigator.Open(new AccountTransferRef());

    /// <summary>
    /// Gets the source of thumbnails.
    /// </summary>
    public IHomeSource Source => _source;

    /// <summary>
    /// Reads the home screen.
    /// </summary>
    /// <returns>
    /// A task that completes when the sections are updated.
    /// </returns>
    public async Task RefreshAsync()
    {
        var generation = Interlocked.Increment(ref _generation);
        SetReadFailed(false);
        try
        {
            void ShowStartupSection(HomeSnapshot section) => UiThread.Run(() =>
            {
                if (!IsLoaded && generation == Volatile.Read(ref _generation) &&
                    (section.Continue.Count > 0 || section.Recent.Count > 0))
                    Snapshot = section;
            });
            var snapshot = await (IsLoaded ? _source.LoadAsync() : _source.LoadAsync(ShowStartupSection)).ConfigureAwait(false);
            UiThread.Run(() =>
            {
                if (generation != Volatile.Read(ref _generation))
                {
                    return;
                }

                var refreshTaste = IsLoaded && (snapshot.TrackCount != Snapshot.TrackCount || snapshot.FavoritesCount != Snapshot.FavoritesCount ||
                    snapshot.Continue.FirstOrDefault()?.TrackId != Snapshot.Continue.FirstOrDefault()?.TrackId);
                Snapshot = snapshot;
                IsLoaded = true;
                if (refreshTaste) _ = LoadArtistsAsync();
                var layout = FormattableString.Invariant($"{snapshot.Continue.Count},{Math.Min(snapshot.Recent.Count, 3)},{(snapshot.FavoritesCount > 0 ? 1 : 0)}");
                if (_settings is not null && _savedLayout != layout)
                {
                    _settings.Set(LayoutKey, layout);
                    _savedLayout = layout;
                }
                OnPropertyChanged(nameof(ImportInterrupted));
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(HasContinue));
                OnPropertyChanged(nameof(HasRecent));
                OnPropertyChanged(nameof(HasFavorites));
                OnPropertyChanged(nameof(HasRecaps));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The home screen could not be read.");
            UiThread.Run(() =>
            {
                // What was read before stays; only a screen that has nothing yet says so.
                if (generation == Volatile.Read(ref _generation) && !IsLoaded) SetReadFailed(true);
            });
        }

        if (_accountTransfers is not null)
        {
            try
            {
                var interrupted = await _accountTransfers.RecoverAsync().ConfigureAwait(false);
                UiThread.Run(() => TransferInterrupted = interrupted);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Could not recover a pending account transfer.");
            }
        }

        if (_historyImports is not null)
        {
            try
            {
                var interrupted = await _historyImports.HasInterruptedAsync().ConfigureAwait(false);
                UiThread.Run(() =>
                {
                    ImportInterrupted = interrupted;
                    OnPropertyChanged(nameof(ImportInterrupted));
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The interrupted history import could not be read.");
            }
        }
    }

    private void SetReadFailed(bool failed)
    {
        if (_readFailed == failed) return;
        _readFailed = failed;
        UiThread.Run(UpdateCollectionSlots);
    }

    /// <summary>
    /// «Импорт истории» on the empty home screen.
    /// </summary>
    public void OpenHistoryImport()
    {
        _navigator.Open(new HistoryImportRef());
    }

    /// <summary>
    /// A touch on a tile of «Продолжить»: plays from the saved place.
    /// </summary>
    /// <param name="item">
    /// The tile.
    /// </param>
    /// <returns>
    /// A task that completes when playback started or the object turned out to be gone.
    /// </returns>
    public async Task ResumeAsync(ContinueItem item)
    {
        if (!await _source.ResumeAsync(item.Target))
        {
            _library?.Notice(Resources.Strings.LibActionFailed);
            await RefreshAsync();
        }
    }

    /// <summary>
    /// A touch on an album of «Недавно добавлено».
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    public void OpenAlbum(RecentAlbum album)
    {
        _navigator.Open(new AlbumRef(album.Id));
    }

    internal bool HasAlbumMenu => _library is not null;
    internal void ShowAlbumMenu(RecentAlbum album) => _library?.ShowAlbumMenu(album.Id);
    internal void OpenRecap(Core.Recommendations.Recaps.RecapSummary recap) => _navigator.Open(new Stats.RecapRef(recap.Id, recap.Period));
    internal void OpenRecaps() => _navigator.Open(new Stats.RecapsRef());
    internal void OpenRecentlyAdded() => _navigator.Open(new RecentlyAddedRef());

    /// <summary>
    /// A touch on the card «Любимое».
    /// </summary>
    public void OpenFavorites()
    {
        _navigator.Open(new FavoritesRef());
    }

    /// <summary>
    /// The settings button.
    /// </summary>
    public void OpenSettings()
    {
        _navigator.Open(new SettingsRef());
    }

    /// <inheritdoc />
    public void ScrollToTop()
    {
        ScrollToTopRequested?.Invoke();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopSurfaces();
        _source.Changed -= OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, EventArgs e)
    {
        _ = RefreshAsync();
    }
}
