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
using PocketMusic.Core.Library;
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
using Android.Views;
using AndroidX.Core.View;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Android.Shell;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Android.Diagnostics;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Updates;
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
    /// The container shared by the Android components of the app: all but the worker run in this process.
    /// </summary>
    public static IServiceProvider Services => App.Services
        ?? throw new InvalidOperationException("MainApplication has not been created yet.");

    private static bool IsWorker => ProcessName?.EndsWith(Worker.WorkerService.ProcessSuffix, StringComparison.Ordinal) == true;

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
        if (IsWorker)
            return;
        // The resident extractor keeps a Python with yt-dlp imported: a system short of memory gets it back, and so does a hidden
        // interface (from Android 14 on, UiHidden and Background are the only levels delivered). The process ends off the main looper.
        if (level != TrimMemory.RunningModerate && App.Services?.GetService<PocketMusic.Core.Extractor.ExtractorRuntime>() is { } extractor)
            _ = Task.Run(extractor.Unload);
    }

    public override void OnCreate()
    {
        // The interface language first: every text read from here on (services, notifications, Avalonia) is in it.
        Shell.AndroidLanguage.Apply(this);
        // Thread.Priority of .NET does nothing on Android.
        QuietThreads.Use(() => global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Background));
        // Android makes the application in each process. The worker has nothing of it: no container, database, jobs, widget or interface,
        // which the base class would start.
        if (IsWorker)
            return;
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
        AppStart.LoadSettings(Services, Services.GetRequiredService<ILogger<MainApplication>>());
        AppStart.PrepareInterface(Services);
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
        services.AddPlayer<MediaControllerPlaybackService>(_ =>
        {
            var handler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            return action =>
            {
                if (global::Android.OS.Looper.MainLooper!.IsCurrentThread)
                    action();
                else
                    handler.Post(action);
            };
        });
        services.AddSingleton<ComputerRouting>();
        services.AddSingleton<PocketMusic.Core.Sync.RemoteOffers>();
        services.AddSingleton<AndroidPublishFileSystem>();
        services.AddSingleton<IPublishFileSystem>(sp => sp.GetRequiredService<AndroidPublishFileSystem>());
        // The switch of the worker: without these registrations the app reads the files and calculates in its own process, as the desktop client does.
        services.AddSingleton(sp => new PocketMusic.Core.Worker.WorkerClient(
            new Worker.AndroidWorkerLauncher(context, sp.GetRequiredService<ILogger<Worker.AndroidWorkerLauncher>>()),
            sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PocketMusic.Core.DataSafety.Restore.IRestoreParticipant>(sp => sp.GetRequiredService<PocketMusic.Core.Worker.WorkerClient>());
        services.AddSingleton<PocketMusic.Core.Worker.IFileFacts, PocketMusic.Core.Worker.RemoteFileFacts>();
        services.AddSingleton<PocketMusic.Core.Worker.IHeavyQueries, PocketMusic.Core.Worker.RemoteHeavyQueries>();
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
        // The clock of the player goes on while the phone sleeps.
        services.AddSingleton(sp => new ListeningJournal(
            sp.GetRequiredService<PlayEventRepository>(),
            AndroidElapsedClock.Instance,
            sp.GetRequiredService<ILogger<ListeningJournal>>(),
            sp.GetRequiredService<JournalTuning>()));
        services.AddSingleton<IPowerStatus, AndroidPowerStatus>();
        services.AddSingleton<PowerJobs>();
        services.AddSingleton<PocketMusic.Core.Background.IBackgroundRunner, OwnerJobs>();
        // Receiving bytes is light work: the system says when the phone is really hot, its forecast is too careful for that.
        services.AddNetworkStock(() => (context.GetSystemService(Context.PowerService) as global::Android.OS.PowerManager)?.CurrentThermalStatus
            >= global::Android.OS.ThermalStatus.Moderate);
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
        services.AddSettingsCache(folders, sp => ((AndroidArtworkPalette)sp.GetRequiredService<IArtworkPalette>()).Clear());
        services.AddSingleton(_ => AndroidSettingsDiagnostics.ReadVersion(context));
        services.AddSingleton(sp => new PocketMusic.Core.Networking.ConnectionRouteLog(
            sp.GetRequiredService<ILogger<PocketMusic.Core.Networking.ConnectionRouteLog>>(),
            family => Com.Pocketmusic.Playback.ConnectionRoutes.Counts(family.ToString())!));
        services.AddSingleton<AndroidSettingsDiagnostics>();
        services.AddSingleton<ISystemFacts, AndroidSystemFacts>();
        services.AddSingleton<ISettingsDiagnostics>(sp => sp.GetRequiredService<AndroidSettingsDiagnostics>());
        services.AddSingleton<PocketMusic.Settings.IAppLanguage, Shell.AndroidAppLanguage>();
        services.AddAppUpdater(folders, AppUpdateSource.Phone);
        services.AddSingleton<PocketMusic.Settings.IAppInstaller, AndroidAppInstaller>();
        services.AddSingleton<AppUpdateNotifications>();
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
        services.AddSingleton<PodcastJobs>();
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
        var steps = new StartSteps(logger);

        // The widget is drawn anew: a force stop has cancelled its buttons.
        _ = RedrawWidgetAsync(services, logger);

        // The watcher follows the collection status: it starts once the folders exist, after any grant or retry.
        await AppStart.OpenLibraryAsync(steps, services, () => services.GetRequiredService<CollectionWatcher>(), () => Shell.AndroidLanguage.Applied,
            () => StartDownloadsAsync(services, steps)).ConfigureAwait(false);
        await steps.RunAsync("the nightly backup", () => BackupScheduler.EnsureScheduled(services.GetRequiredService<Context>())).ConfigureAwait(false);
        await steps.RunAsync("the catch-up backup", () => AppStart.CatchUpBackupAsync(services, logger)).ConfigureAwait(false);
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

    private static async Task StartDownloadsAsync(IServiceProvider services, StartSteps steps)
    {
        // Without the database nothing below can work.
        await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
        var context = services.GetRequiredService<Context>();
        await steps.RunAsync("the results of AcoustID for the downloads", () =>
            services.GetRequiredService<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>().ResultsChanged +=
                services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>().VerificationChanged).ConfigureAwait(false);
        await steps.RunAsync("the updates of the extractor", () => ScheduleExtractorUpdates(context, services)).ConfigureAwait(false);
        await steps.RunAsync("the updates of the app", () =>
        {
            AppUpdateScheduler.EnsureScheduled(context);
            // The package of the version that was just installed is deleted.
            _ = services.GetRequiredService<PocketMusic.Core.Updates.AppUpdater>().CheckAtOpeningAsync();
        }).ConfigureAwait(false);
        await steps.RunAsync("the podcasts", () => services.GetRequiredService<PodcastJobs>().StartAsync()).ConfigureAwait(false);
        await steps.RunAsync("the analysis", () =>
        {
            var analysisJobs = services.GetRequiredService<Analysis.AnalysisJobs>();
            services.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>().FileImported += () => analysisJobs.Refresh();
            analysisJobs.Start();
        }).ConfigureAwait(false);

        await AppStart.CheckDownloadsAsync(steps, services).ConfigureAwait(false);
        await steps.RunAsync("the recommendations", () => RecommendationScheduler.Start(context, services)).ConfigureAwait(false);
        await steps.RunAsync("the mixes", () => EditionScheduler.Start(context, services)).ConfigureAwait(false);
        await steps.RunAsync("the recaps", () => RecapScheduler.EnsureScheduled(context, services)).ConfigureAwait(false);
        await steps.RunAsync("the paired computer", () => DeviceLinkJobs.Schedule(context, services, once: false)).ConfigureAwait(false);
        await AppStart.MeetDevicesAsync(steps, services, isComputer: false).ConfigureAwait(false);
        steps.Beside("the offers of music to the computer", () => Task.Run(() => services.GetRequiredService<PocketMusic.Core.Sync.RemoteOffers>().RunAsync(steps.Token)));
        await steps.RunAsync("the stock of network tracks", () => NetworkStockScheduler.Start(context, services)).ConfigureAwait(false);
        await steps.RunAsync("the checks of the subscriptions", () => StartFollowChecks(services)).ConfigureAwait(false);
        await steps.RunAsync("the jobs that follow the power", () => services.GetRequiredService<PowerJobs>().Start()).ConfigureAwait(false);

        await AppStart.FollowDownloadsAsync(steps, services).ConfigureAwait(false);
        await steps.RunAsync("the end of the scan", () => services.GetRequiredService<Reconciler>().Completion).ConfigureAwait(false);
        await steps.RunAsync("the answers of AcoustID", () => services.GetRequiredService<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>().Identified +=
            services.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>().FingerprintIdentified).ConfigureAwait(false);
        await AppStart.StartEnrichmentAsync(steps, services).ConfigureAwait(false);
        // The pilot of the upgrades: what a withdrawn consent left unfinished is rolled back, then its job is asked for again.
        await steps.RunAsync("the upgrades", () => services.GetRequiredService<PocketMusic.Core.Upgrades.UpgradePilot>().ResumeAsync()).ConfigureAwait(false);
        await steps.RunAsync("the marks for Soulseek", () => services.GetRequiredService<PocketMusic.Core.Upgrades.SoulseekMarks>().Start()).ConfigureAwait(false);
        // The recheck of the wishlist: its job follows the consent; the start of the app never begins a pass.
        await steps.RunAsync("the recheck of the wishlist",
            () => services.GetRequiredService<PocketMusic.Core.Acquisition.WishlistRecheck.WishlistRecheckService>().ResumeAsync()).ConfigureAwait(false);
        await steps.RunAsync("the maintenance", () =>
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
