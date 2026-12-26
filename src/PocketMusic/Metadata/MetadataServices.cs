using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Metadata;

/// <summary>
/// The registrations of the lyrics and credits services. They live here, not in the Android host, so that a desktop test builds the
/// same container the app does and sees that both steps of the enrichment are wired.
/// </summary>
public static class MetadataServices
{
    /// <summary>
    /// Registers the client of LRCLIB (one audited client, paced to what LRCLIB allows, which looks at the switch again when a request's
    /// turn comes), the lyrics of YouTube Music, the lyrics finder and the track credits, with the interfaces the screens use.
    /// </summary>
    /// <param name="services">
    /// The container of the app; the outbound boundary, the metadata cache, the MusicBrainz client, the library writer and the
    /// lyrics repository are registered there already.
    /// </param>
    /// <returns>
    /// The same container.
    /// </returns>
    public static IServiceCollection AddLyricsAndCredits(IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var tuning = sp.GetRequiredService<MetadataTuning>();
            var switches = sp.GetRequiredService<ExternalServices>();
            var time = sp.GetRequiredService<TimeProvider>();
            return new LrclibClient(
                sp.GetRequiredService<OutboundHttpClientFactory>().CreateClient(transport =>
                    new HostRequestSpacing(transport, tuning.LyricsRequestInterval, time, LrclibClient.Host, () => switches.IsEnabled(OutboundProvider.Lrclib))),
                sp.GetRequiredService<MetadataUserAgent>(), tuning, time, sp.GetRequiredService<ILogger<LrclibClient>>());
        });
        services.AddSingleton<YouTubeMusicLyrics>();
        services.AddSingleton<LyricsFinder>();
        services.AddSingleton<ILyricsFinder>(sp => sp.GetRequiredService<LyricsFinder>());
        services.AddSingleton<TrackCredits>();
        services.AddSingleton<ITrackCredits>(sp => sp.GetRequiredService<TrackCredits>());
        return services;
    }
}
