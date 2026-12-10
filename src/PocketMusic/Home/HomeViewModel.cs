using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Imports;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Home;

/// <summary>
/// The root of «Главная»: «Продолжить», «Недавно добавлено», «Любимое», or the empty state.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject, ITabRoot, IDisposable
{
    private readonly IHomeSource _source;
    private readonly INavigator _navigator;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly HistoryImportService? _historyImports;
    private int _generation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(HasContinue))]
    [NotifyPropertyChangedFor(nameof(HasRecent))]
    [NotifyPropertyChangedFor(nameof(HasFavorites))]
    [NotifyPropertyChangedFor(nameof(FavoritesText))]
    private HomeSnapshot _snapshot = HomeSnapshot.Empty;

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
    public HomeViewModel(IHomeSource source, INavigator navigator, ImportEntryViewModel? importEntry = null, ILogger<HomeViewModel>? logger = null,
        HistoryImportService? historyImports = null)
    {
        _source = source;
        _navigator = navigator;
        ImportEntry = importEntry;
        _logger = logger ?? NullLogger<HomeViewModel>.Instance;
        _historyImports = historyImports;
        _source.Changed += OnSourceChanged;
    }

    /// <summary>
    /// Raised when a repeated touch on «Главная» asks to scroll to the start.
    /// </summary>
    public event Action? ScrollToTopRequested;

    /// <summary>
    /// Gets «Добавить файлы» and «Найти музыку на телефоне».
    /// </summary>
    public ImportEntryViewModel? ImportEntry { get; }

    /// <summary>
    /// Gets the screen title.
    /// </summary>
    public string Title => ShellTexts.Home;

    /// <summary>
    /// Gets whether the collection is empty.
    /// </summary>
    public bool IsEmpty => IsLoaded && Snapshot.TrackCount == 0;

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
    /// Gets «Любимое · 124 трека».
    /// </summary>
    public string FavoritesText => ShellTexts.FavoritesCard(Snapshot.FavoritesCount);

    /// <summary>
    /// Gets whether the settings button is shown.
    /// </summary>
    public bool CanOpenSettings => _navigator.CanOpen(new SettingsRef());

    /// <summary>
    /// Gets whether the empty state offers «Импорт истории». The page is registered by this change; older hosts do not show the button.
    /// </summary>
    public bool CanOpenHistoryImport => _navigator.CanOpen(new HistoryImportRef());

    /// <summary>
    /// Gets whether an import was interrupted and the banner should show.
    /// </summary>
    public bool ImportInterrupted { get; private set; }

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
        try
        {
            var snapshot = await _source.LoadAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                if (generation != Volatile.Read(ref _generation))
                {
                    return;
                }

                IsLoaded = true;
                Snapshot = snapshot;
                OnPropertyChanged(nameof(ImportInterrupted));
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(HasContinue));
                OnPropertyChanged(nameof(HasRecent));
                OnPropertyChanged(nameof(HasFavorites));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The home screen could not be read.");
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
        _source.Changed -= OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, EventArgs e)
    {
        _ = RefreshAsync();
    }
}
