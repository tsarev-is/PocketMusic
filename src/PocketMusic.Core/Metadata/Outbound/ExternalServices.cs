using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Reads and writes the preferences shared by the privacy screens and outbound boundary.
/// </summary>
public sealed class ExternalServices(IAppSettings settings)
{
    internal const string AutomaticUpdateKey = "extractor.automatic";

    /// <summary>
    /// Whether scheduled extractor checks are enabled.
    /// </summary>
    public bool AutomaticUpdates => settings.Get(AutomaticUpdateKey) != "off";

    /// <summary>
    /// Returns the preference used by every operation that targets the provider.
    /// </summary>
    public bool IsEnabled(OutboundProvider provider) =>
        Preference(provider) is not { } key || settings.Get(key) != "off";

    /// <summary>
    /// Raised after a service is switched on or off (the work that waited for it is queued again).
    /// </summary>
    public event EventHandler<ServiceToggledEventArgs>? Toggled;

    /// <summary>
    /// Changes the preference for a switchable service.
    /// </summary>
    public void SetEnabled(OutboundProvider provider, bool enabled)
    {
        var key = Preference(provider) ?? throw new ArgumentOutOfRangeException(nameof(provider));
        var was = IsEnabled(provider);
        settings.Set(key, enabled ? "on" : "off");
        if (was != enabled)
        {
            Toggled?.Invoke(this, new ServiceToggledEventArgs(provider, enabled));
        }
    }

    private static string? Preference(OutboundProvider provider) => provider switch
    {
        OutboundProvider.AcoustID => "privacy.acoustid",
        OutboundProvider.MusicBrainz => "privacy.musicbrainz",
        OutboundProvider.CoverArtArchive => "privacy.cover-art",
        OutboundProvider.Lrclib => "privacy.lrclib",
        OutboundProvider.YouTubeMusic or OutboundProvider.YouTube => "source.youtube-music",
        OutboundProvider.Bandcamp => "source.bandcamp",
        _ => null,
    };
}

/// <summary>
/// A service was switched on or off.
/// </summary>
/// <param name="provider">
/// The service.
/// </param>
/// <param name="enabled">
/// Whether it is on now.
/// </param>
public sealed class ServiceToggledEventArgs(OutboundProvider provider, bool enabled) : EventArgs
{
    /// <summary>
    /// Gets the service.
    /// </summary>
    public OutboundProvider Provider { get; } = provider;

    /// <summary>
    /// Gets whether the service is on now.
    /// </summary>
    public bool Enabled { get; } = enabled;
}
