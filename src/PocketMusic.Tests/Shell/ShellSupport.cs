using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.Onboarding;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// Builds the shell around the screens of the earlier changes, the way the app does.
/// </summary>
internal static class ShellSupport
{
    /// <summary>
    /// Creates the shell view model with the overview of the collection as the root of «Библиотека».
    /// </summary>
    /// <param name="scanStatus">
    /// The scan strip.
    /// </param>
    /// <param name="gate">
    /// The access screen.
    /// </param>
    /// <param name="overview">
    /// The overview of the collection.
    /// </param>
    /// <param name="safety">
    /// The data safety screens.
    /// </param>
    /// <param name="importStatus">
    /// The import strip.
    /// </param>
    /// <param name="folderStep">
    /// The step «Где музыка».
    /// </param>
    /// <param name="importEntry">
    /// «Добавить файлы» and «Найти музыку на телефоне».
    /// </param>
    /// <param name="importSummaries">
    /// The import summaries.
    /// </param>
    /// <param name="snackbars">
    /// Snackbars.
    /// </param>
    /// <param name="onLibrary">
    /// Whether «Библиотека» is selected, as for the screens that used to be the start screen.
    /// </param>
    /// <param name="lifecycle">
    /// The port that moves the app to the background.
    /// </param>
    /// <param name="firstRunDone">
    /// Whether the first run is over.
    /// </param>
    /// <returns>
    /// The shell.
    /// </returns>
    public static ShellViewModel Model(
        ScanStatusStripViewModel scanStatus,
        AccessGateViewModel gate,
        LibraryOverviewViewModel overview,
        SafetyOverlaysViewModel? safety = null,
        ImportStatusStripViewModel? importStatus = null,
        FolderStepViewModel? folderStep = null,
        ImportEntryViewModel? importEntry = null,
        ImportSummaryPresenter? importSummaries = null,
        SnackbarQueue? snackbars = null,
        bool onLibrary = false,
        IAppLifecycle? lifecycle = null,
        bool firstRunDone = true)
    {
        var roots = ShellRoots.Register(new TabRootRegistry(), null, new LibraryRootViewModel(overview, importEntry));
        // These shells test the screens, not where the first run ends: it is over unless the test says otherwise.
        var settings = new MemorySettings();
        if (firstRunDone)
        {
            settings.Set(OnboardingCoordinator.StepKey, nameof(OnboardingStep.Done));
        }

        var model = new ShellViewModel(roots, new ShellNavigator(new PageRegistry()), scanStatus, gate, safety: safety, importStatus: importStatus,
            folderStep: folderStep, importEntry: importEntry, importSummaries: importSummaries, snackbars: snackbars, settings: settings,
            lifecycle: lifecycle);
        if (onLibrary)
        {
            model.SelectTab(TabId.Library);
        }

        return model;
    }

    /// <summary>
    /// Counts the moves to the background.
    /// </summary>
    internal sealed class Lifecycle : IAppLifecycle
    {
        /// <summary>
        /// Gets how many times the app went to the background.
        /// </summary>
        public int Moves { get; private set; }

        /// <inheritdoc />
        public void MoveToBack() => Moves++;
    }
}
