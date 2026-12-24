using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// What the access screen shows.
/// </summary>
public enum AccessGateMode
{
    /// <summary>
    /// Nothing: the collection is available or still starting.
    /// </summary>
    Hidden,

    /// <summary>
    /// The first-run step «Ваша музыка».
    /// </summary>
    FirstRun,

    /// <summary>
    /// «Дайте доступ к папке» instead of the collection.
    /// </summary>
    Gate,

    /// <summary>
    /// The collection folders could not be created.
    /// </summary>
    FolderError,
}

/// <summary>
/// The first-run step «Ваша музыка», the screen «Дайте доступ» and the folder error, over the collection.
/// </summary>
public sealed partial class AccessGateViewModel : ObservableObject, IDisposable
{
    private readonly IStorageAccess _storage;
    private readonly ICollectionStatus _status;
    private readonly AppStateStore _appState;
    private readonly ILogger<AccessGateViewModel> _logger;
    private readonly ImportProgressService? _import;
    private readonly DeferredShares? _deferredShares;
    private bool _initialized;
    private bool _firstRun;
    private bool _requested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible), nameof(Title), nameof(Explanation), nameof(CanRequestAccess), nameof(CanRetry))]
    private AccessGateMode _mode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Explanation))]
    private bool _isDenied;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingFiles))]
    private string? _pendingFilesText;

    public AccessGateViewModel(
        IStorageAccess storage,
        ICollectionStatus status,
        AppStateStore appState,
        ILogger<AccessGateViewModel> logger,
        ImportProgressService? import = null, DeferredShares? deferredShares = null)
    {
        _storage = storage;
        _status = status;
        _appState = appState;
        _logger = logger;
        _status.StatusChanged += OnStatusChanged;
        _storage.Changed += OnStorageChanged;
        _import = import;
        _deferredShares = deferredShares;
        if (_import is not null) _import.Changed += OnImportChanged;
        if (_deferredShares is not null) _deferredShares.Changed += OnDeferredChanged;
        UpdatePendingFiles();

        Initialization = InitializeAsync();
    }

    /// <summary>
    /// Completes when the first-run state has been read.
    /// </summary>
    public Task Initialization { get; }

    /// <summary>
    /// Gets whether the first-run state has been applied to <see cref="Mode"/>; <see cref="Initialization"/> completes a moment earlier.
    /// </summary>
    public bool IsInitialized => _initialized;

    /// <summary>
    /// Whether the screen covers the collection.
    /// </summary>
    public bool IsVisible => Mode != AccessGateMode.Hidden;

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => Mode switch
    {
        AccessGateMode.FirstRun => Strings.LibraryFirstRunTitle,
        AccessGateMode.FolderError => HostFeatures.Current.IsPhone ? Strings.LibraryFolderErrorTitle : Strings.LibraryFolderErrorTitleComputer,
        _ when _storage.FolderIsAway && !HostFeatures.Current.IsPhone => Strings.LibraryGateTitleAway,
        _ => HostFeatures.Current.IsPhone ? Strings.LibraryGateTitle : Strings.LibraryGateTitleComputer,
    };

    /// <summary>
    /// The explanation under the heading.
    /// </summary>
    public string Explanation => _storage.WrongFolderSelected && CanRequestAccess ? Strings.LibraryWrongFolder : Mode switch
    {
        AccessGateMode.Gate when _storage.FolderIsAway && !HostFeatures.Current.IsPhone => Strings.LibraryGateTextAway,
        AccessGateMode.FirstRun or AccessGateMode.Gate when !HostFeatures.Current.IsPhone => Strings.LibraryGateTextComputer,
        AccessGateMode.FirstRun => IsDenied ? Strings.LibraryFirstRunDeniedText : Strings.LibraryFirstRunText,
        AccessGateMode.FolderError => Strings.LibraryFolderErrorText,
        _ => Strings.LibraryGateText,
    };

    /// <summary>
    /// Whether «Разрешить папку» is shown.
    /// </summary>
    public bool CanRequestAccess => Mode is AccessGateMode.FirstRun or AccessGateMode.Gate;

    /// <summary>
    /// Whether «Повторить» is shown.
    /// </summary>
    public bool CanRetry => Mode == AccessGateMode.FolderError;

    /// <summary>
    /// Whether the optional line for files waiting to be imported is shown.
    /// </summary>
    public bool HasPendingFiles => !string.IsNullOrEmpty(PendingFilesText);

    /// <summary>
    /// Label of the access button.
    /// </summary>
    public string GrantAccessText => HostFeatures.Current.IsPhone ? Strings.LibraryGrantAccess : Strings.SettingsMusicFolderChoose;

    /// <summary>
    /// Label of the retry button.
    /// </summary>
    public string RetryText => Strings.Retry;

    /// <inheritdoc />
    public void Dispose()
    {
        _status.StatusChanged -= OnStatusChanged;
        _storage.Changed -= OnStorageChanged;
        if (_deferredShares is not null) _deferredShares.Changed -= OnDeferredChanged;
        if (_import is not null)
        {
            _import.Changed -= OnImportChanged;
        }
    }

    [RelayCommand]
    private void RequestAccess()
    {
        _requested = true;
        _storage.RequestAccess();
    }

    [RelayCommand]
    private Task RetryAsync()
    {
        return _status.RetryAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var seen = _storage.AwaitingUpgradeGrant || await _appState.IsSetAsync(AppStateStore.AccessStepShown).ConfigureAwait(false)
                || await _appState.IsSetAsync(AppStateStore.AccessStepDone).ConfigureAwait(false);
            _firstRun = !seen;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "First-run state could not be read.");
        }

        UiThread.Run(() =>
        {
            _initialized = true;
            Update();
        });
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        UiThread.Run(Update);
    }

    private void OnImportChanged(object? sender, ImportSnapshot snapshot)
    {
        UiThread.Run(UpdatePendingFiles);
    }

    private void OnDeferredChanged(object? sender, EventArgs e) => UiThread.Run(UpdatePendingFiles);

    private void UpdatePendingFiles()
    {
        PendingFilesText = ImportTexts.PendingFiles((_import?.WaitingCount ?? 0) + (_deferredShares?.WaitingCount ?? 0));
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        UiThread.Run(() =>
        {
            if (_requested && !_storage.HasCollectionAccess)
            {
                IsDenied = true;
            }

            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Explanation));
        });
    }

    private void Update()
    {
        if (!_initialized)
        {
            return;
        }

        var mode = _status.Status switch
        {
            CollectionStatus.WaitingForAccess => _firstRun ? AccessGateMode.FirstRun : AccessGateMode.Gate,
            CollectionStatus.FolderError => AccessGateMode.FolderError,
            _ => AccessGateMode.Hidden,
        };
        if (mode == AccessGateMode.FirstRun && Mode != AccessGateMode.FirstRun)
        {
            _ = MarkFirstRunShownAsync();
        }

        if (mode == AccessGateMode.Hidden)
        {
            IsDenied = false;
            _requested = false;
        }

        Mode = mode;
    }

    private async Task MarkFirstRunShownAsync()
    {
        try
        {
            await _appState.SetAsync(AppStateStore.AccessStepShown, "1").ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "First-run state could not be saved.");
        }
    }
}
