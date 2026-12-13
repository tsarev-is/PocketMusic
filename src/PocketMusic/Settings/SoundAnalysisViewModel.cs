using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// The page «Настройки > Рекомендации > Анализ звучания»: the model and how much of the collection it has heard.
/// </summary>
/// <param name="installer">
/// The model on the phone.
/// </param>
/// <param name="store">
/// Counts the recordings.
/// </param>
/// <param name="model">
/// The models this app pins.
/// </param>
/// <param name="library">
/// Tells when the counts change.
/// </param>
/// <param name="navigator">
/// Opens «Хранилище».
/// </param>
/// <param name="clock">
/// The clock of the refresh.
/// </param>
/// <param name="logger">
/// The diagnostic log.
/// </param>
public sealed class SoundAnalysisViewModel(SoundModelInstaller installer, SoundStore store, IEmbeddingModel model, LibraryEvents library, INavigator navigator,
    TimeProvider clock, ILogger<SoundAnalysisViewModel> logger) : ObservableObject
{
    private readonly SettingsRefreshDelay _refresh = new(clock);
    private bool _observing;

    /// <summary>
    /// Whether the settings show the sound analysis: this build offers the download, or a model is on the phone.
    /// </summary>
    public bool IsOffered => installer.IsOffered;

    /// <summary>
    /// What the model is doing. A full phone that has space again only waits for a retry.
    /// </summary>
    public SoundModelState State => installer.State;

    private bool HasSpaceAgain => State == SoundModelState.NoSpace && installer.HasSpace;

    /// <summary>
    /// The state in words.
    /// </summary>
    public string Status => SoundTexts.Status(State, installer.Received, installer.Size);

    /// <summary>
    /// The label of the button that goes with the state.
    /// </summary>
    public string Action => HasSpaceAgain ? SoundTexts.Retry : SoundTexts.Action(State, installer.Size);

    /// <summary>
    /// Whether the download runs.
    /// </summary>
    public bool IsDownloading => State == SoundModelState.Downloading;

    /// <summary>
    /// The received share of the files, from 0 to 1.
    /// </summary>
    public double Received => (double)installer.Received / installer.Size;

    /// <summary>
    /// «Анализ звучания: 1 240 из 5 000» while a model is on the phone.
    /// </summary>
    public string? Progress { get; private set; }

    /// <summary>
    /// Follows the model and the analysis while the page is shown.
    /// </summary>
    internal void StartObserving()
    {
        _observing = true;
        installer.Changed += OnModelChanged;
        library.SoundChanged += OnSoundChanged;
        // A track that came or went changes the total, and a file the audio analysis could not read counts as done.
        library.AnalysisChanged += OnAnalysisChanged;
        library.Changed += OnLibraryChanged;
        OnPropertyChanged(string.Empty);
        _ = RefreshAsync();
    }

    /// <summary>
    /// Stops following.
    /// </summary>
    internal void StopObserving()
    {
        _observing = false;
        _refresh.Cancel();
        installer.Changed -= OnModelChanged;
        library.SoundChanged -= OnSoundChanged;
        library.AnalysisChanged -= OnAnalysisChanged;
        library.Changed -= OnLibraryChanged;
    }

    /// <summary>
    /// Does what the button says.
    /// </summary>
    /// <returns>
    /// A task that completes with the outcome on the page.
    /// </returns>
    internal async Task RunAsync()
    {
        try
        {
            switch (State)
            {
                case SoundModelState.Downloading:
                    installer.Cancel();
                    break;
                case SoundModelState.Installed:
                    await installer.DeleteAsync();
                    break;
                case SoundModelState.NoSpace when !HasSpaceAgain:
                    navigator.Open(new SettingsStorageRef());
                    break;
                default:
                    await installer.DownloadAsync();
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The action of the sound model failed.");
        }
    }

    /// <summary>
    /// Counts the recordings again.
    /// </summary>
    /// <returns>
    /// A task that completes when <see cref="Progress"/> is current.
    /// </returns>
    internal async Task RefreshAsync()
    {
        try
        {
            string? progress = null;
            if (installer.IsInstalled)
            {
                var (done, total) = await store.ProgressAsync(model.Spec.Id);
                progress = SoundTexts.Progress(done, total);
            }

            UiThread.Run(() =>
            {
                Progress = progress;
                OnPropertyChanged(nameof(Progress));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The progress of the sound analysis could not be read.");
        }
    }

    private void OnModelChanged() => UiThread.Run(() =>
    {
        OnPropertyChanged(string.Empty);
        if (_observing && !IsDownloading) _refresh.Schedule(() => _ = RefreshAsync());
    });

    private void OnSoundChanged(IReadOnlyList<long> tracks) => Count();

    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements) => Count();

    private void OnLibraryChanged(object? sender, LibraryChange change) => Count();

    private void Count() => UiThread.Run(() =>
    {
        // One count for a burst of outcomes; a burst that does not end still counts.
        if (_observing && !_refresh.Pending) _refresh.Schedule(() => _ = RefreshAsync());
    });
}
