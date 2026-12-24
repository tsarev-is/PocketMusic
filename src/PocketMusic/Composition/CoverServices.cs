using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Composition;

internal static class CoverServices
{
    internal static void Register(IServiceCollection services)
    {
        services.AddSingleton<YouTubeMusicClient>();
        services.AddSingleton<YouTubeHealth>();
        services.AddSingleton<YouTubeAlbums>();
        services.AddSingleton<YtDlpSearchFallback>();
        services.AddSingleton<YouTubeMusicSearch>();
        services.AddSingleton<YouTubeArtwork>();
        services.AddSingleton<IArtworkSource>(sp => sp.GetRequiredService<YouTubeArtwork>());
        services.AddSingleton<YouTubeCoverSource>();
        services.AddSingleton<DownloadCoverService>();
        services.AddSingleton<DownloadCoverRepair>();
        services.AddSingleton<CoverPolicy>();
        services.AddSingleton<CoverRefreshWork>();
    }
}
