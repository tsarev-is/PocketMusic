using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem;
using PocketMusic.Downloads;
using PocketMusic.Podcasts;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Upgrades;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// «Фоновые процессы»: one place for the switches of the work the app does by itself. A switch that stands on another page too is the same switch.
/// Lives as long as the app, so that the end of a process started by hand is told on any page.
/// </summary>
public sealed class BackgroundSettingsViewModel
{
    private readonly BackgroundProcesses _processes;
    private readonly SnackbarQueue _messages;
    private readonly ExternalServices _services;
    private readonly IExtractorRuntime? _extractor;
    private readonly INavigator? _navigator;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundSettingsViewModel"/> class.
    /// </summary>
    public BackgroundSettingsViewModel(BackgroundSwitches switches, BackgroundProcesses processes, SnackbarQueue messages, ExternalServices services,
        AlbumQualityViewModel? albums = null, WishlistRecheckViewModel? wishlist = null, PodcastConsent? podcasts = null, AppUpdateViewModel? updates = null,
        IExtractorRuntime? extractor = null, SoulseekMarks? marks = null, INavigator? navigator = null)
    {
        (Switches, _processes, _messages, _services, _extractor) = (switches, processes, messages, services, extractor);
        (Albums, Wishlist, Podcasts, Updates) = (albums, wishlist, podcasts, updates);
        (Marks, _navigator) = (marks, navigator);
        processes.Finished += (process, result) => _messages.Show(new SnackbarMessage(BackgroundTexts.Result(Name(process), result)));
    }

    /// <summary>
    /// Raised on the thread of the screen when a switch may have changed, here or on another page.
    /// </summary>
    public event Action? Changed;

    internal BackgroundSwitches Switches { get; }

    internal AlbumQualityViewModel? Albums { get; }

    internal WishlistRecheckViewModel? Wishlist { get; }

    internal PodcastConsent? Podcasts { get; }

    internal AppUpdateViewModel? Updates { get; }

    /// <summary>
    /// «Отметки Soulseek»: the tracks the owner asked to find in better quality.
    /// </summary>
    internal SoulseekMarks? Marks { get; }

    internal bool HasExtractor => _extractor is not null;

    /// <summary>
    /// The same choice as «Кандидаты "Открытий"» in «Внешние сервисы»: the search, and the receiving of what it finds.
    /// </summary>
    internal bool NewMusic
    {
        get => _services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates);
        set => _services.SetDiscoveryCandidatesEnabled(value);
    }

    internal bool Releases
    {
        get => _services.IsOperationEnabled(OutboundOperation.NewReleases);
        set => _services.SetNewReleasesEnabled(value);
    }

    internal bool Extractor
    {
        get => _extractor?.Status.AutomaticUpdates == true;
        set => _extractor?.SetAutomaticUpdates(value);
    }

    /// <summary>
    /// The name of a process, the same as on its switch.
    /// </summary>
    internal static string Name(BackgroundProcess process) => process switch
    {
        BackgroundProcess.Editions => BackgroundTexts.Editions,
        BackgroundProcess.NewMusic => BackgroundTexts.NewMusic,
        BackgroundProcess.Releases => BackgroundTexts.Releases,
        BackgroundProcess.AlbumQuality => AlbumQualityTexts.Switch,
        BackgroundProcess.Wishlist => BackgroundTexts.Wishlist,
        BackgroundProcess.Podcasts => Strings.Podcasts_Night,
        BackgroundProcess.Analysis => BackgroundTexts.Analysis,
        BackgroundProcess.AppUpdate => Strings.Updates_Automatic,
        BackgroundProcess.Tidy => BackgroundTexts.Tidy,
        _ => Strings.PrivacyAutomatic,
    };

    /// <summary>
    /// Runs a process right now and tells what came of it.
    /// </summary>
    /// <param name="process">
    /// The process.
    /// </param>
    /// <param name="isOn">
    /// Whether its switch is on.
    /// </param>
    internal void Start(BackgroundProcess process, bool isOn) =>
        _messages.Show(new SnackbarMessage(isOn ? BackgroundTexts.Start(Name(process), _processes.Start(process)) : BackgroundTexts.Off(Name(process))));

    internal void OpenMarks() => _navigator?.Open(new SoulseekMarksRef());

    internal void StartObserving()
    {
        Switches.Changed += Raise;
        if (Marks is not null)
        {
            Marks.Changed += Raise;
            // The consent is read once after the start of the app.
            if (!Marks.Ready.IsCompleted)
                _ = Marks.Ready.ContinueWith(_ => Raise(), TaskScheduler.Default);
        }
        _services.OperationToggled += OnToggled;
        if (_extractor is not null) _extractor.StatusChanged += OnToggled;
        if (Updates is not null)
        {
            Updates.Changed += Raise;
            Updates.StartObserving();
        }
    }

    internal void StopObserving()
    {
        Switches.Changed -= Raise;
        if (Marks is not null) Marks.Changed -= Raise;
        _services.OperationToggled -= OnToggled;
        if (_extractor is not null) _extractor.StatusChanged -= OnToggled;
        if (Updates is not null)
        {
            Updates.Changed -= Raise;
            Updates.StopObserving();
        }
    }

    private void OnToggled(object? sender, EventArgs args) => Raise();

    private void Raise() => UiThread.Run(() => Changed?.Invoke());
}
