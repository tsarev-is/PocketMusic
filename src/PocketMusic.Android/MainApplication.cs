using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Logging;
using PocketMusic.Android.Playback;
using PocketMusic.Core.Playback;
using PocketMusic.Android.Storage;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.ViewModels;
using PocketMusic.Android.DesignSystem;
using PocketMusic.DesignSystem;
using Android.Views;
using AndroidX.Core.View;

namespace PocketMusic.Android;

[Application]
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

    public override void OnCreate()
    {
        App.Services ??= BuildServices(this);
        base.OnCreate();
        _ = StartLibraryAsync(App.Services);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    private static ServiceProvider BuildServices(Context context)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .AddProvider(new LogcatLoggerProvider())
            .SetMinimumLevel(LogLevel.Debug));

        services.AddSingleton(context);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAppSettings, AndroidSettings>();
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
                if (MainActivity.Current?.Window is not { } window) return;
                var controller = WindowCompat.GetInsetsController(window, window.DecorView);
                if (controller == null) return;
                controller.AppearanceLightStatusBars = !dark;
                controller.AppearanceLightNavigationBars = !dark;
            },
            () => MainActivity.Current?.Intent?.GetStringExtra("pm.screen"),
            () => TimeSpan.FromMilliseconds(ViewConfiguration.LongPressTimeout)));
        services.AddSingleton<MainViewModel>();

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
            sp.GetRequiredService<ILogger<ThumbnailCache>>()));
        services.AddSingleton<IArtworkProvider>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailQueue>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<ILibraryScanner, LibraryScanner>();
        services.AddSingleton<ITrashPurger, TrashPurger>();
        services.AddSingleton<ILibraryCommands, LibraryCommands>();
        services.AddSingleton<LibraryQueries>();
        services.AddSingleton<CollectionFolders>();
        services.AddSingleton<LibraryStartup>();
        services.AddSingleton<ICollectionStatus>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<CollectionChangeHints>();
        services.AddSingleton<CollectionWatcher>();
        services.AddSingleton<ScanStatusStripViewModel>();
        services.AddSingleton<AccessGateViewModel>();
        services.AddSingleton<LibraryOverviewViewModel>();

        services.AddSingleton<IPlaybackSnapshotStore, PlaybackSnapshotStore>();
        services.AddSingleton<IPlaybackCatalogue, LibraryPlaybackCatalogue>();
        services.AddSingleton<PlaybackSessionState>();
        services.AddSingleton<MediaControllerPlaybackService>();
        services.AddSingleton<IPlaybackService>(sp => sp.GetRequiredService<MediaControllerPlaybackService>());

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
        try
        {
            // The watcher follows the collection status: it starts once the folders exist, after any grant or retry.
            services.GetRequiredService<CollectionWatcher>();
            await services.GetRequiredService<LibraryStartup>().StartAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Library start failed.");
        }
    }
}
