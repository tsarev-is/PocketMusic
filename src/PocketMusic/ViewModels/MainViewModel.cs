using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.DesignSystem;

namespace PocketMusic.ViewModels;

/// <summary>
/// The main screen: the scan strip, what the library already holds, and the access screen over all.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(
        ScanStatusStripViewModel scanStatus,
        AccessGateViewModel accessGate,
        LibraryOverviewViewModel overview,
        SafetyOverlaysViewModel? safety = null,
        ImportStatusStripViewModel? importStatus = null,
        FolderStepViewModel? folderStep = null,
        ImportEntryViewModel? importEntry = null,
        ImportSummaryPresenter? importSummaries = null,
        SnackbarQueue? snackbars = null)
    {
        ScanStatus = scanStatus;
        AccessGate = accessGate;
        Overview = overview;
        Safety = safety;
        ImportStatus = importStatus;
        FolderStep = folderStep;
        ImportEntry = importEntry;
        ImportSummaries = importSummaries;
        Snackbars = snackbars;
    }

    /// <summary>
    /// The app's name shown in the screen's header.
    /// </summary>
    public string Title => "PocketMusic";

    /// <summary>
    /// The scan strip.
    /// </summary>
    public ScanStatusStripViewModel ScanStatus { get; }

    /// <summary>
    /// The access screen.
    /// </summary>
    public AccessGateViewModel AccessGate { get; }

    /// <summary>
    /// What the library already holds.
    /// </summary>
    public LibraryOverviewViewModel Overview { get; }

    /// <summary>
    /// The database problem screens, the first-run restore offer and the restore screen; absent when the data safety screens
    /// are not part of the host.
    /// </summary>
    public SafetyOverlaysViewModel? Safety { get; }

    /// <summary>
    /// The strip «Импорт: N из M» with the sheet it opens; absent when the import is not part of the host.
    /// </summary>
    public ImportStatusStripViewModel? ImportStatus { get; }

    /// <summary>
    /// The step «Где музыка» of the first run and of the rescan.
    /// </summary>
    public FolderStepViewModel? FolderStep { get; }

    /// <summary>
    /// «Добавить файлы» and «Найти музыку на телефоне».
    /// </summary>
    public ImportEntryViewModel? ImportEntry { get; }

    /// <summary>
    /// Shows the summary of a finished import; held here so that it lives as long as the screen.
    /// </summary>
    public ImportSummaryPresenter? ImportSummaries { get; }

    /// <summary>
    /// The queue of snackbars the screen shows.
    /// </summary>
    public SnackbarQueue? Snackbars { get; }
}
