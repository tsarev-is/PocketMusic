using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the outbound service switches and their data disclosures.
/// </summary>
public sealed partial class ExternalServicesViewModel(ExternalServices services, IExtractorRuntime runtime, Core.Metadata.AcoustId.AcoustIdAccount? account = null, ILogger<ExternalServicesViewModel>? logger = null,
    Downloads.WishlistRecheckViewModel? recheck = null, InternetRadio.RadioConsentViewModel? radio = null, Podcasts.PodcastConsent? podcasts = null,
    Core.Settings.ISettingsStore? settings = null) : ObservableObject
{
    /// <summary>
    /// Keeps «Поток трека из сети», which is a setting of the recommendations.
    /// </summary>
    internal Core.Settings.ISettingsStore? Settings => settings;

    /// <summary>
    /// «Перепроверка желаемого» and its daily limit, the same model as in «Желаемое».
    /// </summary>
    internal Downloads.WishlistRecheckViewModel? Recheck => recheck;

    internal Podcasts.PodcastConsent? Podcasts => podcasts;

    /// <summary>
    /// The consent «Интернет-радио» and «Радио только по Wi-Fi».
    /// </summary>
    internal InternetRadio.RadioConsentViewModel? Radio => radio;

    private bool _changingCoverSources;

    internal Task CoverPermissionsReady => services.CoverPermissionsReady;

    internal event EventHandler CoverSourcesChanged
    {
        add => services.CoverFromSourcesChanged += value;
        remove => services.CoverFromSourcesChanged -= value;
    }

    /// <summary>
    /// Whether source cover lookup is enabled.
    /// </summary>
    public bool CoverSourcesEnabled => services.CoverFromSourcesEnabled;
    /// <summary>
    /// Whether the source cover permission can be changed.
    /// </summary>
    public bool CanChangeCoverSources => !_changingCoverSources && services.CoverPermissionsReady.IsCompletedSuccessfully;

    /// <summary>
    /// Saves the opposite of the current source cover permission.
    /// </summary>
    public async Task ToggleCoverSourcesAsync()
    {
        if (!CanChangeCoverSources)
            return;
        _changingCoverSources = true;
        OnPropertyChanged(nameof(CanChangeCoverSources));
        try
        {
            await services.SetCoverFromSourcesAsync(!CoverSourcesEnabled);
            OnPropertyChanged(nameof(CoverSourcesEnabled));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger?.LogWarning(ex, "The cover source switch could not be saved.");
        }
        finally
        {
            _changingCoverSources = false;
            OnPropertyChanged(nameof(CanChangeCoverSources));
        }
    }

    /// <summary>
    /// Whether fingerprint lookup is enabled in the outbound service settings.
    /// </summary>
    public bool AcoustIdEnabled
    {
        get => services.IsEnabled(OutboundProvider.AcoustID);
        set { services.SetEnabled(OutboundProvider.AcoustID, value); OnPropertyChanged(); }
    }

    /// <summary>
    /// Whether this host supplies AcoustID credential controls.
    /// </summary>
    public bool HasAccount => account != null;

    [ObservableProperty] private string _keyHint = string.Empty;
    [ObservableProperty] private string _keyAction = Strings.AcoustIdAdd;
    [ObservableProperty] private bool _canEditKey;
    [ObservableProperty] private bool _editingKey;
    [ObservableProperty] private string _keyInput = string.Empty;

    internal void StartObserving()
    {
        if (account == null) return;
        account.Changed += OnAccountChanged;
        _ = RefreshKeyAsync();
    }

    internal void StopObserving()
    {
        if (account != null) account.Changed -= OnAccountChanged;
        EditingKey = false;
        KeyInput = string.Empty;
    }

    private void OnAccountChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(async () => await RefreshKeyAsync());

    private async Task RefreshKeyAsync()
    {
        if (account == null) return;
        try
        {
            var status = await account.StatusAsync();
            CanEditKey = status.Block != "application";
            if (!CanEditKey) EditingKey = false;
            KeyAction = status.HasKey ? Strings.AcoustIdEdit : Strings.AcoustIdAdd;
            KeyHint = status.Block switch
            {
                "application" => Strings.AcoustIdApplication,
                "rejected" => Strings.AcoustIdRejected,
                "required" => Strings.AcoustIdRequired,
                _ => status.HasKey ? Strings.AcoustIdSaved : Strings.AcoustIdOptional,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { KeyHint = Strings.AcoustIdLoadError; }
    }

    [RelayCommand]
    private void EditKey() => EditingKey = CanEditKey;

    [RelayCommand]
    private async Task SaveKeyAsync()
    {
        if (!CanEditKey || account == null || string.IsNullOrWhiteSpace(KeyInput)) return;
        try
        {
            await account.SaveAsync(KeyInput);
            KeyInput = string.Empty;
            EditingKey = false;
            await RefreshKeyAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { KeyHint = Strings.AcoustIdSaveError; }
    }

    /// <summary>
    /// Screen title.
    /// </summary>
    public string Title => Strings.PrivacyServicesTitle;

    /// <summary>
    /// Name of the metadata service.
    /// </summary>
    public string MusicBrainz => Strings.PrivacyMusicBrainz;

    /// <summary>
    /// Name of the artwork service.
    /// </summary>
    public string CoverArt => Strings.PrivacyCoverArtArchive;

    /// <summary>
    /// Label for the scheduled extractor check.
    /// </summary>
    public string Automatic => Strings.PrivacyAutomatic;

    /// <summary>
    /// Discloses which metadata is sent to MusicBrainz.
    /// </summary>
    public string MusicBrainzHint => Strings.PrivacyMusicBrainzHint + " " + Strings.PrivacyMusicBrainzCreditsHint;

    /// <summary>
    /// Discloses which identifier is sent to the artwork service.
    /// </summary>
    public string CoverArtHint => Strings.PrivacyCoverHint;

    /// <summary>
    /// Gets the label of the LRCLIB switch.
    /// </summary>
    public string Lrclib => Strings.PrivacyLrclib;

    /// <summary>
    /// Gets what the LRCLIB switch sends and when.
    /// </summary>
    public string LrclibHint => Strings.PrivacyLrclibHint;

    /// <summary>
    /// Gets or sets whether lyrics are looked for in LRCLIB (on by default). Switching it on queues the tracks imported meanwhile;
    /// lyrics in the tags of the files work either way.
    /// </summary>
    public bool LrclibEnabled
    {
        get => services.IsEnabled(OutboundProvider.Lrclib);
        set { services.SetEnabled(OutboundProvider.Lrclib, value); OnPropertyChanged(); }
    }

    /// <summary>
    /// Explains the scheduled check and its self-test.
    /// </summary>
    public string AutomaticHint => Strings.PrivacyUpdateHint;

    /// <summary>
    /// Whether metadata requests to MusicBrainz are enabled.
    /// </summary>
    public bool MusicBrainzEnabled
    {
        get => services.IsEnabled(OutboundProvider.MusicBrainz);
        set { services.SetEnabled(OutboundProvider.MusicBrainz, value); OnPropertyChanged(); }
    }

    /// <summary>
    /// Whether artwork requests are enabled.
    /// </summary>
    public bool CoverArtEnabled
    {
        get => services.IsEnabled(OutboundProvider.CoverArtArchive);
        set { services.SetEnabled(OutboundProvider.CoverArtArchive, value); OnPropertyChanged(); }
    }

    /// <summary>
    /// «Похожесть и новые релизы»: the daily questions about similar artists of the library and about new releases of the subscriptions.
    /// </summary>
    public bool NewReleasesEnabled
    {
        get => services.IsOperationEnabled(OutboundOperation.NewReleases);
        set { services.SetNewReleasesEnabled(value); OnPropertyChanged(); }
    }

    /// <summary>
    /// «Кандидаты "Открытий"»: the weekly night search for artists and releases outside the collection.
    /// </summary>
    public bool DiscoveryCandidatesEnabled
    {
        get => services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates);
        set { services.SetDiscoveryCandidatesEnabled(value); OnPropertyChanged(); }
    }

    /// <summary>
    /// «Загрузки по подпискам»: the automatic downloads of new releases of the subscriptions.
    /// </summary>
    public bool SubscriptionDownloadsEnabled
    {
        get => services.SubscriptionDownloadsEnabled;
        set { services.SetSubscriptionDownloadsEnabled(value); OnPropertyChanged(); }
    }

    /// <summary>
    /// Whether the extractor checks for updates automatically.
    /// </summary>
    public bool AutomaticEnabled
    {
        get => runtime.Status.AutomaticUpdates;
        set { runtime.SetAutomaticUpdates(value); OnPropertyChanged(); }
    }

    /// <summary>
    /// Watches the switches for changes made elsewhere («Включить» on the lyrics page or in «О треке»), so that a page that stays
    /// open shows what is in force and a tap on it does not switch the service back.
    /// </summary>
    /// <param name="changed">
    /// Called on the thread that switched the service.
    /// </param>
    /// <returns>
    /// Stops watching.
    /// </returns>
    public IDisposable WatchServices(Action changed)
    {
        void OnToggled(object? sender, ServiceToggledEventArgs args) => changed();
        services.Toggled += OnToggled;
        return new Unwatch(() => services.Toggled -= OnToggled);
    }

    private sealed class Unwatch(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
