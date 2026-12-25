using System.Reflection;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Updates;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Desktop.Extractor;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Desktop.Shell;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Desktop;

/// <summary>
/// The container of the desktop client: the shared services and the ports of the desktop.
/// </summary>
internal static class DesktopServices
{
    /// <summary>
    /// The version of this build.
    /// </summary>
    public static string Version { get; } = typeof(DesktopServices).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion.Split('+')[0] ?? "";

    /// <summary>
    /// Builds the container.
    /// </summary>
    /// <param name="folders">
    /// The private folders.
    /// </param>
    /// <param name="settings">
    /// The settings of this computer.
    /// </param>
    /// <param name="language">
    /// The language of the interface.
    /// </param>
    /// <param name="options">
    /// What the command line asked for.
    /// </param>
    /// <param name="extractor">
    /// The yt-dlp of this computer, or <c>null</c>.
    /// </param>
    /// <returns>
    /// The container.
    /// </returns>
    public static ServiceProvider Build(DesktopFolders folders, FileSettings settings, DesktopLanguage language, DesktopOptions options, YtDlpProgram? extractor)
    {
        var services = new ServiceCollection();
        var app = folders.App;
        services.AddPocketMusic(app);
        services.AddLogging(logging => logging.SetMinimumLevel(options.Verbose ? LogLevel.Debug : LogLevel.Information));
        if (options.Verbose)
            services.AddSingleton<ILoggerProvider, ConsoleLog>();

        // The settings, the window and the system.
        services.AddSingleton(folders);
        services.AddSingleton<IAppSettings>(settings);
        services.AddSingleton<IAppLanguage>(language);
        services.AddSingleton(language);
        services.AddSingleton<MainWindow>();
        services.AddSingleton<Tray>();
        var package = DesktopPackage.Find();
        services.AddSingleton<WindowBehavior>(sp => new(settings, sp.GetRequiredService<ILogger<WindowBehavior>>(), program: package?.Path));
        if (package is not null)
            AddUpdates(services, folders, package);
        services.AddSingleton<Settings.IWindowBehavior>(sp => sp.GetRequiredService<WindowBehavior>());
        services.AddSingleton<Func<Window?>>(sp => () => sp.GetRequiredService<MainWindow>().Begin(options.Hidden));
        services.AddSingleton<Mpris>();
        services.AddSingleton<WindowPorts>();
        services.AddSingleton<IShareText>(sp => sp.GetRequiredService<WindowPorts>());
        services.AddSingleton<IShareImage>(sp => sp.GetRequiredService<WindowPorts>());
        services.AddSingleton<ISourceLinkLauncher>(sp => sp.GetRequiredService<WindowPorts>());
        services.AddSingleton<IImagePicker>(sp => sp.GetRequiredService<WindowPorts>());
        services.AddSingleton<IAppLifecycle>(sp => sp.GetRequiredService<WindowPorts>());
        services.AddSingleton(new HostAppearance(_ => { }, _ => { }, () => null, () => TimeSpan.FromMilliseconds(500)));
        services.AddSingleton<NothingOfAPhone>();
        services.AddSingleton<IHaptics>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<IMotionPreferences>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<IAccessibilityTimeouts>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<IAccessibilityAnnouncer>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<IMediaIndexNotifier>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<ISystemGestureInsets>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<ISystemPanels>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<DesktopMaintenance>();
        services.AddSingleton<Core.Background.IBackgroundRunner>(sp => sp.GetRequiredService<DesktopMaintenance>());
        services.AddSingleton<IUpgradeScheduler>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<Core.Acquisition.IMaintenanceScheduler>(sp => sp.GetRequiredService<DesktopMaintenance>());
        // A computer has the power for the app and for the work behind it at once.
        services.AddSingleton(new AppPresence { WorksBeside = true });
        services.AddSingleton<Core.Acquisition.WishlistRecheck.IRecheckScheduler>(sp => sp.GetRequiredService<NothingOfAPhone>());
        services.AddSingleton<INetworkStatus, DesktopNetwork>();
        services.AddSingleton(sp => new DesktopConditions(sp.GetRequiredService<IStorageAccess>(), new(sp.GetRequiredService<IPlaybackService>),
            sp.GetRequiredService<INetworkStatus>()));
        services.AddSingleton<IAnalysisConditions>(sp => sp.GetRequiredService<DesktopConditions>());
        services.AddSingleton<IUpgradeConditions>(sp => sp.GetRequiredService<DesktopConditions>());
        services.AddSingleton<IPowerStatus>(sp => sp.GetRequiredService<DesktopConditions>());
        services.AddSingleton<IThermalStatus>(sp => sp.GetRequiredService<DesktopConditions>());
        services.AddSingleton<ITrafficMeter>(sp => sp.GetRequiredService<DesktopConditions>());
        services.AddSingleton(new LibraryScrollProbe(() => false));

        // The collection.
        services.AddSingleton(sp => new DesktopStorage(settings, folders.Collection, sp.GetRequiredService<ILogger<DesktopStorage>>()));
        services.AddSingleton<IStorageAccess>(sp => sp.GetRequiredService<DesktopStorage>());
        services.AddSingleton<IPublishFileSystem, DesktopFiles>();
        services.AddSingleton<FormerFolderFiles>();
        services.AddSingleton<ICrashPoint, NoCrashPoint>();
        services.AddSingleton<FolderWatcher>();
        services.AddSingleton<IImportStreams, DesktopImportStreams>();

        // The pictures.
        services.AddSingleton<IThumbnailRenderer, SkiaThumbnailRenderer>();
        services.AddSingleton<SkiaArtworkPalette>();
        services.AddSingleton<IArtworkPalette>(sp => sp.GetRequiredService<SkiaArtworkPalette>());
        services.AddSingleton(sp => new SharedImageFiles(Path.Combine(app.Cache, "shared"), sp.GetRequiredService<TimeProvider>()));

        // The sync with a phone.
        services.AddSingleton<Core.Sync.ISyncKeeper>(new Core.Sync.PlainSyncKeeper(Environment.MachineName));

        // The secrets.
        services.AddSingleton<IDeviceKeyWrapper>(sp => new DesktopKeyWrapper(
            OperatingSystem.IsLinux() ? new SecretService("PocketMusic data key", sp.GetRequiredService<ILogger<SecretService>>()) : new NoKeyring(),
            new KeyFile(Path.Combine(app.NoBackup, "device.key")), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new SecretStore(Path.Combine(app.NoBackup, "secrets.bin"), sp.GetRequiredService<IDeviceKeyWrapper>(),
            sp.GetRequiredService<ILogger<SecretStore>>()));
        services.AddSingleton<IAeadCipher, BclAeadCipher>();

        AddAnalysis(services, app);
        AddNetwork(services, app, extractor);
        AddPlayback(services, options);

        // The settings pages.
        services.AddSingleton(sp => new SettingsCache(app.Cache, sp.GetRequiredService<ThumbnailCache>(), () =>
        {
            sp.GetRequiredService<SkiaArtworkPalette>().Clear();
            sp.GetRequiredService<BackgroundCache>().Clear();
        }, sp.GetRequiredService<ILogger<SettingsCache>>(), sp.GetRequiredService<INetworkTrackCache>()));
        services.AddSingleton(new InstalledVersion(Version, 1));
        services.AddSingleton<DesktopDiagnostics>();
        services.AddSingleton<ISettingsDiagnostics>(sp => sp.GetRequiredService<DesktopDiagnostics>());
        services.AddSingleton<IDiagnosticsExport>(sp => sp.GetRequiredService<DesktopDiagnostics>());
        return services.BuildServiceProvider();
    }

    private static void AddAnalysis(IServiceCollection services, AppFolders app)
    {
        services.AddSingleton(sp => new DecodeGuard(Path.Combine(app.Files, "decode-guard"), sp.GetRequiredService<ILogger<DecodeGuard>>()));
        services.AddSingleton(sp => new DecodeRecovery(sp.GetRequiredService<DecodeGuard>(), sp.GetRequiredService<AnalysisStore>(),
            path => CollectionPaths.IsInside(Path.GetFullPath(path), app.Files), sp.GetRequiredService<ILogger<DecodeRecovery>>()));
        services.AddSingleton<NoSoundAnalysis>();
        services.AddSingleton<IAudioAnalyzer>(sp => sp.GetRequiredService<NoSoundAnalysis>());
        services.AddSingleton<ICopyAudioAnalyzer>(sp => sp.GetRequiredService<NoSoundAnalysis>());
        services.AddSingleton<ISoundDecoder>(sp => sp.GetRequiredService<NoSoundAnalysis>());
        services.AddSingleton<Core.Recommendations.Fragments.IFragmentDecoder>(sp => sp.GetRequiredService<NoSoundAnalysis>());
        services.AddSingleton<IEmbeddingModel>(sp => sp.GetRequiredService<NoSoundAnalysis>());
        services.AddSingleton(sp => new SoundModelInstaller(DiscogsEffNet.Spec, Path.Combine(app.NoBackup, "models"),
            sp.GetRequiredService<OutboundHttpClientFactory>().CreateClient(), sp.GetRequiredService<Core.Acquisition.IDownloadFiles>().FreeSpace,
            sp.GetRequiredService<INetworkStatus>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SoundModelInstaller>>(),
            mayDownload: false));
        services.AddSingleton(new AcoustIdConfiguration(null));
        services.AddSingleton<IMediaVerifier, MpvVerifier>();
    }

    private static void AddUpdates(IServiceCollection services, DesktopFolders folders, DesktopPackage package)
    {
        services.AddSingleton(sp => new AppUpdater(sp.GetRequiredService<OutboundHttpClientFactory>().CreateClient(), Path.Combine(folders.Cache, "updates"), Version,
            sp.GetRequiredService<INetworkStatus>(), sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<IAppSettings>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AppUpdater>>(), package.Source));
        services.AddSingleton<Settings.IAppInstaller>(sp => new DesktopInstaller(package, () => sp.GetRequiredService<MainWindow>().Quit(),
            sp.GetRequiredService<ILogger<DesktopInstaller>>()));
        services.AddSingleton<Settings.AppUpdateViewModel>();
    }

    private static void AddNetwork(IServiceCollection services, AppFolders app, YtDlpProgram? extractor)
    {
        services.AddSingleton<OutboundHttpClientFactory>();
        services.AddSingleton(sp => new OutboundBoundary(sp.GetRequiredService<OutboundJournal>(), sp.GetRequiredService<ExternalServices>(),
            () => sp.GetRequiredService<INetworkStatus>().IsUnmetered, sp.GetRequiredService<ILogger<OutboundBoundary>>(),
            () => sp.GetRequiredService<INetworkStatus>().IsTariffFree));
        services.AddSingleton(sp => new YtDlpHost(extractor ?? new("yt-dlp", "2000.01.01", null), Path.Combine(app.NoBackup, "extractor"),
            () => sp.GetRequiredService<INetworkStatus>().IsConnected, sp.GetRequiredService<ILogger<YtDlpHost>>()));
        services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<YtDlpHost>();
            var logger = sp.GetRequiredService<ILogger<ExtractorRuntime>>();
            // The app brings no copy of its own and never updates the one of the owner: the key and the address of the check are not used.
            var store = new ExtractorVersionStore(host.Versions, host.Version, () => new MemoryStream(), logger);
            return new ExtractorRuntime(store, host, sp.GetService<IExtractorVersionReferences>(), sp.GetRequiredService<OutboundHttpClientFactory>().CreateClient(),
                sp.GetRequiredService<OutboundBoundary>(), [], "", "", host.Staging, host.Key, host.HasNetwork, sp.GetRequiredService<IAppSettings>(),
                sp.GetRequiredService<TimeProvider>(), logger);
        });
        services.AddSingleton<IExtractorRuntime>(sp => sp.GetRequiredService<ExtractorRuntime>());
        services.AddSingleton<IBackgroundWork, DesktopDownloads>();
        services.AddSingleton(sp => new ConnectionRouteLog(sp.GetRequiredService<ILogger<ConnectionRouteLog>>(), _ => []));

        if (extractor is null)
        {
            // Without yt-dlp there are no streams: tracks outside the collection are not played here.
            services.AddSingleton<NoNetworkTracks>();
            services.AddSingleton<INetworkTrackCache>(sp => sp.GetRequiredService<NoNetworkTracks>());
            services.AddSingleton<INetworkPrefetcher>(sp => sp.GetRequiredService<NoNetworkTracks>());
            services.AddSingleton<INetworkStockFiller>(sp => sp.GetRequiredService<NoNetworkTracks>());
            services.AddSingleton<INetworkTrackAccess>(sp => sp.GetRequiredService<NoNetworkTracks>());
        }
        else
        {
            services.AddSingleton<NetworkTrackStreams>();
            services.AddSingleton(sp => new NetworkTrackCache(Path.Combine(app.Cache, NetworkTrackCache.Folder),
                sp.GetRequiredService<ISettingsStore>().Get(NetworkTrackSettings.CacheLimit) * 1024L * 1024, sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<NetworkTrackCache>>(), sp.GetRequiredService<NetworkTrackStreams>,
                holds => sp.GetRequiredService<NetworkTrackStreams>().ForStock(holds)));
            services.AddSingleton<INetworkTrackCache>(sp => sp.GetRequiredService<NetworkTrackCache>());
            services.AddSingleton<INetworkPrefetcher>(sp => sp.GetRequiredService<NetworkTrackCache>());
            services.AddSingleton<INetworkStockFiller>(sp => sp.GetRequiredService<NetworkTrackCache>());
            // Without the measurement of the loudness, which is not made here: a track keeps the gain a phone has measured, or the estimated one.
            services.AddSingleton<INetworkPlayback>(sp => new NetworkPlayback(sp.GetRequiredService<INetworkTrackAccess>(), sp.GetRequiredService<NetworkStreamResolver>(),
                sp.GetRequiredService<INetworkTrackCache>(), sp.GetRequiredService<INetworkPrefetcher>(), sp.GetRequiredService<NetworkTrackStore>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkPlayback>>(), sp.GetRequiredService<NetworkStartTimeline>()));
        }

        services.AddSingleton(sp => new NetworkStock(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<Core.Recommendations.RecommendationService>(),
            sp.GetRequiredService<NetworkStreamResolver>(), sp.GetRequiredService<INetworkTrackCache>(), sp.GetRequiredService<INetworkStockFiller>(),
            sp.GetRequiredService<INetworkTrackAccess>(), sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<NetworkTrackKeeper>(),
            sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<IAppSettings>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStock>>(),
            token => sp.GetRequiredService<NetworkPoolJob>().RunAsync(token)));
    }

    private static void AddPlayback(IServiceCollection services, DesktopOptions options)
    {
        services.AddSingleton<EpisodeStream>();
        services.AddSingleton<IAppThread, InterfaceThread>();
        services.AddSingleton<AppStreams>();
        services.AddSingleton<IStreamOpener>(sp => sp.GetRequiredService<AppStreams>());
        services.AddSingleton(sp =>
        {
            var clock = sp.GetRequiredService<TimeProvider>();
            var thread = sp.GetRequiredService<IAppThread>();
            var streams = sp.GetRequiredService<AppStreams>();
            var tracks = sp.GetService<NetworkTrackCache>();
            NetworkSource? Find(string address) => NetworkTrackIds.IdOf(address) is { } id ? tracks?.Open(id) : streams.Find(address);
            MpvDeck Deck() => new(new MpvCore(clock, options.AudioOutput, "Pocket Music", Find), thread.Post, clock);
            return new MpvPlayer(Deck(), Deck(), streams);
        });
        services.AddSingleton(sp => new ListeningJournal(sp.GetRequiredService<PlayEventRepository>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ListeningJournal>>(), sp.GetRequiredService<JournalTuning>()));
        services.AddSingleton<PlayerInUse>();
        services.AddSingleton<IPlayingTracks>(sp => sp.GetRequiredService<PlayerInUse>());
        services.AddSingleton<PlaybackSources>();
        services.AddSingleton<DesktopPlaybackService>();
        // Everything the app plays goes to the device that was chosen: this one, or a paired phone.
        services.AddSingleton(sp =>
        {
            var thread = sp.GetRequiredService<IAppThread>();
            return new Core.Sync.RemotePlayback(sp.GetRequiredService<DesktopPlaybackService>(), () => ActivatorUtilities.CreateInstance<Core.Sync.RemoteParts>(sp),
                sp.GetRequiredService<PlaybackChoices>(), action =>
                {
                    if (thread.IsCurrent)
                        action();
                    else
                        thread.Post(action);
                }, sp.GetRequiredService<ILogger<Core.Sync.RemotePlayback>>());
        });
        services.AddSingleton<ChosenPlayer>();
        services.AddSingleton<IPlaybackService>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
        services.AddSingleton<IControlledPlayer>(sp => sp.GetRequiredService<DesktopPlaybackService>());
        services.AddSingleton<Core.Sync.RemoteHost>();
        services.AddSingleton<Core.Sync.RemoteFollow>();
        services.AddSingleton<IPlayerVolume>(sp => sp.GetRequiredService<ChosenPlayer>());
        services.AddSingleton<IQueueTransfer>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
        services.AddSingleton<IPlaybackReset>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
        services.AddSingleton<IPreviewPlayback>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
        services.AddSingleton<IRadioPlayback>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
        services.AddSingleton<IPodcastPlayback>(sp => sp.GetRequiredService<Core.Sync.RemotePlayback>());
    }

    private sealed class NoKeyring : IKeyPlace
    {
        public byte[]? Read() => null;

        public bool Write(byte[] key) => false;

        public void Delete()
        {
        }
    }
}
