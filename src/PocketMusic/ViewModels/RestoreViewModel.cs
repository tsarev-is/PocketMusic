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
/// <param name="Entry">
/// The snapshot.
/// </param>
/// <param name="Label">
/// Date, number of tracks and the state of the snapshot.
/// </param>
public sealed record SnapshotItem(SnapshotEntry Entry, string Label);

/// <summary>
/// The restore screen: the choice of a snapshot, the preview, the password sheet, the progress and the errors. Nothing is
/// changed until «Восстановить» is pressed; a failure leaves the library as it was.
/// </summary>
public sealed partial class RestoreViewModel : ObservableObject
{
    private readonly RestoreService _service;
    private readonly IRestoreOffers? _offers;
    private readonly ILogger<RestoreViewModel> _logger;
    private int _previewVersion;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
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
    /// Whether «Восстановить» is enabled: a whole open part is selected and nothing is running.
    /// </summary>
    public bool CanRestore => !IsBusy && Selected?.Entry.Open is { IsOk: true } && PreviewMatchesSelection;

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
    public async Task OpenAsync(SnapshotEntry? preferred = null)
    {
        IsOpen = true;
        IsLoading = true;
        ErrorText = null;
        Snapshots.Clear();
        try
        {
            var entries = await _service.FindSnapshotsAsync();
            foreach (var entry in entries)
            {
                Snapshots.Add(new SnapshotItem(entry, LabelOf(entry)));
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
        // The numbers and warnings of the previous choice go at once: until the new preview is in, nothing can be restored.
        ClearPreview();
        _ = LoadPreviewAsync(value);
    }

    partial void OnIsPasswordSheetOpenChanged(bool value)
    {
        if (!value)
        {
            IsHistoryWarningVisible = false;
        }
    }

    [RelayCommand]
    private Task RestoreAsync()
    {
        return RunAsync(password: null, includeHistory: Preview?.HasPrivatePart == true);
    }

    [RelayCommand]
    private Task SubmitPasswordAsync(string? password)
    {
        return string.IsNullOrEmpty(password) ? Task.CompletedTask : RunAsync(password, includeHistory: true);
    }

    [RelayCommand]
    private Task RestoreWithoutHistoryAsync()
    {
        if (!IsHistoryWarningVisible)
        {
            // The first press only says what is lost; the second one restores.
            IsHistoryWarningVisible = true;
            return Task.CompletedTask;
        }

        IsHistoryWarningVisible = false;
        IsPasswordSheetOpen = false;
        PasswordError = null;
        return RunAsync(password: null, includeHistory: false);
    }

    [RelayCommand]
    private void CancelPassword()
    {
        IsPasswordSheetOpen = false;
        PasswordError = null;
    }

    [RelayCommand]
    private void Close()
    {
        HandleBack();
    }

    private async Task RunAsync(string? password, bool includeHistory)
    {
        if (Selected is not { } selected || IsBusy || !PreviewMatchesSelection)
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
            status = await _service.RestoreAsync(selected.Entry, password, includeHistory, progress);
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
                IsPasswordSheetOpen = true;
                break;
            case RestoreStatus.WrongPassword:
                PasswordError = DataSafetyTexts.WrongPassword;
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
            Warnings.Add(entry.Open?.Status == PartStatus.NewerVersion ? DataSafetyTexts.NewerVersion : DataSafetyTexts.Corrupt);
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
            TracksText = PocketMusic.Core.Text.RuPlural.Track.Count(preview.Tracks);
            PlaylistsText = DataSafetyTexts.Playlists(preview.Playlists);
            FoundText = DataSafetyTexts.FoundOnDisk(preview.FoundOnDisk, preview.Files);
            PrivateText = DataSafetyTexts.PrivatePart(preview.HasPrivatePart);
            if (entry.Private is { IsOk: false } damaged)
            {
                Warnings.Add(damaged.Status == PartStatus.NewerVersion ? DataSafetyTexts.NewerVersion : DataSafetyTexts.Corrupt);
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
            ClearPreview();
            Warnings.Add(DataSafetyTexts.Corrupt);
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

    private static string LabelOf(SnapshotEntry entry)
    {
        var date = DataSafetyTexts.Date(entry.CreatedAt);
        var tracks = entry.Open?.Header is { } header ? ", " + PocketMusic.Core.Text.RuPlural.Track.Count(header.Tracks) : string.Empty;
        var note = entry.Open?.Status switch
        {
            PartStatus.Corrupt => " (" + DataSafetyTexts.Corrupt + ")",
            PartStatus.NewerVersion => " (более новая версия)",
            null => " (" + DataSafetyTexts.Corrupt + ")",
            _ => string.Empty,
        };
        return date + tracks + note;
    }

    private sealed class SynchronousProgress(Action<RestoreProgress> handler) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value)
        {
            handler(value);
        }
    }
}
