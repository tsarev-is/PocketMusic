using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the outbound service switches and their data disclosures.
/// </summary>
public sealed partial class ExternalServicesViewModel(ExternalServices services, IExtractorRuntime runtime, Core.Metadata.AcoustId.AcoustIdAccount? account = null) : ObservableObject
{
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
    public string MusicBrainzHint => Strings.PrivacyMusicBrainzHint;

    /// <summary>
    /// Discloses which identifier is sent to the artwork service.
    /// </summary>
    public string CoverArtHint => Strings.PrivacyCoverHint;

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
    /// Whether the extractor checks for updates automatically.
    /// </summary>
    public bool AutomaticEnabled
    {
        get => runtime.Status.AutomaticUpdates;
        set { runtime.SetAutomaticUpdates(value); OnPropertyChanged(); }
    }
}
