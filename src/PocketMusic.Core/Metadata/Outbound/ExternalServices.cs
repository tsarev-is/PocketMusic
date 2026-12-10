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
    /// Changes the preference for a switchable service.
    /// </summary>
    public void SetEnabled(OutboundProvider provider, bool enabled)
    {
        var key = Preference(provider) ?? throw new ArgumentOutOfRangeException(nameof(provider));
        settings.Set(key, enabled ? "on" : "off");
    }

    private static string? Preference(OutboundProvider provider) => provider switch
    {
        OutboundProvider.MusicBrainz => "privacy.musicbrainz",
        OutboundProvider.CoverArtArchive => "privacy.cover-art",
        OutboundProvider.YouTubeMusic or OutboundProvider.YouTube => "source.youtube-music",
        _ => null,
    };
}
