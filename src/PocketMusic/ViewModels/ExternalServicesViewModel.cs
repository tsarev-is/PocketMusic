using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the outbound service switches and their data disclosures.
/// </summary>
public sealed class ExternalServicesViewModel(ExternalServices services, IExtractorRuntime runtime) : ObservableObject
{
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
