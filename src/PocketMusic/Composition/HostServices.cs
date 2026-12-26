using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sync;
using PocketMusic.Core.Updates;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;

namespace PocketMusic.Composition;

/// <summary>
/// The services every head has and builds around a port of its own.
/// </summary>
public static class HostServices
{
    /// <summary>
    /// Registers the player: everything the app plays goes to the device that was chosen, this one or a paired one, and a paired device controls
    /// the player of this one.
    /// </summary>
    /// <typeparam name="TPlayer">
    /// The player of this device, which the head registers.
    /// </typeparam>
    /// <param name="services">
    /// The services of the head.
    /// </param>
    /// <param name="post">
    /// Gives what runs an action on the thread of the player: at once when the caller is on it.
    /// </param>
    public static void AddPlayer<TPlayer>(this IServiceCollection services, Func<IServiceProvider, Action<Action>> post)
        where TPlayer : class, IControlledPlayer
    {
        services.AddSingleton(sp => new RemotePlayback(sp.GetRequiredService<TPlayer>(), () => ActivatorUtilities.CreateInstance<RemoteParts>(sp),
            sp.GetRequiredService<PlaybackChoices>(), post(sp), sp.GetRequiredService<ILogger<RemotePlayback>>()));
        services.AddSingleton<IPlaybackService>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IQueueTransfer>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IPlaybackReset>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IPreviewPlayback>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IRadioPlayback>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IPodcastPlayback>(sp => sp.GetRequiredService<RemotePlayback>());
        services.AddSingleton<IControlledPlayer>(sp => sp.GetRequiredService<TPlayer>());
        services.AddSingleton<RemoteHost>();
        services.AddSingleton<RemoteFollow>();
    }

    /// <summary>
    /// Registers the stock of network tracks.
    /// </summary>
    /// <param name="services">
    /// The services of the head.
    /// </param>
    /// <param name="isWarm">
    /// Whether the device is too warm to receive more, where that is known.
    /// </param>
    public static void AddNetworkStock(this IServiceCollection services, Func<bool>? isWarm = null) =>
        services.AddSingleton(sp => new NetworkStock(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<RecommendationService>(),
            sp.GetRequiredService<NetworkStreamResolver>(), sp.GetRequiredService<INetworkTrackCache>(), sp.GetRequiredService<INetworkStockFiller>(),
            sp.GetRequiredService<INetworkTrackAccess>(), sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<NetworkTrackKeeper>(),
            sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<IAppSettings>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStock>>(),
            token => sp.GetRequiredService<NetworkPoolJob>().RunAsync(token), isWarm));

    /// <summary>
    /// Registers the clearing of what can be made again.
    /// </summary>
    /// <param name="services">
    /// The services of the head.
    /// </param>
    /// <param name="folders">
    /// The private folders of the app.
    /// </param>
    /// <param name="clearPalette">
    /// Forgets the colours of the covers.
    /// </param>
    public static void AddSettingsCache(this IServiceCollection services, AppFolders folders, Action<IServiceProvider> clearPalette) =>
        services.AddSingleton(sp => new SettingsCache(folders.Cache, sp.GetRequiredService<ThumbnailCache>(), () =>
        {
            clearPalette(sp);
            sp.GetRequiredService<BackgroundCache>().Clear();
        }, sp.GetRequiredService<ILogger<SettingsCache>>(), sp.GetRequiredService<INetworkTrackCache>()));

    /// <summary>
    /// Registers the updates of the app from its releases on GitHub; the head adds what installs them.
    /// </summary>
    /// <param name="services">
    /// The services of the head.
    /// </param>
    /// <param name="folders">
    /// The private folders of the app.
    /// </param>
    /// <param name="source">
    /// The packages of this system.
    /// </param>
    public static void AddAppUpdater(this IServiceCollection services, AppFolders folders, AppUpdateSource source)
    {
        services.AddSingleton(sp => new AppUpdater(sp.GetRequiredService<OutboundHttpClientFactory>().CreateClient(), Path.Combine(folders.Cache, "updates"),
            sp.GetRequiredService<InstalledVersion>().Name, sp.GetRequiredService<INetworkStatus>(), sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AppUpdater>>(), source));
        services.AddSingleton<AppUpdateViewModel>();
    }
}
