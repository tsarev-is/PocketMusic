using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// The step «Где музыка»: the phone is searched for music outside the collection, the owner moves or copies the folders that
/// were found. It is the last step of the first run, and «Найти музыку на телефоне» opens it again in the rescan mode.
/// </summary>
public sealed partial class FolderStepViewModel : ObservableObject, IDisposable
{
    private readonly ICollectionStatus _status;
    private readonly AppStateStore _appState;
    private readonly FolderFinder _finder;
    private readonly ImportService _import;
    private readonly IStorageAccess _storage;
    private readonly IPublishFileSystem _files;
    private readonly ILogger<FolderStepViewModel> _logger;
    private CancellationTokenSource? _search;
    private readonly IImportPicker? _picker;
    private readonly SnackbarQueue? _messages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingFound), nameof(ShowDone))]
    private bool _readDenied;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingFound))]
    private bool _awaitingSearch;

    /// <summary>
    /// Whether the search broke off before it found anything: the step stays and offers to try again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingFound), nameof(ShowDone))]
    private bool _searchFailed;

    private bool _firstRunChecked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SkipText), nameof(ShowDone), nameof(ShowStart))]
    private bool _isRescan;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStart), nameof(ShowDone), nameof(ShowNothingFound), nameof(ShowHint))]
    private bool _isVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingFound), nameof(ShowDone), nameof(ShowHint))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpaceWarning))]
    private string _spaceWarning = string.Empty;

    [ObservableProperty]
    private bool _canStart;

    /// <summary>
    /// Whether the first-run check is over: the step was answered before, or it was shown and answered now.
    /// </summary>
    [ObservableProperty]
    private bool _isFirstRunSettled;

    public FolderStepViewModel(
        ICollectionStatus status,
        AppStateStore appState,
        FolderFinder finder,
        ImportService import,
        IStorageAccess storage,
        IPublishFileSystem files,
        ILogger<FolderStepViewModel> logger,
        bool watchFirstRun = true, IImportPicker? picker = null, SnackbarQueue? messages = null)
    {
        _messages = messages;
        _status = status;
        _appState = appState;
        _picker = picker;
        _finder = finder;
        _import = import;
        _storage = storage;
        _files = files;
        _logger = logger;
        if (watchFirstRun)
        {
            _status.StatusChanged += OnStatusChanged;
            OnStatusChanged(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Explanation shown after audio access is denied.
    /// </summary>
    public string SearchDeniedText => Resources.Strings.ScopedSearchDenied;

    /// <summary>
    /// Label for opening the system file picker.
    /// </summary>
    public string AddFilesText => Resources.Strings.LibAddFiles;

    /// <summary>
    /// Label for starting phone music discovery.
    /// </summary>
    public string FindMusicText => ImportTexts.FindMusic;

    /// <summary>
    /// The folders found so far.
    /// </summary>
    public ObservableCollection<FolderRowViewModel> Folders { get; } = [];

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => ImportTexts.FoldersTitle;

    /// <summary>
    /// What the search does and what skipping it means, shown before it starts.
    /// </summary>
    public string SearchHintText => ImportTexts.SearchHint;

    /// <summary>
    /// The line over the list of folders.
    /// </summary>
    public string HintText => ImportTexts.FoundHint;

    /// <summary>
    /// «Музыки вне коллекции не найдено».
    /// </summary>
    public string NothingFoundText => ImportTexts.NothingFound;

    /// <summary>
    /// Text of the import button.
    /// </summary>
    public string StartText => ImportTexts.Start;

    /// <summary>
    /// «Пропустить» on the first run, «Закрыть» in the rescan mode.
    /// </summary>
    public string SkipText => IsRescan ? ImportTexts.Close : ImportTexts.Skip;

    /// <summary>
    /// Text of «Готово».
    /// </summary>
    public string DoneText => ImportTexts.Done;

    /// <summary>
    /// Whether the search ended and found nothing; the first run leaves the step by itself then.
    /// </summary>
    public bool ShowNothingFound => IsVisible && !AwaitingSearch && !IsSearching && !ReadDenied && !SearchFailed && Folders.Count == 0;

    /// <summary>
    /// Whether «Готово» is shown: the rescan found nothing.
    /// </summary>
    public bool ShowDone => ShowNothingFound && IsRescan;

    /// <summary>
    /// Whether the list of folders and the import button are shown.
    /// </summary>
    public bool ShowStart => IsVisible && Folders.Count > 0;

    /// <summary>
    /// Whether the line over the list is shown.
    /// </summary>
    public bool ShowHint => IsVisible && Folders.Count > 0;

    /// <summary>
    /// Whether the warning about the space is shown.
    /// </summary>
    public bool HasSpaceWarning => SpaceWarning.Length > 0;

    /// <summary>
    /// Opens the step again outside the first run.
    /// </summary>
    public void OpenRescan()
    {
        if (IsVisible)
        {
            return;
        }

        IsRescan = true;
        Begin();
    }

    /// <summary>
    /// The system back gesture leaves the step; it is the only layer.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the step was open.
    /// </returns>
    public bool HandleBack()
    {
        if (!IsVisible)
        {
            return false;
        }

        _ = SkipAsync();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _status.StatusChanged -= OnStatusChanged;
        _search?.Cancel();
        _search?.Dispose();
    }

    [RelayCommand]
    private async Task PickFilesAsync()
    {
        if (_picker is null) return;
        try
        {
            var picked = await _picker.PickAsync();
            if (picked.Count == 0) return;
            await _import.ReceiveAsync(ImportOrigin.Picker, picked.Select(p => new ImportSource(p.Reference, p.DisplayName, p.Size)).ToList());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A phone without a file picker, or a file that cannot be taken: the step stays, with its other ways on.
            _logger.LogError(exception, "The chosen files could not be taken.");
            SayFailed();
            return;
        }

        await FinishAsync();
    }

    [RelayCommand]
    private async Task SkipAsync()
    {
        await FinishAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        var choices = Folders.Select(f => f.Choice).Where(c => c.Action != FolderAction.None).ToList();
        if (choices.Count > 0 && CanStart)
        {
            try
            {
                await _import.ImportFoldersAsync(choices).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The folders could not be queued for import.");
                SayFailed();
                return;
            }
        }

        await FinishAsync().ConfigureAwait(false);
    }

    private void SayFailed() => UiThread.Run(() => _messages?.Show(new(Resources.Strings.LibActionFailed)));

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        if (_status.Status == CollectionStatus.Ready && !_firstRunChecked)
        {
            _firstRunChecked = true;
            _ = CheckFirstRunAsync();
        }
    }

    /// <summary>
    /// The step belongs to the first run: it comes once, after the restore step if there was one, whatever the library holds (a
    /// restored library may well have music beside it that is not in the collection yet).
    /// </summary>
    private async Task CheckFirstRunAsync()
    {
        try
        {
            // Outside a phone the owner has just chosen the folder themselves: there is no shared storage to look through.
            if (!HostFeatures.Current.IsPhone || await _appState.IsSetAsync(AppStateStore.FoldersStepDone).ConfigureAwait(false))
            {
                UiThread.Run(() => IsFirstRunSettled = true);
                return;
            }

            UiThread.Run(() =>
            {
                IsRescan = false;
                Begin();
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The first-run folder step could not be started.");
        }
    }

    private void Begin()
    {
        _search?.Cancel();
        _search?.Dispose();
        _search = new CancellationTokenSource();
        ReadDenied = false;
        SearchFailed = false;
        Folders.Clear();
        SpaceWarning = string.Empty;
        CanStart = false;
        AwaitingSearch = !IsRescan && _finder.NeedsReadPermission;
        IsSearching = !AwaitingSearch;
        IsVisible = true;
        if (!AwaitingSearch) _ = SearchAsync(_search.Token);
    }

    [RelayCommand]
    private void Retry()
    {
        if (SearchFailed) Begin();
    }

    [RelayCommand]
    private void FindMusic()
    {
        if (!AwaitingSearch || _search is null) return;
        AwaitingSearch = false;
        IsSearching = true;
        _ = SearchAsync(_search.Token);
    }

    private async Task SearchAsync(CancellationToken token)
    {
        try
        {
            if (!await _finder.RequestReadAsync().WaitAsync(token).ConfigureAwait(false))
            {
                UiThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    ReadDenied = true;
                    IsSearching = false;
                });
                return;
            }
            // Files that are being imported at this moment (a share that opened the app) are counted when they are in the
            // collection, not before: the search waits for the queue.
            await _import.WaitIdleAsync().WaitAsync(token).ConfigureAwait(false);
            await _finder.FindAsync(folder => UiThread.Post(() => Add(folder, token)), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The search for music failed.");
            UiThread.Post(() => SearchBroke(token));
            return;
        }

        // Posted, never run in place: when the search finished before the awaiting code got here, this continuation is on the UI
        // thread and would overtake the folders already posted by the search thread.
        UiThread.Post(() => SearchEnded(token));
    }

    private void Add(FoundFolder folder, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        Folders.Add(new FolderRowViewModel(folder, Recalculate));
        OnPropertyChanged(nameof(ShowStart));
        OnPropertyChanged(nameof(ShowHint));
        OnPropertyChanged(nameof(ShowNothingFound));
        OnPropertyChanged(nameof(ShowDone));
    }

    // Nothing found by a search that failed is no answer: the first run must not remember it. The folders found before the failure
    // can be imported as usual.
    private void SearchBroke(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        SearchFailed = Folders.Count == 0;
        IsSearching = false;
    }

    private void SearchEnded(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        IsSearching = false;
        if (Folders.Count == 0 && !IsRescan)
        {
            // Nothing to ask: the first run goes on to the library.
            _ = FinishAsync();
        }
    }

    private void Recalculate()
    {
        var choices = Folders.Select(f => f.Choice).ToList();
        var chosen = choices.Any(c => c.Action != FolderAction.None);
        if (!chosen)
        {
            SpaceWarning = string.Empty;
            CanStart = false;
            return;
        }

        var estimate = FolderSpace.Estimate(choices, _files.GetFreeSpace(_storage.LibraryRoot), _finder.UsesBatchDelete);
        SpaceWarning = ImportTexts.SpaceWarning(estimate);
        CanStart = estimate.Fits;
    }

    private async Task FinishAsync()
    {
        _search?.Cancel();
        UiThread.Run(() =>
        {
            IsVisible = false;
            IsSearching = false;
        });
        if (!IsRescan)
        {
            try
            {
                await _appState.SetAsync(AppStateStore.FoldersStepDone, "1").ConfigureAwait(false);
                UiThread.Run(() => IsFirstRunSettled = true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The first-run folder step could not be saved.");
            }
        }
    }
}
