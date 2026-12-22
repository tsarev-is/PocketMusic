using PocketMusic.Settings;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// One snapshot in the list of the restore screen.
/// </summary>
/// <param name="entry">
/// The snapshot.
/// </param>
/// <param name="choose">
/// Called when the owner chooses it.
/// </param>
public sealed class SnapshotItem(SnapshotEntry entry, Action<SnapshotItem> choose) : ObservableObject
{
    private bool _isChosen;

    /// <summary>
    /// The snapshot.
    /// </summary>
    public SnapshotEntry Entry => entry;

    /// <summary>
    /// When it was made.
    /// </summary>
    public string Title { get; } = SettingsText.SnapshotDate(entry, TimeZoneInfo.Local);

    /// <summary>
    /// Its size, the number of tracks and, when it cannot be used, the reason.
    /// </summary>
    public string Details { get; } = SettingsText.SnapshotDetails(entry);

    /// <summary>
    /// Both lines as one, for a screen reader.
    /// </summary>
    public string Label { get; } = SettingsText.SnapshotLabel(entry, TimeZoneInfo.Local);

    /// <summary>
    /// Whether this is the snapshot to restore.
    /// </summary>
    public bool IsChosen
    {
        get => _isChosen;
        set
        {
            if (SetProperty(ref _isChosen, value) && value) choose(this);
        }
    }
}

/// <summary>
/// The restore screen: the choice of a snapshot, the preview, the password sheet, the progress and the errors. Nothing is
/// changed until «Восстановить» is pressed; a failure leaves the library as it was.
/// </summary>
public sealed partial class RestoreViewModel : ObservableObject, ISettingsRestore
{
    private readonly RestoreService _service;
    private readonly IRestoreOffers? _offers;
    private readonly ILogger<RestoreViewModel> _logger;
    private int _previewVersion;

    // The snapshot the password is asked for: the answer belongs to it, whatever is selected by then.
    private SnapshotItem? _passwordFor;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore), nameof(CanChoose), nameof(IsWorking))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    private bool _isPasswordSheetOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPasswordError))]
    private string? _passwordError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorText;

    [ObservableProperty]
    private string? _progressText;

    [ObservableProperty]
    private string? _dateText;

    [ObservableProperty]
    private string? _tracksText;

    [ObservableProperty]
    private string? _playlistsText;

    [ObservableProperty]
    private string? _foundText;

    [ObservableProperty]
    private string? _privateText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore), nameof(HasSelection))]
    private SnapshotItem? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private RestorePreview? _preview;

    [ObservableProperty]
    private bool _isHistoryWarningVisible;

    public RestoreViewModel(RestoreService service, ILogger<RestoreViewModel> logger, IRestoreOffers? offers = null)
    {
        _service = service;
        _logger = logger;
        _offers = offers;
    }

    /// <summary>
    /// The snapshots on the phone, newest first.
    /// </summary>
    public ObservableCollection<SnapshotItem> Snapshots { get; } = [];

    /// <summary>
    /// Warnings about the selected snapshot.
    /// </summary>
    public ObservableCollection<string> Warnings { get; } = [];

    /// <summary>
    /// Whether a snapshot is selected.
    /// </summary>
    public bool HasSelection => Selected is not null;

    /// <summary>
    /// Whether an error is shown.
    /// </summary>
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary>
    /// Whether the password sheet shows an error.
    /// </summary>
    public bool HasPasswordError => !string.IsNullOrEmpty(PasswordError);

    /// <summary>
    /// Whether the progress is shown: the snapshots are being checked, or a restore runs.
    /// </summary>
    public bool IsWorking => IsBusy || IsLoading;

    /// <summary>
    /// Whether «Восстановить» is enabled: a whole open part is selected and nothing is running.
    /// </summary>
    public bool CanRestore => !IsBusy && Selected?.Entry.Open is { IsOk: true } && PreviewMatchesSelection;

    /// <summary>
    /// Whether another snapshot can be chosen: not while one is being restored or waits for its password.
    /// </summary>
    public bool CanChoose => !IsBusy && !IsPasswordSheetOpen;

    private bool PreviewMatchesSelection => Preview is { } preview && Selected is { } selected && preview.Snapshot.Id == selected.Entry.Id;

    /// <summary>
    /// Raised after the restored library is in place.
    /// </summary>
    public event EventHandler? Restored;

    /// <summary>
    /// Opens the screen on the newest good pair, or on <paramref name="preferred"/>.
    /// </summary>
    /// <param name="preferred">
    /// The snapshot to select, for example the one the first-run step offered.
    /// </param>
    /// <returns>
    /// A task that completes when the list and the preview are shown.
    /// </returns>
    public Task OpenAsync(SnapshotEntry? preferred = null) => ShowAsync(preferred);

    public async Task<bool> OpenLatestAsync()
    {
        if (IsLoading)
        {
            // The owner went back while the backups were being checked and is here again: the check goes on.
            IsOpen = true;
            return true;
        }

        await ShowAsync(null);
        if (Snapshots.Count > 0 || HasError || !IsOpen) return true;
        IsOpen = false;
        return false;
    }

    private async Task ShowAsync(SnapshotEntry? preferred)
    {
        IsOpen = true;
        IsLoading = true;
        ErrorText = null;
        ProgressText = DataSafetyTexts.Checking;
        Selected = null;
        Snapshots.Clear();
        try
        {
            var entries = await _service.FindSnapshotsAsync();
            foreach (var entry in entries)
            {
                Snapshots.Add(new SnapshotItem(entry, item => Selected = item));
            }

            var pick = preferred is null
                ? SnapshotCatalog.Preferred(entries) ?? entries.FirstOrDefault()
                : entries.FirstOrDefault(e => e.Id == preferred.Id) ?? preferred;
            Selected = Snapshots.FirstOrDefault(s => s.Entry.Id == pick?.Id);
            if (Selected is null)
            {
                ClearPreview();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The snapshots could not be listed.");
            ErrorText = DataSafetyTexts.RestoreFailed;
        }
        finally
        {
            IsLoading = false;
            ProgressText = null;
        }
    }

    /// <summary>
    /// Closes exactly one layer: the password sheet, otherwise the screen. Does nothing while the restore runs.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the key press was used.
    /// </returns>
    public bool HandleBack()
    {
        if (IsBusy)
        {
            return true;
        }

        if (IsPasswordSheetOpen)
        {
            IsPasswordSheetOpen = false;
            PasswordError = null;
            return true;
        }

        if (IsOpen)
        {
            IsOpen = false;
            return true;
        }

        return false;
    }

    partial void OnSelectedChanged(SnapshotItem? value)
    {
        foreach (var item in Snapshots)
        {
            item.IsChosen = item == value;
        }

        // The numbers and warnings of the previous choice go at once: until the new preview is in, nothing can be restored.
        ClearPreview();
        _ = LoadPreviewAsync(value);
    }

    partial void OnIsPasswordSheetOpenChanged(bool value)
    {
        if (!value)
        {
            _passwordFor = null;
            IsHistoryWarningVisible = false;
        }
    }

    [RelayCommand]
    private Task RestoreAsync()
    {
        return Selected is { } selected && PreviewMatchesSelection
            ? RunAsync(selected, password: null, includeHistory: Preview!.HasPrivatePart)
            : Task.CompletedTask;
    }

    [RelayCommand]
    private Task SubmitPasswordAsync(string? password)
    {
        return string.IsNullOrEmpty(password) || _passwordFor is not { } item ? Task.CompletedTask : RunAsync(item, password, includeHistory: true);
    }

    [RelayCommand]
    private Task RestoreWithoutHistoryAsync()
    {
        if (IsBusy || _passwordFor is not { } item)
        {
            return Task.CompletedTask;
        }

        if (!IsHistoryWarningVisible)
        {
            // The first press only says what is lost; the second one restores.
            IsHistoryWarningVisible = true;
            return Task.CompletedTask;
        }

        IsHistoryWarningVisible = false;
        IsPasswordSheetOpen = false;
        PasswordError = null;
        return RunAsync(item, password: null, includeHistory: false);
    }

    [RelayCommand]
    private void CancelPassword()
    {
        if (IsPasswordSheetOpen) HandleBack();
    }

    [RelayCommand]
    private void Close()
    {
        HandleBack();
    }

    private async Task RunAsync(SnapshotItem item, string? password, bool includeHistory)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = null;
        PasswordError = null;
        ProgressText = DataSafetyTexts.StageUnpacking;
        var progress = new SynchronousProgress(p => UiThread.Run(() => ProgressText = StageText(p.Stage)));
        RestoreStatus status;
        try
        {
            status = await _service.RestoreAsync(item.Entry, password, includeHistory, progress);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The restore failed unexpectedly.");
            status = RestoreStatus.Failed;
        }

        IsBusy = false;
        ProgressText = null;
        switch (status)
        {
            case RestoreStatus.Ready:
                IsPasswordSheetOpen = false;
                PasswordError = null;
                IsOpen = false;
                var offered = _offers?.Offer is not null;
                Restored?.Invoke(this, EventArgs.Empty);
                if (offered)
                {
                    await _offers!.RestoredAsync();
                }

                break;
            case RestoreStatus.PasswordRequired:
                PasswordError = null;
                _passwordFor = item;
                IsPasswordSheetOpen = true;
                break;
            case RestoreStatus.WrongPassword:
                PasswordError = DataSafetyTexts.WrongPassword;
                _passwordFor = item;
                IsPasswordSheetOpen = true;
                break;
            case RestoreStatus.Corrupt:
                IsPasswordSheetOpen = false;
                ErrorText = DataSafetyTexts.Corrupt;
                break;
            case RestoreStatus.NewerVersion:
                IsPasswordSheetOpen = false;
                ErrorText = DataSafetyTexts.NewerVersion;
                break;
            default:
                // The sheet closes so that the error is seen, and the stale "wrong password" is not.
                IsPasswordSheetOpen = false;
                ErrorText = DataSafetyTexts.RestoreFailed;
                break;
        }
    }

    private async Task LoadPreviewAsync(SnapshotItem? item)
    {
        var version = ++_previewVersion;
        Warnings.Clear();
        ErrorText = null;
        if (item is null)
        {
            ClearPreview();
            return;
        }

        var entry = item.Entry;
        if (entry.Open is not { IsOk: true })
        {
            ClearPreview();
            Warnings.Add(DataSafetyTexts.Problem(entry.Open?.Status ?? (entry.Private?.Status == PartStatus.Unreadable ? PartStatus.Unreadable : null)));
            return;
        }

        try
        {
            var preview = await _service.PreviewAsync(entry);
            if (version != _previewVersion)
            {
                return;
            }

            Preview = preview;
            DateText = DataSafetyTexts.Date(preview.CreatedAt);
            TracksText = PocketMusic.Core.Text.Nouns.Track.Count(preview.Tracks);
            PlaylistsText = DataSafetyTexts.Playlists(preview.Playlists);
            FoundText = DataSafetyTexts.FoundOnDisk(preview.FoundOnDisk, preview.Files);
            PrivateText = DataSafetyTexts.PrivatePart(preview.HasPrivatePart);
            if (entry.Private is { IsOk: false } damaged)
            {
                Warnings.Add(damaged.Status == PartStatus.Unreadable ? DataSafetyTexts.PrivateNotReadable : DataSafetyTexts.Problem(damaged.Status));
            }

            if (preview.OpenPartOnly)
            {
                Warnings.Add(DataSafetyTexts.OpenPartOnly);
            }

            if (preview.ReplacesLibrary)
            {
                Warnings.Add(DataSafetyTexts.ReplacesLibrary);
            }
        }
        catch (Exception exception) when (exception is BackupCorruptException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The preview could not be built.");
            if (version != _previewVersion)
            {
                return;
            }

            ClearPreview();
            Warnings.Add(exception is BackupCorruptException ? DataSafetyTexts.Corrupt : DataSafetyTexts.NotReadable);
        }
    }

    private void ClearPreview()
    {
        Preview = null;
        DateText = null;
        TracksText = null;
        PlaylistsText = null;
        FoundText = null;
        PrivateText = null;
    }

    private static string StageText(RestoreStage stage)
    {
        return stage switch
        {
            RestoreStage.Unpacking => DataSafetyTexts.StageUnpacking,
            RestoreStage.Decrypting => DataSafetyTexts.StageDecrypting,
            RestoreStage.Migrating => DataSafetyTexts.StageMigrating,
            RestoreStage.Binding => DataSafetyTexts.StageBinding,
            _ => DataSafetyTexts.StageSwitching,
        };
    }

    private sealed class SynchronousProgress(Action<RestoreProgress> handler) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value)
        {
            handler(value);
        }
    }
}
