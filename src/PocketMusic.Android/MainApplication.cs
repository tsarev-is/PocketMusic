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
        PocketMusic.Stats.StatisticsView.Register(Services.GetRequiredService<PageRegistry>(),
            () => Services.GetRequiredService<PocketMusic.Stats.StatisticsViewModel>());
        PocketMusic.Stats.RecapsView.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Stats.RecapView.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Editions.EditionPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        SettingsPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Upgrades.UpgradePages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Health.HealthPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        Services.GetRequiredService<PocketMusic.Health.BetterCopyFlow>();
        Services.GetRequiredService<PocketMusic.Downloads.MobileDownloadPrompt>();
        PocketMusic.Imports.AccountTransferPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Imports.HistoryImportPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Search.NetworkPages.Register(Services.GetRequiredService<PageRegistry>(), Services);
        PocketMusic.Downloads.DownloadsPages.Register(Services.GetRequiredService<PageRegistry>(),
            Services.GetRequiredService<PocketMusic.Downloads.DownloadsViewModel>);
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
        services.AddSingleton(sp => new SecretStore(Path.Combine(context.FilesDir!.AbsolutePath, "secrets.bin"),
            new AndroidDeviceKeyWrapper("pm_source_secrets_v1"), sp.GetRequiredService<ILogger<SecretStore>>()));
        services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<SecretStore>());
        services.AddSingleton(sp => new DiagnosticPrivacy(message => sp.GetRequiredService<SecretStore>().Redact(message),
            context.FilesDir!.AbsolutePath));
        services.AddSingleton<OutboundJournal>();
        services.AddSingleton(sp => new OutboundBoundary(sp.GetRequiredService<OutboundJournal>(), sp.GetRequiredService<ExternalServices>(),
            () => ExtractorUpdateScheduler.HasWifi(context), sp.GetRequiredService<ILogger<OutboundBoundary>>(),
            () => sp.GetRequiredService<INetworkStatus>().IsTariffFree));
        // Every background decode is marked on disk while it runs, so a file that kills the process is not taken again.
        services.AddSingleton(sp => new PocketMusic.Core.Analysis.DecodeGuard(Path.Combine(context.FilesDir!.AbsolutePath, "decode-guard"),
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
        services.AddSingleton<PocketMusic.Core.Analysis.CopyVerifier>();
        services.AddSingleton<PocketMusic.Core.Analysis.IAnalysisConditions, Analysis.AnalysisConditions>();
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisStore>();
        // How the tracks sound. Another set of models is another IEmbeddingModel. The download is offered only by a build
        // with SoundModelDownload=true (build/onnxruntime.targets).
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.IEmbeddingModel>(new Analysis.QuietEmbeddingModel(new Analysis.OnnxEmbeddingModel()));
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.ISoundDecoder>(s => s.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundStore>();
        services.AddSingleton(sp => new PocketMusic.Core.Analysis.Sound.SoundModelInstaller(
            sp.GetRequiredService<PocketMusic.Core.Analysis.Sound.IEmbeddingModel>().Spec,
            Path.Combine(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory, "models"),
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadFiles>().FreeSpace, sp.GetRequiredService<INetworkStatus>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Analysis.Sound.SoundModelInstaller>>(),
            mayDownload: System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(MainApplication).Assembly)
                .FirstOrDefault(a => a.Key == "SoundModelDownload")?.Value == "true"));
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundAnalysis>();
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundWork>();
#if DEBUG || SOUND_MEASURE
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundMeasure>();
#endif
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisWork>();
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisJobQueue>();
        services.AddSingleton<Analysis.AnalysisJobs>();
        services.AddSingleton(new PocketMusic.Core.Metadata.AcoustId.AcoustIdConfiguration(
            System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(MainApplication).Assembly)
                .FirstOrDefault(a => a.Key == "AcoustIdClient")?.Value));
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.IAcoustIdLookup, PocketMusic.Core.Metadata.AcoustId.AcoustIdClient>();
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.AcoustIdAccount>();
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>();
        services.AddSingleton<ExternalServices>();
        services.AddSingleton(sp =>
        {
            var external = sp.GetRequiredService<ExternalServices>();
            return new PocketMusic.Core.Settings.StreamingConsents(external.Podcasts, external.InternetRadio, new VideoPodcastConsent(external));
        });
        services.AddTransient<ExternalServicesViewModel>();
        services.AddTransient<OutboundLogViewModel>();
        services.AddSingleton(sp => new FileLoggerProvider(Path.Combine(context.FilesDir!.AbsolutePath, "logs"),
            sp.GetRequiredService<TimeProvider>(), privacy: sp.GetRequiredService<DiagnosticPrivacy>()));
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<FileLoggerProvider>());
        services.AddSingleton<CrashReporter>();
        services.AddSingleton(sp => new ProcessExitLog(Path.Combine(context.FilesDir!.AbsolutePath, "logs"),
            sp.GetRequiredService<FileLoggerProvider>(), sp.GetRequiredService<ILogger<ProcessExitLog>>()));
        services.AddSingleton<AndroidProcessExits>();
        services.AddSingleton<ILoggerProvider, LogcatLoggerProvider>();
        services.AddLogging(logging => logging
#if DEBUG
            .SetMinimumLevel(LogLevel.Debug));
#else
            .SetMinimumLevel(LogLevel.Information));
#endif

        services.AddSingleton(context);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAppSettings, AndroidSettings>();
        services.AddExtractor();
        services.AddSingleton<IFontScale, AndroidFontScale>();
        services.AddSingleton<IHaptics, AndroidFeedback>();
        services.AddSingleton<IArtworkPalette, AndroidArtworkPalette>();
        services.AddSingleton<IAccessibilityTimeouts, AndroidTimeouts>();
        services.AddSingleton<IMotionPreferences, AndroidMotionPreferences>();
        services.AddSingleton<SnackbarQueue>();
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
        services.AddSingleton<IPathReservations, NoPathReservations>();
        services.AddSingleton<IInboxSink, LoggingInboxSink>();
        services.AddSingleton<IStartupReconciliation, CompletedStartupReconciliation>();
        services.AddSingleton(_ => new LibraryDatabase(Path.Combine(context.FilesDir!.AbsolutePath, "db", "library.db")));
        services.AddSingleton<PocketMusic.Core.Analysis.AlbumAnalysisRefresh>();
        services.AddSingleton<Action<Microsoft.Data.Sqlite.SqliteConnection>>(sp => sp.GetRequiredService<PocketMusic.Core.Analysis.AlbumAnalysisRefresh>().Flush);
        services.AddSingleton<LibraryDbWriter>();
        // Explicit: the container would pick the constructor taking IEnumerable<Migration> and pass an empty list.
        services.AddSingleton<IMigrationRunner>(_ => new MigrationRunner());
        services.AddSingleton<AppStateStore>();
        services.AddSingleton<LibraryEvents>();
        services.AddSingleton<ScanProgressReporter>();
        services.AddSingleton<IScanProgress>(sp => sp.GetRequiredService<ScanProgressReporter>());
        services.AddSingleton<TagReader>();
        services.AddSingleton<ILibraryIndexer, LibraryIndexer>();
        services.AddSingleton(sp => new ThumbnailCache(
            Path.Combine(context.CacheDir!.AbsolutePath, "thumbnails"),
            sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<IThumbnailRenderer>(),
            sp.GetRequiredService<TagReader>(),
            sp.GetRequiredService<ILogger<ThumbnailCache>>(), sp.GetRequiredService<IPublishFileSystem>()));
        services.AddSingleton<IArtworkProvider>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailQueue>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<CollectionScanGate>();
        services.AddSingleton<ILibraryScanner, LibraryScanner>();
        services.AddSingleton<ITrashPurger, TrashPurger>();
        services.AddSingleton<ILibraryCommands, LibraryCommands>();
        services.AddSingleton<LibraryQueries>();
        services.AddSingleton<CollectionFolders>();
        services.AddSingleton<CollectionPathRepair>();
        services.AddSingleton<TelegramLeftovers>();
        services.AddSingleton<LibraryStartup>();
        services.AddSingleton<ICollectionStatus>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<CollectionChangeHints>();
        services.AddSingleton<CollectionWatcher>();
        services.AddSingleton<ScanStatusStripViewModel>();
        services.AddSingleton<AccessGateViewModel>();

        services.AddSingleton<PlaybackFileLeases>();
        services.AddSingleton<IPlaybackSnapshotStore, PlaybackSnapshotStore>();
        services.AddSingleton<IPlaybackCatalogue, LibraryPlaybackCatalogue>();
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
        services.AddSingleton<PlaybackChoices>();
        services.AddSingleton<MediaControllerPlaybackService>();
        services.AddSingleton<IPlaybackService>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());
        services.AddSingleton<PocketMusic.Core.DataSafety.Restore.IPlaybackReset>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());

        // Data safety. The registrations below replace the placeholders above: the last one for a service wins.
        services.AddSingleton<IAppDirectories>(_ => new AppDirectories(context.FilesDir!.AbsolutePath, context.NoBackupFilesDir!.AbsolutePath, context.CacheDir!.AbsolutePath));
        services.AddSingleton(sp => new ReplacementJournal(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory,
            sp.GetRequiredService<ICrashPoint>(), sp.GetRequiredService<ILogger<ReplacementJournal>>()));
        services.AddSingleton(sp => new DocumentRenameJournal(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory,
            sp.GetRequiredService<ICrashPoint>(), sp.GetRequiredService<ILogger<DocumentRenameJournal>>()));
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
        services.AddSingleton<PublishJournal>();
        services.AddSingleton<IPathReservations>(sp => sp.GetRequiredService<PublishJournal>());
        services.AddSingleton<Publisher>();
        services.AddSingleton<FileSwapService>();
        services.AddSingleton<PocketMusic.Core.Library.SharingIndex>();
        services.AddSingleton<Reconciler>();
        services.AddSingleton<IStartupReconciliation>(sp => sp.GetRequiredService<Reconciler>());
        services.AddSingleton<PublishQueue>();
        services.AddSingleton<IPublishRequests>(sp => sp.GetRequiredService<PublishQueue>());
        services.AddSingleton<InboxStabilityTracker>();
        services.AddSingleton<IInboxSink>(sp => sp.GetRequiredService<InboxStabilityTracker>());
        services.AddSingleton<SafeMigrator>();
        services.AddSingleton<BackupKeys>();
        services.AddSingleton<BackupPasswordService>();
        services.AddSingleton<BackupStatusStore>();
        services.AddSingleton<M3u8Exporter>();
        services.AddSingleton<SnapshotCatalog>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<IBackupService>(sp => sp.GetRequiredService<BackupService>());
        services.AddSingleton<IBackupProbe, BackupProbe>();
        services.AddSingleton<FileBinder>();
        services.AddSingleton<RestoreBuilder>();
        // Playback stops first (the playback service is the IPlaybackReset registered above).
        services.AddSingleton<IRestoreParticipant, PlaybackRestoreParticipant>();
        // The import goes first: it waits for its publications, which the paused queue would never finish.
        services.AddSingleton<IRestoreParticipant, ImportRestoreParticipant>();
        services.AddSingleton<IRestoreParticipant, PublishQueueRestoreParticipant>();
        services.AddSingleton<IRestoreParticipant, ScannerRestoreParticipant>();
        services.AddSingleton<RestoreSwitcher>();
        services.AddSingleton<RestoreService>();
        services.AddSingleton<IDatabaseProblemSource>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<IRestoreOffers>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<DatabaseProblemViewModel>();
        services.AddSingleton<RestoreViewModel>();
        services.AddSingleton<RestoreOfferViewModel>();
        services.AddSingleton<SafetyOverlaysViewModel>();

        // File import.
        services.AddSingleton<IImportStreams, AndroidImportStreams>();
        services.AddSingleton<IStagingWriter, LocalStagingWriter>();
        services.AddSingleton<ImportStore>();
        services.AddSingleton<ImportTypeDetector>();
        services.AddSingleton<DeferredShares>();
        services.AddSingleton<ImportIntake>();
        services.AddSingleton<ZipExtractor>();
        services.AddSingleton<AlbumCoverPublisher>();
        services.AddSingleton<IImportPublishing, QueueImportPublishing>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<ImportProgressService>();
        services.AddSingleton<AndroidPhoneMusic>();
        services.AddSingleton<IPhoneMusic>(sp => sp.GetRequiredService<AndroidPhoneMusic>());
        services.AddSingleton<FolderFinder>();
        services.AddSingleton<IImportPicker, AvaloniaImportPicker>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.HistoryExportCache>();
        services.AddSingleton<PocketMusic.Imports.IHistoryFilePicker, PocketMusic.Views.AvaloniaHistoryFilePicker>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.LibraryCatalogue>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.ListStateStore>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.PinService>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.PlaylistService>();
        services.AddSingleton<PocketMusic.Core.Library.SmartPlaylists.SmartPlaylistService>();
        services.AddSingleton<IPlaylistRepository>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Ui.PlaylistService>());
        services.AddSingleton(new PocketMusic.Library.LibraryScrollProbe(() =>
            global::Android.Util.Log.IsLoggable("PMScroll", global::Android.Util.LogPriority.Debug)));
        services.AddSingleton<PocketMusic.Library.LibraryActions>();
        services.AddSingleton<IPlaylistLookup, PocketMusic.Library.PlaylistLookup>();
        services.AddSingleton<SaveQueueViewModel>();
        services.AddSingleton<ITrackMenuPresenter>(sp => sp.GetRequiredService<PocketMusic.Library.LibraryActions>());
        services.AddSingleton<PocketMusic.Library.IImagePicker, AndroidCoverPicker>();
        services.AddSingleton<ImportSheetViewModel>();
        services.AddSingleton<ImportStatusStripViewModel>();
        services.AddSingleton<ImportSummaryPresenter>();
        services.AddSingleton<FolderStepViewModel>();
        services.AddSingleton<ImportEntryViewModel>();

        // Listening journal, Continue positions and Favorites.
        services.AddSingleton(JournalTuning.Default);
        services.AddSingleton<PlayEventRepository>();
        services.AddSingleton<ListenStatsRepository>();
        services.AddSingleton<ResumePointRepository>();
        services.AddSingleton<FeedbackRepository>();
        services.AddSingleton<ReactionSignalService>();
        services.AddSingleton(sp => new ListeningJournal(
            sp.GetRequiredService<PlayEventRepository>(),
            AndroidElapsedClock.Instance,
            sp.GetRequiredService<ILogger<ListeningJournal>>(),
            sp.GetRequiredService<JournalTuning>(),
            sp.GetRequiredService<ExcludedSession>()));
        services.AddSingleton<ResumePointStore>();
        services.AddSingleton<DatabaseContinuePlaylistSource>();
        services.AddSingleton<IContinuePlaylistSource>(sp => sp.GetRequiredService<DatabaseContinuePlaylistSource>());
        services.AddSingleton<ContinueService>();
        services.AddSingleton<IContinueProvider>(sp => sp.GetRequiredService<ContinueService>());
        services.AddSingleton<FavoritesService>();
        services.AddSingleton<IFavoritesService>(sp => sp.GetRequiredService<FavoritesService>());
        // After the playback participant: its reset closes the open event on the player thread before the journal is paused.
        services.AddSingleton<IRestoreParticipant, JournalRestoreParticipant>();
        services.AddTransient<FavoriteStateViewModel>();

        // Recommendations v1: the taste, the graph of artists, the ranking, the reactions and the measures. Only the
        // graph asks the network, about MusicBrainz IDs of the library.
        services.AddSingleton(_ => new ExcludedSession(AndroidElapsedClock.Instance));
        services.AddSingleton<PocketMusic.Core.Recommendations.Taste.AffinityStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Graph.ArtistGraphStore>();
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>>()));
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Graph.ArtistGraphRefresh(
            sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>(),
            sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Recommendations.Graph.ArtistGraphRefresh>>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks>()));
        // The facets of the taste by the sound and the moods of «Моё радио»; without the model of the sound both are empty.
        services.AddSingleton<PocketMusic.Core.Recommendations.Facets.FacetStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Facets.MoodCatalog>();
        services.AddTransient<MoodChipsViewModel>();
        services.AddSingleton<PocketMusic.Core.Recommendations.RecommendationService>();
        // Tracks outside the collection in the radio and the mixes: a night search fills the pool; only
        // the stream of a chosen track is asked for while it plays, and it is kept in the cache of the app.
        services.AddSingleton<NetworkTrackAccess>();
        services.AddSingleton<INetworkTrackAccess>(sp => sp.GetRequiredService<NetworkTrackAccess>());
        services.AddSingleton<NetworkTrackStore>();
        // What the editions and the radio will play is received ahead, only while the app is not on the screen and no music plays.
        services.AddSingleton<PocketMusic.Core.Platform.AppPresence>();
        // «Фоновые процессы»: what the app does by itself, and what the owner starts by hand.
        services.AddSingleton<PocketMusic.Core.Background.BackgroundSwitches>();
        services.AddSingleton<IPowerStatus, AndroidPowerStatus>();
        services.AddSingleton<PocketMusic.Core.Background.BackgroundPower>();
        services.AddSingleton<PowerJobs>();
        services.AddSingleton<PocketMusic.Core.Background.IBackgroundRunner, OwnerJobs>();
        services.AddSingleton<PocketMusic.Core.Background.BackgroundProcesses>();
        services.AddSingleton<PocketMusic.Settings.BackgroundSettingsViewModel>();
        services.AddSingleton<PocketMusic.Settings.QuickSetupViewModel>();
        services.AddSingleton<BackgroundCalm>();
        services.AddSingleton(sp => new NetworkStock(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<PocketMusic.Core.Recommendations.RecommendationService>(),
            sp.GetRequiredService<NetworkStreamResolver>(), sp.GetRequiredService<INetworkTrackCache>(), sp.GetRequiredService<INetworkStockFiller>(), sp.GetRequiredService<INetworkTrackAccess>(),
            sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<NetworkTrackKeeper>(), sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStock>>(),
            token => sp.GetRequiredService<NetworkPoolJob>().RunAsync(token),
            // Receiving bytes is light work: the system says when the phone is really hot, its forecast is too careful for that.
            () => (context.GetSystemService(Context.PowerService) as global::Android.OS.PowerManager)?.CurrentThermalStatus >= global::Android.OS.ThermalStatus.Moderate));
        services.AddSingleton<NetworkPoolJob>();
        services.AddSingleton(sp => new Playback.NetworkTrackCache(context, sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Playback.NetworkTrackCache>>(), () => sp.GetRequiredService<Playback.NetworkTrackStreams>()));
        services.AddSingleton<INetworkTrackCache>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<INetworkPrefetcher>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<INetworkStockFiller>(sp => sp.GetRequiredService<Playback.NetworkTrackCache>());
        services.AddSingleton<INetworkStreamSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeStreamResolver>());
        // The start of a track from the network, measured by stages for the log and the debug command.
        services.AddSingleton<NetworkStartTimeline>();
        services.AddSingleton(sp => new NetworkStreamResolver(sp.GetRequiredService<INetworkStreamSource>(), sp.GetRequiredService<NetworkTrackStore>(),
            sp.GetRequiredService<INetworkTrackAccess>(), sp.GetRequiredService<INetworkTrackCache>(), () => sp.GetRequiredService<NetworkTrackAccess>().WifiOnly,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStreamResolver>>(), sp.GetRequiredService<NetworkStartTimeline>()));
        services.AddSingleton<NetworkStreamGuard>();
        services.AddSingleton<Playback.NetworkTrackStreams>();
        services.AddSingleton<INetworkPlayback, NetworkPlayback>();
        services.AddSingleton<NetworkCacheLimit>();
        services.AddSingleton<NetworkTrackFiles>();
        services.AddSingleton(sp => new NetworkLoudness(sp.GetRequiredService<NetworkTrackFiles>(), sp.GetRequiredService<PocketMusic.Core.Analysis.IAudioAnalyzer>(),
            sp.GetRequiredService<LibraryDbWriter>(), Path.Combine(context.CacheDir!.AbsolutePath, "network-loudness"), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NetworkLoudness>>(), sp.GetRequiredService<PocketMusic.Core.Analysis.IAnalysisConditions>(),
            sp.GetRequiredService<PocketMusic.Core.Analysis.DecodeGuard>()));
        services.AddSingleton(sp => new NetworkTrackKeeper(sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>(),
            sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<ILogger<NetworkTrackKeeper>>(), sp.GetRequiredService<FavoritesService>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(), sp.GetRequiredService<PlayEventRepository>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<INetworkTrackCache>()));
        services.AddSingleton<PocketMusic.Core.Sharing.TrackSharing>();
        services.AddSingleton<PocketMusic.Sharing.TrackShareActions>();
        services.AddSingleton(sp => new PocketMusic.Core.Acquisition.Discography.SongAlbums(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<NetworkTrackStore>(),
            sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>(), sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudCatalog>(),
            async (album, token) => (await sp.GetRequiredService<PocketMusic.Core.Acquisition.Discography.DiscographyCatalog>().EditionsAsync(new(album.Artist ?? ""),
                new(album.Id, album.Title, PocketMusic.Core.Acquisition.Discography.ReleaseTypes.None), null, true, token).ConfigureAwait(false)).Select(e => e.Tracks.Count).FirstOrDefault(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Acquisition.Discography.SongAlbums>>()));
        services.AddSingleton<PocketMusic.NetworkTracks.SongAlbumFlow>();
        services.AddSingleton<PocketMusic.Core.Library.Indexing.ArtistJoins>();
        services.AddSingleton<PocketMusic.Library.ArtistCorrectionFlow>();
        services.AddSingleton<PocketMusic.NetworkTracks.NetworkTrackActions>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Control.TasteReactions>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Control.TasteReset>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.ExposureLog>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.RecommendationMetrics>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.IPopularityObserver, PocketMusic.Core.Recommendations.Evaluation.PopularityScale>();
        services.AddSingleton<PocketMusic.Recommendations.RecommendationActions>();
        services.AddTransient<PocketMusic.Settings.SoundAnalysisViewModel>();
        services.AddTransient<PocketMusic.Recommendations.RecommendationSettingsViewModel>();

        // Generated lists, radio, smart shuffle and «Автопродолжение». Only the feed of new releases and the night
        // search for «Можно скачать» ask the network, each under its own operation.
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.EditionStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.EditionService>();
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Editions.FreshReleases(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>(), sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Recommendations.Editions.FreshReleases>>(), sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks>()));
        services.AddSingleton<PocketMusic.Core.Recommendations.Fragments.IFragmentDecoder>(sp => sp.GetRequiredService<Analysis.MediaCodecDecoder>());
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Fragments.FragmentSource(sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>(),
            sp.GetRequiredService<IAppDirectories>()));
        services.AddSingleton<PocketMusic.Core.Recommendations.Fragments.ICandidateSound, PocketMusic.Core.Recommendations.Fragments.CandidateSound>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.DiscoveryShelf>();
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.IStyleReleases>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Core.Recommendations.Endless.EndlessQueue>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.IReleaseOffers, PocketMusic.Core.Recommendations.Editions.ReleaseOffers>();
        services.AddSingleton<PocketMusic.Editions.OfferActions>();
        services.AddSingleton<PocketMusic.Editions.RadioActions>();

        // «Итоги» of a month and «Мой год»: made of the listening journal on the phone; a picture only by a press.
        services.AddSingleton<PocketMusic.Core.Recommendations.Recaps.RecapStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Recaps.RecapService>();
        services.AddSingleton(sp => new SharedImageFiles(Path.Combine(context.CacheDir!.AbsolutePath, AndroidShareImage.Folder), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IShareImage, AndroidShareImage>();

        // App shell: tabs, mini player, «Сейчас играет», queue, home, lyrics. ShellNavigator replaces NoImportNavigator.
        services.AddSingleton<AndroidAppLifecycle>();
        services.AddSingleton<IAppLifecycle>(sp => sp.GetRequiredService<AndroidAppLifecycle>());
        services.AddSingleton<IShareText, AndroidShareText>();
        services.AddSingleton<ISourceLinkLauncher, AndroidSourceLinkLauncher>();
        services.AddSingleton<AndroidSystemGestureInsets>();
        services.AddSingleton<ISystemGestureInsets>(sp => sp.GetRequiredService<AndroidSystemGestureInsets>());
        services.AddSingleton<ShellQueries>();
        services.AddSingleton<LyricsTagReader>();
        services.AddSingleton<LyricsRepository>();
        services.AddSingleton<ILyricsSource>(sp => sp.GetRequiredService<LyricsRepository>());
        services.AddSingleton<LyricsIndexer>();
        services.AddSingleton<ITrackFacts, LibraryTrackFacts>();
        services.AddSingleton(sp => new NetworkCovers(sp.GetRequiredService<PocketMusic.Core.Sources.IArtworkSource>(), sp.GetRequiredService<INetworkTrackAccess>(),
            () => sp.GetRequiredService<NetworkTrackAccess>().WifiOnly, sp.GetRequiredService<ThumbnailCache>()));
        services.AddSingleton<ITrackInfoSource, CatalogueTrackInfoSource>();
        services.AddSingleton<PlaybackSession>();
        services.AddSingleton(sp => PocketMusic.Library.LibraryPages.Register(new PageRegistry(), sp));
        services.AddSingleton<ShellNavigator>();
        services.AddSingleton<INavigator>(sp => sp.GetRequiredService<ShellNavigator>());
        services.AddSingleton<IImportNavigator, PocketMusic.Library.LibraryImportNavigator>();
        services.AddSingleton<MiniPlayerViewModel>();
        services.AddSingleton<QueueSheetViewModel>();
        services.AddSingleton<ITrackSoundSource, LibraryTrackSound>();
        services.AddSingleton<Func<PocketMusic.Health.TagEditorViewModel>>(sp => sp.GetRequiredService<PocketMusic.Health.TagEditorViewModel>);
        services.AddSingleton<NowPlayingViewModel>();
        services.AddSingleton<ITrackDetailsPresenter>(sp => sp.GetRequiredService<NowPlayingViewModel>());
        services.AddSingleton<PlaybackMessagePresenter>();
        services.AddSingleton<IHomeSource, LibraryHomeSource>();
        services.AddSingleton<HomeArtwork>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Stats.IStatistics, PocketMusic.Core.Recommendations.Stats.StatisticsReader>();
        services.AddTransient<PocketMusic.Stats.StatisticsViewModel>();
        // Local search: the FTS5 index, the search service, the history, on-device voice input and the tab root.
        services.AddSingleton<PocketMusic.Core.Search.Index.SearchIndexMaintainer>();
        services.AddSingleton<PocketMusic.Core.Search.Index.ISearchIndexStatus>(sp => sp.GetRequiredService<PocketMusic.Core.Search.Index.SearchIndexMaintainer>());
        services.AddSingleton<IRestoreParticipant, PocketMusic.Core.Search.Index.SearchRestoreParticipant>();
        services.AddSingleton<PocketMusic.Core.Search.SearchService>();
        services.AddSingleton<PocketMusic.Core.Search.SearchHistory>();

        // Android Auto: the tree, the voice and the covers over the collection only.
        services.AddSingleton(sp => new PocketMusic.Core.Playback.Car.CarCatalogue(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Ui.LibraryCatalogue>(), sp.GetRequiredService<PocketMusic.Core.Recommendations.Editions.EditionStore>(),
            sp.GetRequiredService<PocketMusic.Core.Search.Index.ISearchIndexStatus>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Search.SearchService>>(),
            sp.GetRequiredService<TimeProvider>(),
            () => sp.GetRequiredService<IStorageAccess>().AwaitingUpgradeGrant || sp.GetRequiredService<IDatabaseProblemSource>().Problem is not null,
            sp.GetRequiredService<INetworkTrackAccess>()));
        services.AddSingleton<PocketMusic.Core.Playback.Car.CarBrowseTree>();
        services.AddSingleton<PocketMusic.Core.Playback.Car.CarPlayback>();
        services.AddSingleton<PocketMusic.Android.Search.AndroidSpeechInput>();
        services.AddSingleton<ISpeechInput>(sp => sp.GetRequiredService<PocketMusic.Android.Search.AndroidSpeechInput>());
        services.AddSingleton<PocketMusic.Search.ISearchHost, PocketMusic.Search.SearchHost>();
        services.AddSingleton<PocketMusic.Core.Sources.Links.IMusicLinkResolver>(sp =>
            new PocketMusic.Core.Sources.Links.MusicLinkResolver(
                sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
                sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<PocketMusic.Core.Sources.Links.MusicLinkResolver>>()));
        services.AddSingleton<PocketMusic.Search.SearchViewModel>();
        services.AddSingleton(sp => PocketMusic.Search.SearchPages.Root(PocketMusic.Library.LibraryPages.Root(ShellRoots.Register(new TabRootRegistry(), sp.GetRequiredService<HomeViewModel>()), sp.GetRequiredService<PocketMusic.Library.LibraryActions>()), sp));
        services.AddSingleton<ShellViewModel>();

        // Settings and local diagnostics.
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<IRestoreParticipant>(sp => (SettingsStore)sp.GetRequiredService<ISettingsStore>());
        services.AddSingleton<IRestoreParticipant>(sp => sp.GetRequiredService<TelegramLeftovers>());
        services.AddSingleton<PlaybackSettingsBridge>();
        services.AddSingleton<BackgroundCache>();
        services.AddSingleton(sp => new SettingsCache(context.CacheDir!.AbsolutePath, sp.GetRequiredService<ThumbnailCache>(),
            () =>
            {
                ((AndroidArtworkPalette)sp.GetRequiredService<IArtworkPalette>()).Clear();
                sp.GetRequiredService<BackgroundCache>().Clear();
            }, sp.GetRequiredService<ILogger<SettingsCache>>(), sp.GetRequiredService<INetworkTrackCache>()));
        services.AddSingleton<IStorageSettings, StorageSettings>();
        services.AddSingleton(_ => AndroidSettingsDiagnostics.ReadVersion(context));
        services.AddSingleton(sp => new DiagnosticsArchive(sp.GetRequiredService<FileLoggerProvider>(),
            Path.Combine(context.CacheDir!.AbsolutePath, "export")));
        services.AddSingleton(sp => new PocketMusic.Core.Networking.ConnectionRouteLog(
            sp.GetRequiredService<ILogger<PocketMusic.Core.Networking.ConnectionRouteLog>>(),
            family => Com.Pocketmusic.Playback.ConnectionRoutes.Counts(family.ToString())!));
        services.AddSingleton<AndroidSettingsDiagnostics>();
        services.AddSingleton<ISettingsDiagnostics>(sp => sp.GetRequiredService<AndroidSettingsDiagnostics>());
        services.AddSingleton<ISettingsRestore>(sp => sp.GetRequiredService<RestoreViewModel>());
        services.AddSingleton<PocketMusic.Settings.IAppLanguage, Shell.AndroidAppLanguage>();
        services.AddAppUpdates(context);
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<EqualizerViewModel>();
        services.AddTransient<StoredItemsViewModel>();
        services.AddTransient(sp => new FolderSearchViewModel(
            ActivatorUtilities.CreateInstance<FolderStepViewModel>(sp, ActivatorUtilities.CreateInstance<FolderFinder>(sp), false),
            sp.GetRequiredService<AccessGateViewModel>(), sp.GetRequiredService<IStorageAccess>()));

        // Downloads: jobs in the database, one UIDT executor, the page «Загрузки» and automatic work in portions.
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.ChannelSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.YouTube.YouTubeSource>();
        services.AddSingleton<PocketMusic.Core.Sources.Bandcamp.BandcampClient>();
        services.AddSingleton<Com.Pocketmusic.Playback.PlaybackSources.IPreviewFactory, PocketMusic.Android.Sources.Bandcamp.BandcampPreviewFactory>();
        services.AddSingleton<PocketMusic.Core.Sources.Bandcamp.BandcampDiscography>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.Bandcamp.BandcampSource>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Downloads.ILinkIntake, PocketMusic.Downloads.LinkIntake>();
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadJobStore>();
        services.AddSingleton<PocketMusic.Core.Extractor.IExtractorVersionReferences>(sp => sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>());
        services.AddSingleton<PocketMusic.Core.Acquisition.IDownloadEngine, PocketMusic.Core.Acquisition.YtDlpDownloadEngine>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IDownloadFiles, PocketMusic.Core.Acquisition.LocalDownloadFiles>();
        services.AddSingleton<PocketMusic.Android.Downloads.AndroidMediaVerifier>();
        services.AddSingleton<IMediaVerifier>(sp => new PocketMusic.Core.Analysis.GuardedMediaVerifier(
            sp.GetRequiredService<PocketMusic.Core.Analysis.DecodeGuard>(), sp.GetRequiredService<PocketMusic.Android.Downloads.AndroidMediaVerifier>()));
        services.AddSingleton<INetworkStatus, PocketMusic.Android.Downloads.AndroidNetworkStatus>();
        services.AddSingleton<IThermalStatus, PocketMusic.Android.Downloads.AndroidThermalStatus>();
        services.AddSingleton<ISystemPanels, PocketMusic.Android.Downloads.AndroidSystemPanels>();
        services.AddSingleton<IBackgroundWork, PocketMusic.Android.Downloads.AndroidBackgroundWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadFileReplacement>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork, PocketMusic.Core.Acquisition.DownloadedWebmCheck>();
        services.AddSingleton(sp => new PocketMusic.Core.Acquisition.DownloadRunner(
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadEngine>(),
            sp.GetRequiredService<IMediaVerifier>(),
            sp.GetRequiredService<IPublishRequests>(),
            sp.GetRequiredService<IStorageAccess>(),
            sp.GetRequiredService<INetworkStatus>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadFiles>(),
            sp.GetRequiredService<IAppDirectories>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Acquisition.DownloadRunner>>(),
            enrichment: sp.GetService<PocketMusic.Core.Acquisition.IDownloadEnrichment>(),
            covers: sp.GetRequiredService<PocketMusic.Core.Acquisition.Discography.DiscographyCovers>(),
            tags: sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.TagWriter>(),
            replacement: sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadFileReplacement>(),
            downloadCovers: sp.GetRequiredService<PocketMusic.Core.Metadata.CoverArt.DownloadCoverService>(),
            trackSearch: sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>(),
            startupGate: token => WaitForDownloadStartupAsync(sp, token),
            cached: sp.GetRequiredService<NetworkTrackFiles>(), calm: sp.GetRequiredService<BackgroundCalm>()));
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadCoordinator>();
        services.AddSingleton<PocketMusic.Core.Acquisition.MaintenanceBatches>();
        services.AddSingleton<MaintenanceBatchScheduler>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceScheduler>(sp => sp.GetRequiredService<MaintenanceBatchScheduler>());
        services.AddSingleton<PocketMusic.Android.Downloads.DownloadNotifications>();
        services.AddSingleton<PocketMusic.Downloads.DownloadsViewModel>();

        // Search of the network: sources, the pipeline of results, the wishlist and the preview of a copy.
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeArtistPage>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>());
        CoverServices.Register(services);
        services.AddSingleton<PocketMusic.Core.Search.Online.AlbumTotals>();
        services.AddSingleton<PocketMusic.Core.Search.Online.CollectionMatcher>();
        services.AddSingleton<PocketMusic.Core.Search.Online.IRecordingIdentity, PocketMusic.Core.Search.Online.CachedRecordingIdentity>();
        services.AddSingleton<PocketMusic.Core.Search.Online.OnlineSearch>();
        services.AddSingleton<PocketMusic.Core.Search.Online.SearchSessionStore>();
        services.AddSingleton<PocketMusic.Discography.DiscographyPages>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyStore>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.YouTubeDiscography>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyCatalog>();
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeVideoChannels>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.ArtistSongSearch>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyCovers>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistStore>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.ArtistFollows>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.ISubscriptionDownloads, PocketMusic.Core.Acquisition.Follow.SubscriptionDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.FollowCheck>();
        services.AddSingleton<Work.FollowNotifications>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistOwnership>();
        services.AddSingleton<PocketMusic.Core.Acquisition.NetworkTrackDownloads>();
        services.AddSingleton<PocketMusic.Downloads.IWishlistSink, PocketMusic.Downloads.WishlistSink>();
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeStreamResolver>();
        services.AddSingleton<PocketMusic.Core.Preview.IPreviewStreamResolver, PocketMusic.Core.Sources.Bandcamp.SourcePreviewResolver>();
        services.AddSingleton<PocketMusic.Core.Playback.IPreviewMarker, PocketMusic.Core.Playback.PreviewMarkerStore>();
        services.AddSingleton<PocketMusic.Core.Playback.IPreviewPlayback>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());
        services.AddSingleton<PocketMusic.Core.Playback.IRadioPlayback>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());
        services.AddSingleton<PocketMusic.Core.Preview.PreviewController>();
        services.AddSingleton<PocketMusic.Downloads.ICandidatePreview, PocketMusic.Downloads.CandidatePreview>();
        services.AddSingleton<PocketMusic.Downloads.IStagedCopyPreview, PocketMusic.Downloads.StagedCopyPreview>();
        services.AddSingleton<PocketMusic.Search.NetworkSearchActions>();

        services.AddSingleton<SoulseekShares>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.IUploadingFiles>(sp => sp.GetRequiredService<SoulseekShares>());
        services.AddSingleton(sp => new SoulseekSession(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<OutboundBoundary>(), sp.GetRequiredService<INetworkStatus>(), sp.GetRequiredService<IStorageAccess>(),
            sp.GetRequiredService<LibraryEvents>(), sp.GetRequiredService<SoulseekShares>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SoulseekSession>>(), () => new SoulseekWire(sp.GetRequiredService<SoulseekShares>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SoulseekWire>>())));
        services.AddSingleton<SoulseekSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<SoulseekSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.ISource, SoulseekDownload>();
        services.AddTransient<SoulseekSettingsViewModel>();

        // SoundCloud: search, account catalog and preview through api-v2, downloads of streams through yt-dlp.
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudHealth>();
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudClient>();
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudCatalog>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.SoundCloud.SoundCloudSource>();
        services.AddSingleton<PocketMusic.Core.Preview.ISourcePreviewResolver, PocketMusic.Core.Sources.SoundCloud.SoundCloudStreamResolver>();
        services.AddSingleton<PocketMusic.Core.Sources.IArtistAliases, PocketMusic.Core.Sources.LibraryArtistAliases>();
        services.AddSingleton<PocketMusic.Core.Preview.PreviewStreamGuard>();

        services.AddSingleton(sp => new PodcastStore(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>(),
            Path.Combine(context.FilesDir!.AbsolutePath, "podcasts")));
        services.AddSingleton(sp =>
        {
            var podcasts = new PodcastDownloads(sp.GetRequiredService<PodcastStore>(),
                sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(), sp.GetRequiredService<ExternalServices>(),
                sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<ILogger<PodcastDownloads>>(), sp.GetRequiredService<IBackgroundWork>(),
                sp.GetRequiredService<VideoAudio>());
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>().WifiOnlyChanged += podcasts.FollowWifiRule;
            return podcasts;
        });
        services.AddSingleton<VideoAudio>();
        services.AddSingleton(sp =>
        {
            var outbound = sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>();
            return new VideoPodcasts(sp.GetRequiredService<PodcastStore>(), outbound.CreateClient(), outbound, sp.GetRequiredService<ExternalServices>(),
                sp.GetRequiredService<PocketMusic.Core.Platform.IExtractorRuntime>(), sp.GetRequiredService<IAppDirectories>(),
                sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeVideoChannels>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<VideoPodcasts>>());
        });
        services.AddSingleton(sp => new PodcastRefresh(sp.GetRequiredService<PodcastStore>(),
            sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(), sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<PodcastDownloads>(), sp.GetRequiredService<ILogger<PodcastRefresh>>(),
            sp.GetRequiredService<VideoPodcasts>()));
        services.AddSingleton(sp => new PodcastSearchClient(sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PocketMusic.Podcasts.PodcastConsent>();
        services.AddTransient<PocketMusic.Podcasts.PodcastViewModel>();
        services.AddSingleton<PodcastJobs>();
        services.AddSingleton<EpisodeStream>();
        services.AddSingleton<IPodcastPlayback>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());

        // Internet radio: the catalog of Radio Browser and the streams of the stations, under «Интернет-радио».
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioStations(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioBrowserClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioBrowserClient>>()));
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioStreamGuard(sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<OutboundJournal>(), sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioStreamGuard>>(),
            sp.GetRequiredService<PocketMusic.Core.InternetRadio.RadioStations>(), sp.GetRequiredService<IAppSettings>()));
        services.AddSingleton<PocketMusic.InternetRadio.RadioConsentViewModel>();
        services.AddSingleton<PocketMusic.InternetRadio.RadioActions>();
        services.AddSingleton<PocketMusic.InternetRadio.RadioViewModel>();
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioLinkCheck(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<PocketMusic.Core.InternetRadio.RadioStations>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioLinkCheck>>(), sp.GetRequiredService<IAppSettings>()));

        // Metadata enrichment: MusicBrainz and Cover Art Archive through the outbound boundary, identification of imported tracks and tag writes.
        services.AddSingleton(PocketMusic.Core.Metadata.MetadataTuning.Default);
        services.AddSingleton(sp => PocketMusic.Core.Metadata.MetadataUserAgent.ForBuild(sp.GetRequiredService<InstalledVersion>().Name));
        services.AddSingleton<PocketMusic.Core.Metadata.MetadataCache>();
        services.AddSingleton<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzQueue>();
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(transport =>
                new PocketMusic.Core.Networking.HostRequestSpacing(transport, sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>().RequestInterval, sp.GetRequiredService<TimeProvider>(), "musicbrainz.org")),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzQueue>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.CoverArt.CoverArtClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>(),
            sp.GetRequiredService<IPublishFileSystem>(),
            Path.Combine(context.FilesDir!.AbsolutePath, "covers"),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.CoverArt.CoverArtClient>>()));
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.CoverArt.CoverRefreshWork>());
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.Identifier>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.TagWriter>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks, PocketMusic.Core.Metadata.Enrichment.PlaybackInUse>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PocketMusic.Core.Metadata.Enrichment.FileRewriter>(sp,
            Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "album-pictures")));
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentStore>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentEngine>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentWork>());
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>());

        // Library health: the report, its fixes and the owner's tag editors.
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthSignals>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthQueries>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthDismissals>();
        services.AddSingleton<PocketMusic.Core.Library.Health.DuplicateMerger>();
        services.AddSingleton<PocketMusic.Core.Library.Health.ReplacementRejections>();
        // «Достаточное качество»: every weighing of a copy reads it.
        services.AddSingleton<PocketMusic.Core.Search.Matching.QualitySettings>();
        services.AddSingleton<PocketMusic.Core.Library.Health.BetterCopySearch>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumReplacement>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumBetterCopy>();
        // The monthly check of the albums and the single tracks: it offers the copy it found, kept with the offer.
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumQualityOffers>();
        services.AddSingleton<PocketMusic.Core.Library.Health.OfferReplacement>();
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.AlbumQualityCheck(sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumQualityOffers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumBetterCopy>(), sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<BackgroundCalm>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.AlbumQualityCheck>>(),
            sp.GetService<PocketMusic.Core.Sources.Soulseek.SoulseekSession>(), () => sp.GetRequiredService<PocketMusic.Core.Acquisition.MaintenanceBatches>().IsTooWarm));
        // «Заменять автоматически»: the sure copies of the offers, downloaded by a job of their own.
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.QualityReplacements(sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumQualityOffers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumBetterCopy>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.OfferReplacement>(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(), sp.GetRequiredService<PocketMusic.Core.DataSafety.Publishing.FileSwapService>(),
            sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.QualityReplacements>>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadRunner>(),
            sp.GetRequiredService<PocketMusic.Core.Upgrades.IUpgradeConditions>(), sp.GetRequiredService<ITrafficMeter>(), sp.GetRequiredService<BackgroundNetwork>()));
        services.AddSingleton<PocketMusic.Upgrades.AlbumQualityViewModel>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumCompletion>();
        services.AddSingleton<PocketMusic.Core.Library.Health.ImportHold>();
        services.AddSingleton<PocketMusic.Core.Library.Import.IImportCandidates>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.ImportHold>());
        services.AddSingleton<PocketMusic.Core.Library.Health.BetterCopyOutcomes>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IReplacementCandidates>(sp =>
            sp.GetRequiredService<PocketMusic.Core.Library.Health.BetterCopyOutcomes>());
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthFixes>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthBatch>();
        services.AddSingleton<PocketMusic.Core.Library.Health.LegacyTagsFix>();
        // «Исправлять названия и обложки»: untidy names by the fingerprint first, then by the safe rules; poor covers of identified albums.
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.TidyFixes(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.FileRewriter>(), sp.GetRequiredService<PocketMusic.Core.Library.Tags.TagReader>(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.TidyFixes>>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>(), sp.GetRequiredService<PocketMusic.Core.Analysis.AnalysisStore>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthSignals>(),
            () => sp.GetRequiredService<PocketMusic.Core.Background.BackgroundSwitches>().Analysis, gathersAlbums: true));
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumRegroups>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumRegroupWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumRegroupWork>());
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyCovers>();
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyWork>());
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyCoordinator>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PocketMusic.Core.Metadata.Enrichment.OwnerTagEditor>(sp,
            Path.Combine(context.NoBackupFilesDir!.AbsolutePath, PocketMusic.Core.Metadata.Enrichment.OwnerEditBackup.CoverFolder)));
        services.AddSingleton(sp => new PocketMusic.Health.HealthServices(
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthDismissals>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.DuplicateMerger>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthFixes>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthBatch>(),
            sp.GetService<PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.LegacyTagsFix>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyFixes>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyCovers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumRegroups>()));
        services.AddSingleton<PocketMusic.Health.IHealthNavigation, PocketMusic.Health.HealthNavigation>();
        services.AddSingleton<PocketMusic.Shell.SheetPresenter>();
        services.AddSingleton<PocketMusic.Downloads.MobileDownloadPrompt>();
        services.AddSingleton<PocketMusic.Health.BetterCopyFlow>();
        services.AddSingleton<PocketMusic.Player.IAlbumFileActions, PocketMusic.Health.HealthAlbumFileActions>();
        services.AddSingleton<PocketMusic.Health.IAnalysisWait, PocketMusic.Health.AnalysisWaitReason>();
        services.AddSingleton<PocketMusic.Player.ITrackFileActions, PocketMusic.Health.HealthTrackFileActions>();
        services.AddTransient<PocketMusic.Health.HealthReportViewModel>();
        services.AddTransient<PocketMusic.Health.HealthCategoryViewModel>();
        services.AddTransient<PocketMusic.Health.TagEditorViewModel>();

        // Quality upgrades: the pilot on the confirmed list with its traffic budget, and the marks for Soulseek.
        services.AddSingleton<BackgroundNetwork>();
        services.AddSingleton<ITrafficMeter, AndroidTrafficMeter>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeConditions, AndroidUpgradeConditions>();
        services.AddSingleton<UpgradeJobs>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeScheduler>(sp => sp.GetRequiredService<UpgradeJobs>());
        services.AddSingleton(PocketMusic.Core.Upgrades.CopyCheckEvidence.Shipped);
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradeBudget>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradeSteps>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeSearch, PocketMusic.Core.Upgrades.YouTubeUpgradeSearch>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeProbe, PocketMusic.Core.Upgrades.UpgradeProbe>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradePilot>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradePilotWork>();
        services.AddSingleton<PocketMusic.Core.Upgrades.SoulseekMarks>();
        // The nightly recheck of the wishlist, with the traffic count and the conditions of the upgrades.
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckNight>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckConditions>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckBudget>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckRuns>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckSources>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckSearch>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckPass>();
        services.AddSingleton<WishlistRecheckJobs>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.IRecheckScheduler>(sp => sp.GetRequiredService<WishlistRecheckJobs>());
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.WishlistRecheckService>();
        services.AddSingleton<PocketMusic.Downloads.WishlistRecheckViewModel>();
        services.AddTransient<PocketMusic.Upgrades.SoulseekMarksViewModel>();

        // Lyrics and credits: LRCLIB through the outbound boundary, two requests per second at most; the
        // credits through the one queue of MusicBrainz. The enrichment engine takes both for its steps.
        PocketMusic.Metadata.MetadataServices.AddLyricsAndCredits(services);

        // History imports. The factory is never asked for a client by the import itself.
        services.AddSingleton<PocketMusic.Core.Sources.Imports.IImportNetworkFactory, PocketMusic.Core.Sources.Imports.IdleImportNetworkFactory>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.HistoryImportService>();
        services.AddTransient<PocketMusic.Imports.HistoryImportViewModel>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.AccountTransferService>();
        services.AddTransient<PocketMusic.Imports.AccountTransferViewModel>();
        services.AddTransient<PocketMusic.Imports.TransferredArtistsViewModel>();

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
        await RunStepAsync(logger, "clearing the previous export copies", () =>
        {
            services.GetRequiredService<PocketMusic.Core.Sources.Imports.HistoryExportCache>().ClearPreviousCopies();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        // The watcher follows the collection status: it starts once the folders exist, after any grant or retry.
        await RunStepAsync(logger, "the collection watcher", () =>
        {
            services.GetRequiredService<CollectionWatcher>();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        // The recovery of the import does not wait for the scan (which can take minutes): it waits only for the database. What
        // another process left is told apart from the files this one is receiving, so files shared during the start are safe.
        // Not awaited: without a database (a failed migration) it never ends, and the start must go on to its own screens.
        _ = RecoverImportAsync(services, logger);

        // The journal recovery and the ♥ sets wait for the migrations in the same way, not for the scan or the backups.
        _ = RecoverJournalAsync(services, logger);

        // Downloads: what a stopped process left is reconciled once the database is migrated, then the queue runs again.
        _ = StartDownloadsAsync(services, logger);

        // The search index is built in the background once the database is migrated.
        _ = EnsureSearchIndexAsync(services, logger);

        // The names the app gave to mixes, recaps and the unknown artist follow the interface language.
        _ = RefreshLocalizedNamesAsync(services, logger);

        // The widget is drawn anew: a force stop has cancelled its buttons.
        _ = RedrawWidgetAsync(services, logger);
        await RunStepAsync(logger, "the library", () => services.GetRequiredService<LibraryStartup>().StartAsync()).ConfigureAwait(false);

        // Not awaited for the same reason as the import: it waits for the database.
        _ = RunStepAsync(logger, "the recovery of transfers",
            () => services.GetRequiredService<PocketMusic.Core.Sources.Imports.AccountTransferService>().RecoverAsync());

        // Lyrics are read from the tags in the background, at a low priority, and again on every library change.
        _ = RunStepAsync(logger, "the lyrics", () => services.GetRequiredService<LyricsIndexer>().RunAsync());
        await RunStepAsync(logger, "the nightly backup", () =>
        {
            BackupScheduler.EnsureScheduled(services.GetRequiredService<Context>());
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await RunStepAsync(logger, "the catch-up backup", () => CatchUpBackupAsync(services, logger)).ConfigureAwait(false);
    }

    private static async Task RunStepAsync(ILogger logger, string step, Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, $"A step of the start failed: {step}.");
        }
    }

    /// <summary>
    /// Renames what the app named itself to the interface language once the database is migrated.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <returns>
    /// A task that completes after the rename.
    /// </returns>
    private static async Task RefreshLocalizedNamesAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            var writer = services.GetRequiredService<LibraryDbWriter>();
            await writer.Ready.ConfigureAwait(false);
            var language = PocketMusic.Core.Text.UiLanguage.Culture(Shell.AndroidLanguage.Applied ?? PocketMusic.Core.Text.UiLanguage.English);
            var renamed = await writer.ExecuteAsync(connection => LocalizedNames.Refresh(connection, language)).ConfigureAwait(false);
            if (renamed > 0)
                logger.LogInformation("Renamed {Count} generated names to the interface language.", renamed);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Generated names could not be renamed to the interface language.");
        }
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
        services.GetRequiredService<Work.FollowNotifications>().Relabel(context);
        // The widget draws the same playback state again, now in the new language, even when the playback service is stopped.
        _ = services.GetRequiredService<Widget.WidgetRenderer>().Updates.RefreshAsync();
        _ = RefreshLocalizedNamesAsync(services, logger);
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

    private static async Task EnsureSearchIndexAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
            var index = services.GetRequiredService<PocketMusic.Core.Search.Index.SearchIndexMaintainer>();

            // After a restore the database is another file: its index is built again once the collection is ready. This is followed before
            // the first check, which may fail or take long.
            var status = services.GetRequiredService<ICollectionStatus>();
            status.StatusChanged += (_, _) =>
            {
                if (status.Status == CollectionStatus.Ready)
                {
                    _ = CheckAsync();
                }
            };
            await CheckAsync().ConfigureAwait(false);

            async Task CheckAsync()
            {
                try
                {
                    await index.EnsureAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    logger.LogError(exception, "The search index could not be built.");
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The search index could not be built.");
        }
    }

    private static async Task WaitForDownloadStartupAsync(IServiceProvider services, CancellationToken token)
    {
        var status = await BackupJobPolicy.WaitForOutcomeAsync(services.GetRequiredService<ICollectionStatus>(), TimeSpan.FromMinutes(2), token)
            .ConfigureAwait(false);
        if (status == CollectionStatus.Ready)
            await services.GetRequiredService<Reconciler>().Completion.WaitAsync(token).ConfigureAwait(false);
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
        Task Step(string step, Func<Task> run) => RunStepAsync(logger, step, run);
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

    private static async Task RecoverImportAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            await services.GetRequiredService<ImportService>().ResumeAsync().ConfigureAwait(false);
            await services.GetRequiredService<ImportProgressService>().RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The import could not be recovered.");
        }
    }

    private static async Task RecoverJournalAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            await services.GetRequiredService<ListeningJournal>().RecoverAsync().ConfigureAwait(false);
            await services.GetRequiredService<IFavoritesService>().EnsureLoadedAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The listening journal could not be recovered.");
        }
    }

    /// <summary>
    /// Writes a catch-up snapshot when the last one is older than 36 hours. Nothing is
    /// written while the first-run restore is offered: a snapshot of the empty library must not hide the owner's copy.
    /// </summary>
    /// <param name="services">
    /// The app container.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    /// <returns>
    /// A task that completes when the catch-up snapshot, if any, is written.
    /// </returns>
    private static async Task CatchUpBackupAsync(IServiceProvider services, ILogger logger)
    {
        if (services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
        {
            return;
        }

        var backups = services.GetRequiredService<BackupService>();
        if (await backups.NeedsCatchUpAsync().ConfigureAwait(false))
        {
            logger.LogInformation("The last snapshot is older than 36 hours: writing a catch-up snapshot.");
            await backups.RunNowAsync().ConfigureAwait(false);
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
