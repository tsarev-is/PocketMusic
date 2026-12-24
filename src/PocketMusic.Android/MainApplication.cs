using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Sources.Soulseek;
using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Logging;
using PocketMusic.Android.Playback;
using PocketMusic.Android.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Playback;
using PocketMusic.Android.Storage;
using PocketMusic.Android.Work;
using PocketMusic.Android.Extractor;
using PocketMusic.Android.Updates;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.ViewModels;
using PocketMusic.Views;
using PocketMusic.Android.DesignSystem;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using Android.Views;
using AndroidX.Core.View;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Android.Shell;
using PocketMusic.Core.Lyrics;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Android.Diagnostics;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Settings;
using PocketMusic.Settings;
using PocketMusic.Composition;

namespace PocketMusic.Android;

[Application(ExtractNativeLibs = true)]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    /// <summary>
    /// The container shared by every Android component of the app: they all run in this process.
    /// </summary>
    public static IServiceProvider Services => App.Services
        ?? throw new InvalidOperationException("MainApplication has not been created yet.");

    private readonly TaskCompletionSource _libraryRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void RequestLibraryStart() => _libraryRequested.TrySetResult();

    // No AttachBaseContext override here: Application.attachBaseContext runs before the .NET runtime registers its natives, so a
    // managed override crashes the start (UnsatisfiedLinkError, 0.6.4 on the phone, 12.12.2026). Android 13+ already gives the
    // application context the per-app language; OnCreate sets the .NET culture from it.

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        // A change of «App languages» reaches the process here before the activity is made again; Changed does the rest.
        Shell.AndroidLanguage.Apply(this);
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        // The resident extractor keeps a Python with yt-dlp imported: a system short of memory gets it back, and so does a hidden
        // interface (from Android 14 on, UiHidden and Background are the only levels delivered). The process ends off the main looper.
        if (level != TrimMemory.RunningModerate && App.Services?.GetService<PocketMusic.Core.Extractor.ExtractorRuntime>() is { } extractor)
            _ = Task.Run(extractor.Unload);
    }

    public override void OnCreate()
    {
        // The interface language first: every text read from here on (services, notifications, Avalonia) is in it.
        Shell.AndroidLanguage.Apply(this);
        // Library reads start below, before Avalonia claims the UI thread. Hold their updates until it has.
        App.HoldInterfaceUpdates();
        App.Services ??= BuildServices(this);
        Shell.AndroidLanguage.Changed += (_, _) => OnLanguageChanged(this, Services);
        // First, so that a crash anywhere below still reaches the diagnostic log.
        CrashHooks.Install(Services.GetRequiredService<CrashReporter>());
        // The player asks for nothing before this: its services start after the application.
        Com.Pocketmusic.Playback.ConnectionRoutes.Use(PocketMusic.Core.Networking.ConnectionRoutes.Json);
        try
        {
            // Retire the persisted feed job even if the database cannot be opened.
            (GetSystemService(JobSchedulerService) as global::Android.App.Job.JobScheduler)?.Cancel(7004);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Services.GetRequiredService<ILogger<MainApplication>>().LogWarning("Could not cancel retired job 7004 ({ErrorType}).",
                exception.GetType().Name);
        }
        _ = Task.Run(() =>
        {
            Services.GetRequiredService<AndroidProcessExits>().Record();
            // Reads the decode marks the previous process left, before any background decode starts, and shows the held files
            // as interrupted in the library even while analysis waits for the charger.
            _ = Services.GetRequiredService<PocketMusic.Core.Analysis.DecodeRecovery>().EnsureAsync();
        });
        var settings = Services.GetRequiredService<ISettingsStore>();
        try
        {
            if (!Services.GetRequiredService<IStorageAccess>().AwaitingUpgradeGrant)
                Services.GetRequiredService<RestoreSwitcher>().RecoverAtStartup();
            settings.Reload();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Services.GetRequiredService<ILogger<MainApplication>>().LogWarning(exception, "Settings could not be loaded at startup.");
        }
        Services.GetRequiredService<PlaybackSettingsBridge>();
        // A radio goes on also when the system started the process for its notification and no screen is open.
        Services.GetRequiredService<PocketMusic.Core.Recommendations.Endless.EndlessQueue>().Start();
        AppStart.RegisterPages(Services);
        HeadingMarker.Install();
        base.OnCreate();
        App.ReleaseInterfaceUpdates();
        _ = Task.Run(async () =>
        {
            // Wait for the first frame on an ordinary launch. A widget or background playback needs the
            // queue immediately and may never create an activity. Other background work keeps the fallback.
            await Task.WhenAny(_libraryRequested.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            _ = Task.Run(() => Services.GetRequiredService<AndroidSettingsDiagnostics>().CleanAtStartup());
            await StartLibraryAsync(Services).ConfigureAwait(false);
        });
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    private static ServiceProvider BuildServices(Context context)
    {
        var services = new ServiceCollection();
        // Everything that does not depend on the system is registered for every head; the ports of Android follow.
        var folders = new AppFolders(context.FilesDir!.AbsolutePath, context.NoBackupFilesDir!.AbsolutePath, context.CacheDir!.AbsolutePath);
        services.AddPocketMusic(folders);
        services.AddSingleton(sp => new SecretStore(Path.Combine(folders.Files, "secrets.bin"),
            new AndroidDeviceKeyWrapper("pm_source_secrets_v1"), sp.GetRequiredService<ILogger<SecretStore>>()));
        services.AddSingleton(sp => new OutboundBoundary(sp.GetRequiredService<OutboundJournal>(), sp.GetRequiredService<ExternalServices>(),
            () => ExtractorUpdateScheduler.HasWifi(context), sp.GetRequiredService<ILogger<OutboundBoundary>>(),
            () => sp.GetRequiredService<INetworkStatus>().IsTariffFree));
        // Every background decode is marked on disk while it runs, so a file that kills the process is not taken again.
        services.AddSingleton(sp => new PocketMusic.Core.Analysis.DecodeGuard(Path.Combine(folders.Files, "decode-guard"),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Analysis.DecodeGuard>>(),
            // Private files (staged downloads) are checked directly; a collection file is forgotten when the library loses it.
            path => CollectionPaths.IsInside(Path.GetFullPath(path), context.ApplicationInfo!.DataDir!) ? File.Exists(path) : null,
            // A force stop, an update or a lack of memory during a decode is not a death on the file.
            pid => Diagnostics.AndroidProcessExits.Find(context, pid)));
        services.AddSingleton<PocketMusic.Core.Analysis.DecodeRecovery>(sp => new(sp.GetRequiredService<PocketMusic.Core.Analysis.DecodeGuard>(),
            sp.GetRequiredService<PocketMusic.Core.Analysis.AnalysisStore>(),
            path => CollectionPaths.IsInside(Path.GetFullPath(path), context.ApplicationInfo!.DataDir!),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Analysis.DecodeRecovery>>()));
        services.AddSingleton<Analysis.MediaCodecDecoder>();
        services.AddSingleton<PocketMusic.Core.Analysis.IAudioAnalyzer>(s => s.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton<PocketMusic.Core.Analysis.ICopyAudioAnalyzer>(s => s.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton<PocketMusic.Core.Analysis.IAnalysisConditions, Analysis.AnalysisConditions>();
        // How the tracks sound. Another set of models is another IEmbeddingModel. The download is offered only by a build
        // with SoundModelDownload=true (build/onnxruntime.targets).
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.IEmbeddingModel>(new Analysis.QuietEmbeddingModel(new Analysis.OnnxEmbeddingModel()));
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.ISoundDecoder>(s => s.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton(sp => new PocketMusic.Core.Analysis.Sound.SoundModelInstaller(
            sp.GetRequiredService<PocketMusic.Core.Analysis.Sound.IEmbeddingModel>().Spec,
            Path.Combine(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory, "models"),
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadFiles>().FreeSpace, sp.GetRequiredService<INetworkStatus>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Analysis.Sound.SoundModelInstaller>>(),
            mayDownload: System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(MainApplication).Assembly)
                .FirstOrDefault(a => a.Key == "SoundModelDownload")?.Value == "true"));
#if DEBUG || SOUND_MEASURE
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundMeasure>();
#endif
        services.AddSingleton<Analysis.AnalysisJobs>();
        services.AddSingleton(new PocketMusic.Core.Metadata.AcoustId.AcoustIdConfiguration(
            System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(MainApplication).Assembly)
                .FirstOrDefault(a => a.Key == "AcoustIdClient")?.Value));
        services.AddSingleton<AndroidProcessExits>();
        services.AddSingleton<ILoggerProvider, LogcatLoggerProvider>();
        services.AddLogging(logging => logging
#if DEBUG
            .SetMinimumLevel(LogLevel.Debug));
#else
            .SetMinimumLevel(LogLevel.Information));
#endif

        services.AddSingleton(context);
        services.AddSingleton<IAppSettings, AndroidSettings>();
        services.AddExtractor();
        services.AddSingleton<IFontScale, AndroidFontScale>();
        services.AddSingleton<IHaptics, AndroidFeedback>();
        services.AddSingleton<IArtworkPalette, AndroidArtworkPalette>();
        services.AddSingleton<IAccessibilityTimeouts, AndroidTimeouts>();
        services.AddSingleton<IMotionPreferences, AndroidMotionPreferences>();
        services.AddSingleton(new HostAppearance(
            choice => ((UiModeManager?)context.GetSystemService(Context.UiModeService))?.SetApplicationNightMode(
                (int)(choice switch { Appearance.Dark => UiNightMode.Yes, Appearance.Light => UiNightMode.No, _ => UiNightMode.Auto })),
            dark =>
            {
                SystemBars.Dark = dark;
                if (MainActivity.Current?.Window is { } window) SystemBars.Apply(window);
            },
            () => MainActivity.Current?.Intent?.GetStringExtra("pm.screen"),
            () => TimeSpan.FromMilliseconds(ViewConfiguration.LongPressTimeout)));

        // Collection and library.
        services.AddSingleton<AndroidStorageAccess>();
        services.AddSingleton<IStorageAccess>(sp => sp.GetRequiredService<AndroidStorageAccess>());
        services.AddSingleton<IThumbnailRenderer, AndroidThumbnailRenderer>();
        services.AddSingleton<IMediaIndexNotifier, AndroidMediaIndexNotifier>();
        services.AddSingleton<IAccessibilityAnnouncer, AndroidAccessibilityAnnouncer>();
        services.AddSingleton<CollectionWatcher>();
        services.AddSingleton<PlaybackSessionState>();
        services.AddSingleton<WidgetContent>();
        services.AddSingleton<Widget.WidgetRenderer>();
        services.AddSingleton<EqualizerStatus>();
        services.AddSingleton<CarDevices>();
        services.AddSingleton<AndroidCarAccess>();
        services.AddSingleton<ICarAccess>(sp => sp.GetRequiredService<AndroidCarAccess>());
        services.AddSingleton<AudioOutputMonitor>();
        services.AddSingleton<ICarMonitor>(sp => sp.GetRequiredService<AudioOutputMonitor>());
        services.AddSingleton<CarModeController>();
        services.AddSingleton<CarModeViewModel>();
        services.AddSingleton<MediaControllerPlaybackService>();
        // Everything the app plays goes to the device that was chosen: this one, or a paired computer.
        services.AddSingleton(sp =>
        {
            var handler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            return new PocketMusic.Core.Sync.RemotePlayback(sp.GetRequiredService<MediaControllerPlaybackService>(),
                () => ActivatorUtilities.CreateInstance<PocketMusic.Core.Sync.RemoteParts>(sp), sp.GetRequiredService<PlaybackChoices>(), action =>
                {
                    if (global::Android.OS.Looper.MainLooper!.IsCurrentThread)
                        action();
                    else
                        handler.Post(action);
                }, sp.GetRequiredService<ILogger<PocketMusic.Core.Sync.RemotePlayback>>());
        });
        services.AddSingleton<ComputerRouting>();
        // The other way round: a paired computer controls the player of this phone.
        services.AddSingleton<PocketMusic.Core.Playback.IControlledPlayer>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());
        services.AddSingleton<PocketMusic.Core.Sync.RemoteHost>();
        services.AddSingleton<PocketMusic.Core.Sync.RemoteOffers>();
        services.AddSingleton<PocketMusic.Core.Sync.RemoteFollow>();
        services.AddSingleton<IPlaybackService>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<PocketMusic.Core.Playback.IQueueTransfer>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<PocketMusic.Core.DataSafety.Restore.IPlaybackReset>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<AndroidPublishFileSystem>();
        services.AddSingleton<IPublishFileSystem>(sp => sp.GetRequiredService<AndroidPublishFileSystem>());
#if DEBUG
        services.AddSingleton<ICrashPoint, AndroidCrashPoint>();
#else
        services.AddSingleton<ICrashPoint, NoCrashPoint>();
#endif
        services.AddSingleton<IDeviceKeyWrapper, AndroidDeviceKeyWrapper>();
        services.AddSingleton<IAeadCipher>(_ => System.Security.Cryptography.AesGcm.IsSupported ? new BclAeadCipher() : new JavaxAeadCipher());
        services.AddSingleton<IDiagnosticsExport, AndroidDiagnosticsExport>();
        services.AddSingleton<IImportStreams, AndroidImportStreams>();
        services.AddSingleton<AndroidPhoneMusic>();
        services.AddSingleton<IPhoneMusic>(sp => sp.GetRequiredService<AndroidPhoneMusic>());
        services.AddSingleton(new PocketMusic.Library.LibraryScrollProbe(() =>
            global::Android.Util.Log.IsLoggable("PMScroll", global::Android.Util.LogPriority.Debug)));
        services.AddSingleton<PocketMusic.Library.IImagePicker, AndroidCoverPicker>();
        services.AddSingleton(sp => new ListeningJournal(
            sp.GetRequiredService<PlayEventRepository>(),
            AndroidElapsedClock.Instance,
            sp.GetRequiredService<ILogger<ListeningJournal>>(),
            sp.GetRequiredService<JournalTuning>(),
            sp.GetRequiredService<ExcludedSession>()));
        services.AddSingleton(_ => new ExcludedSession(AndroidElapsedClock.Instance));
        services.AddSingleton<IPowerStatus, AndroidPowerStatus>();
        services.AddSingleton<PowerJobs>();
        services.AddSingleton<PocketMusic.Core.Background.IBackgroundRunner, OwnerJobs>();
        services.AddSingleton(sp => new NetworkStock(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<PocketMusic.Core.Recommendations.RecommendationService>(),
            sp.GetRequiredService<NetworkStreamResolver>(), sp.GetRequiredService<INetworkTrackCache>(), sp.GetRequiredService<INetworkStockFiller>(), sp.GetRequiredService<INetworkTrackAccess>(),
            sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<NetworkTrackKeeper>(), sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStock>>(),
            token => sp.GetRequiredService<NetworkPoolJob>().RunAsync(token),
            // Receiving bytes is light work: the system says when the phone is really hot, its forecast is too careful for that.
            () => (context.GetSystemService(Context.PowerService) as global::Android.OS.PowerManager)?.CurrentThermalStatus >= global::Android.OS.ThermalStatus.Moderate));
        services.AddSingleton(sp => new Playback.NetworkTrackCache(context, sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Playback.NetworkTrackCache>>(), () => sp.GetRequiredService<Playback.NetworkTrackStreams>()));
        services.AddSingleton<INetworkTrackCache>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<INetworkPrefetcher>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<INetworkStockFiller>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<Playback.NetworkTrackStreams>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Fragments.IFragmentDecoder>(sp => sp.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton(sp => new SharedImageFiles(Path.Combine(folders.Cache, AndroidShareImage.Folder), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IShareImage, AndroidShareImage>();
        services.AddSingleton<AndroidAppLifecycle>();
        services.AddSingleton<IAppLifecycle>(sp => sp.GetRequiredService<AndroidAppLifecycle>());
        services.AddSingleton<IShareText, AndroidShareText>();
        services.AddSingleton<ISourceLinkLauncher, AndroidSourceLinkLauncher>();
        services.AddSingleton<AndroidSystemGestureInsets>();
        services.AddSingleton<ISystemGestureInsets>(sp => sp.GetRequiredService<AndroidSystemGestureInsets>());
        services.AddSingleton<PocketMusic.Android.Search.AndroidSpeechInput>();
        services.AddSingleton<ISpeechInput>(sp => sp.GetRequiredService<PocketMusic.Android.Search.AndroidSpeechInput>());
        services.AddSingleton(sp => new SettingsCache(folders.Cache, sp.GetRequiredService<ThumbnailCache>(),
            () =>
            {
                ((AndroidArtworkPalette)sp.GetRequiredService<IArtworkPalette>()).Clear();
                sp.GetRequiredService<BackgroundCache>().Clear();
            }, sp.GetRequiredService<ILogger<SettingsCache>>(), sp.GetRequiredService<INetworkTrackCache>()));
        services.AddSingleton(_ => AndroidSettingsDiagnostics.ReadVersion(context));
        services.AddSingleton(sp => new PocketMusic.Core.Networking.ConnectionRouteLog(
            sp.GetRequiredService<ILogger<PocketMusic.Core.Networking.ConnectionRouteLog>>(),
            family => Com.Pocketmusic.Playback.ConnectionRoutes.Counts(family.ToString())!));
        services.AddSingleton<AndroidSettingsDiagnostics>();
        services.AddSingleton<ISettingsDiagnostics>(sp => sp.GetRequiredService<AndroidSettingsDiagnostics>());
        services.AddSingleton<PocketMusic.Settings.IAppLanguage, Shell.AndroidAppLanguage>();
        services.AddAppUpdates(context);
        services.AddTransient<EqualizerViewModel>();
        services.AddSingleton<Com.Pocketmusic.Playback.PlaybackSources.IPreviewFactory, PocketMusic.Android.Sources.Bandcamp.BandcampPreviewFactory>();
        services.AddSingleton<PocketMusic.Android.Downloads.AndroidMediaVerifier>();
        services.AddSingleton<IMediaVerifier>(sp => new PocketMusic.Core.Analysis.GuardedMediaVerifier(
            sp.GetRequiredService<PocketMusic.Core.Analysis.DecodeGuard>(), sp.GetRequiredService<PocketMusic.Android.Downloads.AndroidMediaVerifier>()));
        services.AddSingleton<INetworkStatus, PocketMusic.Android.Downloads.AndroidNetworkStatus>();
        services.AddSingleton<IThermalStatus, PocketMusic.Android.Downloads.AndroidThermalStatus>();
        services.AddSingleton<ISystemPanels, PocketMusic.Android.Downloads.AndroidSystemPanels>();
        services.AddSingleton<IBackgroundWork, PocketMusic.Android.Downloads.AndroidBackgroundWork>();
        services.AddSingleton<Sync.AndroidSyncKeeper>();
        services.AddSingleton<PocketMusic.Core.Sync.ISyncKeeper>(sp => sp.GetRequiredService<Sync.AndroidSyncKeeper>());
        services.AddSingleton<Sync.AndroidSyncScanner>();
        services.AddSingleton<PocketMusic.Sync.ISyncScanner>(sp => sp.GetRequiredService<Sync.AndroidSyncScanner>());
        services.AddSingleton<MaintenanceBatchScheduler>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceScheduler>(sp => sp.GetRequiredService<MaintenanceBatchScheduler>());
        services.AddSingleton<PocketMusic.Android.Downloads.DownloadNotifications>();
        services.AddSingleton<Work.FollowNotifications>();
        services.AddSingleton<PocketMusic.Core.Playback.IPreviewPlayback>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<PocketMusic.Core.Playback.IRadioPlayback>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<PodcastJobs>();
        services.AddSingleton<EpisodeStream>();
        services.AddSingleton<IPodcastPlayback>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>());
        services.AddSingleton<ITrafficMeter, AndroidTrafficMeter>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeConditions, AndroidUpgradeConditions>();
        services.AddSingleton<UpgradeJobs>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeScheduler>(sp => sp.GetRequiredService<UpgradeJobs>());
        services.AddSingleton<WishlistRecheckJobs>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.IRecheckScheduler>(sp => sp.GetRequiredService<WishlistRecheckJobs>());
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Migrations, reconciliation, first-run step, scan and trash purge; the folder observer follows the collection status.
    /// </summary>
    /// <param name="services">
    /// The app container.
    /// </param>
    /// <returns>
    /// A task that completes after the first pass.
    /// </returns>
    private static async Task StartLibraryAsync(IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILogger<MainApplication>>();

        // Every step has its own try: one that fails does not hold the others.
        await AppStart.RunStepAsync(logger, "clearing the previous export copies", () =>
        {
            services.GetRequiredService<PocketMusic.Core.Sources.Imports.HistoryExportCache>().ClearPreviousCopies();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        // The watcher follows the collection status: it starts once the folders exist, after any grant or retry.
        await AppStart.RunStepAsync(logger, "the collection watcher", () =>
        {
            services.GetRequiredService<CollectionWatcher>();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        // The recovery of the import does not wait for the scan (which can take minutes): it waits only for the database. What
        // another process left is told apart from the files this one is receiving, so files shared during the start are safe.
        // Not awaited: without a database (a failed migration) it never ends, and the start must go on to its own screens.
        _ = AppStart.RecoverImportAsync(services, logger);

        // The journal recovery and the ♥ sets wait for the migrations in the same way, not for the scan or the backups.
        _ = AppStart.RecoverJournalAsync(services, logger);

        // Downloads: what a stopped process left is reconciled once the database is migrated, then the queue runs again.
        _ = StartDownloadsAsync(services, logger);

        // The search index is built in the background once the database is migrated.
        _ = AppStart.EnsureSearchIndexAsync(services, logger);

        // The names the app gave to mixes, recaps and the unknown artist follow the interface language.
        _ = AppStart.RefreshLocalizedNamesAsync(services, () => Shell.AndroidLanguage.Applied, logger);

        // The widget is drawn anew: a force stop has cancelled its buttons.
        _ = RedrawWidgetAsync(services, logger);
        await AppStart.RunStepAsync(logger, "the library", () => services.GetRequiredService<LibraryStartup>().StartAsync()).ConfigureAwait(false);

        // Not awaited for the same reason as the import: it waits for the database.
        _ = AppStart.RunStepAsync(logger, "the recovery of transfers",
            () => services.GetRequiredService<PocketMusic.Core.Sources.Imports.AccountTransferService>().RecoverAsync());

        // Lyrics are read from the tags in the background, at a low priority, and again on every library change.
        _ = AppStart.RunStepAsync(logger, "the lyrics", () => services.GetRequiredService<LyricsIndexer>().RunAsync());
        await AppStart.RunStepAsync(logger, "the nightly backup", () =>
        {
            BackupScheduler.EnsureScheduled(services.GetRequiredService<Context>());
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await AppStart.RunStepAsync(logger, "the catch-up backup", () => AppStart.CatchUpBackupAsync(services, logger)).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings what lives longer than the activity to a new interface language: the names in the library, the notification
    /// channels and the playback notification, the widget and the tree of Android Auto (through <see cref="Shell.AndroidLanguage.Changed" />).
    /// </summary>
    /// <param name="context">
    /// The application.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    private static void OnLanguageChanged(Context context, IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILogger<MainApplication>>();
        logger.LogInformation("Interface language changed to {Language}.", Shell.AndroidLanguage.Applied);
        Downloads.DownloadNotifications.RenameChannel(context);
        Work.FollowNotifications.RenameChannel(context);
        AppUpdateNotifications.RenameChannel(context);
        Sync.SyncJobService.RenameChannel(context);
        services.GetRequiredService<Work.FollowNotifications>().Relabel(context);
        // The widget draws the same playback state again, now in the new language, even when the playback service is stopped.
        _ = services.GetRequiredService<Widget.WidgetRenderer>().Updates.RefreshAsync();
        _ = AppStart.RefreshLocalizedNamesAsync(services, () => Shell.AndroidLanguage.Applied, logger);
    }

    // A force stop cancels the PendingIntents of the widget, and the launcher keeps the dead buttons until the widget is drawn again:
    // every start of the process (the app opened, a maintenance job, a boot, an update) draws it anew once the database is ready.
    private static async Task RedrawWidgetAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
            await services.GetRequiredService<Widget.WidgetRenderer>().Updates.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The widget could not be drawn at the start of the process.");
        }
    }

    private static async Task StartDownloadsAsync(IServiceProvider services, ILogger logger)
    {
        // Without the database nothing below can work.
        try
        {
            await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The downloads could not be reconciled at start.");
            return;
        }

        var context = services.GetRequiredService<Context>();

        // Every step has its own try: one that fails does not hold the others.
        Task Step(string step, Func<Task> run) => AppStart.RunStepAsync(logger, step, run);
        Task Do(string step, Action run) => Step(step, () =>
        {
            run();
            return Task.CompletedTask;
        });

        await Do("the results of AcoustID for the downloads", () =>
            services.GetRequiredService<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>().ResultsChanged +=
                services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>().VerificationChanged).ConfigureAwait(false);
        await Do("the updates of the extractor", () => ScheduleExtractorUpdates(context, services)).ConfigureAwait(false);
        await Do("the updates of the app", () =>
        {
            AppUpdateScheduler.EnsureScheduled(context);
            // The package of the version that was just installed is deleted.
            _ = services.GetRequiredService<PocketMusic.Core.Updates.AppUpdater>().CheckAtOpeningAsync();
        }).ConfigureAwait(false);
        await Step("the podcasts", () => services.GetRequiredService<PodcastJobs>().StartAsync()).ConfigureAwait(false);
        await Do("the analysis", () =>
        {
            var analysisJobs = services.GetRequiredService<Analysis.AnalysisJobs>();
            services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>().FileImported += () => analysisJobs.Refresh();
            analysisJobs.Start();
        }).ConfigureAwait(false);

        // A ♥ on a track outside the collection downloads it, and the limit of the cache follows its setting, from the start of the app.
        await Do("the keeper of network tracks", () => services.GetRequiredService<NetworkTrackKeeper>()).ConfigureAwait(false);
        await Do("the limit of the network cache", () => services.GetRequiredService<NetworkCacheLimit>()).ConfigureAwait(false);
        // One that fails is made again by the next look at the downloads.
        await Step("the check of the downloads", () => services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>().ReconcileAtStartAsync())
            .ConfigureAwait(false);
        await Step("the account of Soulseek", () => services.GetRequiredService<SoulseekSession>().Ready).ConfigureAwait(false);
        await Do("the recommendations", () => RecommendationScheduler.Start(context, services)).ConfigureAwait(false);
        await Do("the mixes", () => EditionScheduler.Start(context, services)).ConfigureAwait(false);
        await Do("the recaps", () => RecapScheduler.EnsureScheduled(context, services)).ConfigureAwait(false);
        await Do("the paired computer", () =>
        {
            DeviceLinkJobs.Schedule(context, services, once: false);
            _ = Task.Run(() => services.GetRequiredService<PocketMusic.Core.Sync.DeviceLink>().RunAsync(isComputer: false, CancellationToken.None));
            services.GetRequiredService<PocketMusic.Core.Sync.RemoteHost>().Start();
            _ = Task.Run(() => services.GetRequiredService<PocketMusic.Core.Sync.RemoteFollow>().RunAsync(CancellationToken.None));
            _ = Task.Run(() => services.GetRequiredService<PocketMusic.Core.Sync.RemoteOffers>().RunAsync(CancellationToken.None));
        }).ConfigureAwait(false);
        await Do("the stock of network tracks", () => NetworkStockScheduler.Start(context, services)).ConfigureAwait(false);
        await Do("the checks of the subscriptions", () => StartFollowChecks(services)).ConfigureAwait(false);
        await Do("the jobs that follow the power", () => services.GetRequiredService<PowerJobs>().Start()).ConfigureAwait(false);

        // A returned network, a granted access or a freed volume lets waiting jobs go on without a touch.
        void Recheck(object? sender, EventArgs e) => _ = RecheckDownloadsAsync(services);
        await Do("the return of the network", () => services.GetRequiredService<INetworkStatus>().Changed += Recheck).ConfigureAwait(false);
        await Do("the return of the storage", () => services.GetRequiredService<IStorageAccess>().Changed += Recheck).ConfigureAwait(false);
        await RecheckDownloadsAsync(services).ConfigureAwait(false);
        await Do("the wishes the collection has", () => services.GetRequiredService<PocketMusic.Core.Acquisition.WishlistOwnership>().Start())
            .ConfigureAwait(false);
        // Imported tracks wait for MusicBrainz; the coordinator also settles the tag writes a killed process left.
        await Step("the end of the scan", () => services.GetRequiredService<Reconciler>().Completion).ConfigureAwait(false);
        await Do("the answers of AcoustID", () => services.GetRequiredService<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>().Identified +=
            services.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>().FingerprintIdentified).ConfigureAwait(false);
        await Step("the enrichment", () => services.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>().StartAsync())
            .ConfigureAwait(false);
        // A batch of the health report («Найти обложки», «Найти тексты») goes on from where the unloaded process left it.
        await Do("the batch of the health report", () => services.GetRequiredService<PocketMusic.Core.Library.Health.HealthBatch>().Resume())
            .ConfigureAwait(false);
        // «Распознать» asked before the unload: the tracks whose AcoustID answered go on to the search by tags.
        await Step("the recognition asked before", () => services.GetRequiredService<PocketMusic.Core.Library.Health.HealthFixes>().FollowUpAsync())
            .ConfigureAwait(false);
        // «Отменить» of a file in the trash of the report that failed or was cut off: the file goes back to its place.
        await Step("the return of files from the trash", () => services.GetRequiredService<PocketMusic.Core.Library.Health.HealthFixes>().RecoverAsync())
            .ConfigureAwait(false);
        // «Исправить теги» killed in the middle: the file is indexed with its new tags, or left as it was, and the copies go.
        await Step("the recovery of the tags", () => services.GetRequiredService<PocketMusic.Core.Library.Health.LegacyTagsFix>().RecoverAsync())
            .ConfigureAwait(false);
        // The tidy pass follows the library, the answers of AcoustID and its switch.
        await Do("the tidy pass", () => services.GetRequiredService<PocketMusic.Core.Library.Health.TidyCoordinator>().Start()).ConfigureAwait(false);
        // The pilot of the upgrades: what a withdrawn consent left unfinished is rolled back, then its job is asked for again.
        await Step("the upgrades", () => services.GetRequiredService<PocketMusic.Core.Upgrades.UpgradePilot>().ResumeAsync()).ConfigureAwait(false);
        await Do("the marks for Soulseek", () => services.GetRequiredService<PocketMusic.Core.Upgrades.SoulseekMarks>().Start()).ConfigureAwait(false);
        // The recheck of the wishlist: its job follows the consent; the start of the app never begins a pass.
        await Step("the recheck of the wishlist",
            () => services.GetRequiredService<PocketMusic.Core.Acquisition.WishlistRecheck.WishlistRecheckService>().ResumeAsync()).ConfigureAwait(false);
        await Do("the maintenance", () =>
        {
            var maintenance = services.GetRequiredService<MaintenanceBatchScheduler>();
            var storage = services.GetRequiredService<IStorageAccess>();
            var hadAccess = storage.HasCollectionAccess;
            storage.Changed += (_, _) =>
            {
                var granted = storage.HasCollectionAccess;
                if (granted && !hadAccess) maintenance.EnsureScheduled();
                hadAccess = granted;
            };
            if (storage.HasCollectionAccess) maintenance.EnsureScheduled();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets waiting downloads go on when what they wait for is back; called on resume and on network or storage changes.
    /// </summary>
    /// <param name="services">
    /// The app container.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are checked.
    /// </returns>
    internal static async Task RecheckDownloadsAsync(IServiceProvider services)
    {
        try
        {
            if (!services.GetRequiredService<LibraryDbWriter>().Ready.IsCompletedSuccessfully)
            {
                return;
            }

            await services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>().RecheckAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<MainApplication>>().LogWarning(exception, "The downloads could not be rechecked.");
        }
    }

    // The daily job runs while «Похожесть и новые релизы» or «Искать альбомы в лучшем качестве» is on.
    private static void StartFollowChecks(IServiceProvider services)
    {
        var context = services.GetRequiredService<Context>();
        var external = services.GetRequiredService<ExternalServices>();
        void Sync(object? sender, EventArgs args)
        {
            try
            {
                FollowCheckScheduler.Sync(context, external, services.GetRequiredService<PowerJobs>());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<MainApplication>>().LogWarning("The daily checks could not be scheduled ({ErrorType}).",
                    exception.GetType().Name);
            }
        }
        external.OperationToggled += Sync;
        external.AlbumQuality.Changed += Sync;
        external.AlbumQuality.Ready.ContinueWith(_ => Sync(null, EventArgs.Empty), TaskScheduler.Default);
        Sync(null, EventArgs.Empty);

        void SyncReplacement(object? sender, EventArgs args)
        {
            try
            {
                QualityReplacementJobs.Sync(context, external, services.GetRequiredService<PowerJobs>());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<MainApplication>>().LogWarning("The automatic replacement could not be scheduled ({ErrorType}).",
                    exception.GetType().Name);
            }
        }
        external.QualityReplacement.Changed += SyncReplacement;
        external.QualityReplacement.Ready.ContinueWith(_ => SyncReplacement(null, EventArgs.Empty), TaskScheduler.Default);
        SyncReplacement(null, EventArgs.Empty);
    }

    private static void ScheduleExtractorUpdates(Context context, IServiceProvider services)
    {
        try
        {
            ExtractorUpdateScheduler.EnsureScheduled(context);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<MainApplication>>()
                .LogWarning(exception, "Could not schedule extractor updates.");
        }
    }
}
