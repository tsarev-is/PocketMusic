using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Core.Updates;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Desktop;

/// <summary>
/// The steps of the start, and the work that goes on beside the app: the library, the stock of new tracks, the mixes, and the order in the
/// collection, each under its own switch and consent. A file of the owner changes only by the fixes of names, covers and albums, and each can be
/// reverted in the library health.
/// </summary>
internal static class DesktopStart
{
    private static readonly TimeSpan MixesEvery = TimeSpan.FromHours(1);

    // After the start the owner is using the app.
    private static readonly TimeSpan FirstStock = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LookForCalm = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FirstUpdate = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UpdatesEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// What must be ready before the window: the settings, the player, the pages.
    /// </summary>
    /// <param name="services">
    /// The container.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public static void Prepare(IServiceProvider services, ILogger logger)
    {
        var settings = services.GetRequiredService<ISettingsStore>();
        try
        {
            services.GetRequiredService<RestoreSwitcher>().RecoverAtStartup();
            settings.Reload();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Settings could not be loaded at startup.");
        }

        services.GetRequiredService<PlayerInUse>().Attach(services.GetRequiredService<DesktopPlaybackService>());
        services.GetRequiredService<PlaybackSettingsBridge>();
        services.GetRequiredService<EndlessQueue>().Start();
        AppStart.RegisterPages(services);
        HeadingMarker.Install();
    }

    /// <summary>
    /// Opens the library and lets the work around it go on in the background.
    /// </summary>
    /// <param name="services">
    /// The container.
    /// </param>
    /// <param name="language">
    /// Gives the language of the interface.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="token">
    /// Ends with the app.
    /// </param>
    /// <returns>
    /// A task that completes after the first pass.
    /// </returns>
    public static async Task RunAsync(IServiceProvider services, Func<string?> language, ILogger logger, CancellationToken token)
    {
        Task Step(string step, Func<Task> run) => AppStart.RunStepAsync(logger, step, run);
        Task Do(string step, Action run) => Step(step, () =>
        {
            run();
            return Task.CompletedTask;
        });

        await Do("clearing the previous export copies", () => services.GetRequiredService<HistoryExportCache>().ClearPreviousCopies()).ConfigureAwait(false);
        await Do("the folder watcher", () => services.GetRequiredService<FolderWatcher>()).ConfigureAwait(false);
        _ = AppStart.RecoverImportAsync(services, logger);
        _ = AppStart.RecoverJournalAsync(services, logger);
        if (HostFeatures.Current.PlaysNetworkTracks)
        {
            // A ♥ on a track outside the collection downloads it, and the limit of the cache follows its setting.
            await Do("the keeper of network tracks", () => services.GetRequiredService<NetworkTrackKeeper>()).ConfigureAwait(false);
            await Do("the limit of the network cache", () => services.GetRequiredService<NetworkCacheLimit>()).ConfigureAwait(false);
            _ = StockAsync(services, logger, token);
        }

        _ = StartDownloadsAsync(services, logger);
        _ = AppStart.EnsureSearchIndexAsync(services, logger);
        _ = AppStart.RefreshLocalizedNamesAsync(services, language, logger);
        _ = Do("the saved sign-ins", () => TellOfSecrets(services));
        await Step("the library", () => services.GetRequiredService<LibraryStartup>().StartAsync()).ConfigureAwait(false);
        _ = Step("the lyrics", () => services.GetRequiredService<LyricsIndexer>().RunAsync());
        await Do("the remote control of the phones", () => services.GetRequiredService<Core.Sync.RemoteHost>().Start()).ConfigureAwait(false);
        _ = Step("the music of the paired phones", () => services.GetRequiredService<Core.Sync.RemoteFollow>().RunAsync(token));
        _ = Step("the paired phones", () => services.GetRequiredService<Core.Sync.DeviceLink>().RunAsync(isComputer: true, token));
        _ = MixesAsync(services, logger, token);
        _ = MaintainAsync(services, logger, token);
        if (services.GetService<AppUpdater>() is { } updater)
            _ = UpdatesAsync(updater, logger, token);
        await Step("the catch-up backup", () => AppStart.CatchUpBackupAsync(services, logger)).ConfigureAwait(false);
    }

    // The app goes on without them, and they come back by themselves: the owner only must not take it for a lost sign-in.
    private static void TellOfSecrets(IServiceProvider services)
    {
        if (services.GetRequiredService<ISecretStore>().IsUnavailable)
            Dispatcher.UIThread.Post(() => services.GetRequiredService<SnackbarQueue>().Show(new(Strings.Settings_SecretsUnavailable)));
    }

    // A look at every start, and one a day while the app stays in the tray. The new version is only downloaded: the owner installs it.
    private static async Task UpdatesAsync(AppUpdater updater, ILogger logger, CancellationToken token)
    {
        await AppStart.RunStepAsync(logger, "the check for a new version", updater.CheckAtOpeningAsync).ConfigureAwait(false);
        try
        {
            for (var wait = FirstUpdate; ; wait = UpdatesEvery)
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
                await AppStart.RunStepAsync(logger, "the new version of the app", () => updater.RunAutomaticallyAsync(token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
    }

    private static async Task StartDownloadsAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "The downloads could not be reconciled at start.");
            return;
        }

        await AppStart.RunStepAsync(logger, "the check of the downloads", () => services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync())
            .ConfigureAwait(false);
        services.GetRequiredService<INetworkStatus>().Changed += (_, _) => _ = RecheckAsync(services, logger);
        services.GetRequiredService<IStorageAccess>().Changed += (_, _) => _ = RecheckAsync(services, logger);
        await RecheckAsync(services, logger).ConfigureAwait(false);
        await AppStart.RunStepAsync(logger, "the wishes the collection has", () =>
        {
            services.GetRequiredService<WishlistOwnership>().Start();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    private static Task RecheckAsync(IServiceProvider services, ILogger logger) =>
        AppStart.RunStepAsync(logger, "the waiting downloads", () => services.GetRequiredService<DownloadCoordinator>().RecheckAsync());

    // The order in the collection. What an earlier run left half done is settled first.
    private static async Task MaintainAsync(IServiceProvider services, ILogger logger, CancellationToken token)
    {
        await AppStart.RunStepAsync(logger, "the end of the scan", () => services.GetRequiredService<Reconciler>().Completion.WaitAsync(token)).ConfigureAwait(false);
        await AppStart.RunStepAsync(logger, "the enrichment", () => services.GetRequiredService<EnrichmentCoordinator>().StartAsync(token)).ConfigureAwait(false);
        await AppStart.RunStepAsync(logger, "the tidy pass", () =>
        {
            services.GetRequiredService<TidyCoordinator>().Start();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await AppStart.RunStepAsync(logger, "the maintenance", () => services.GetRequiredService<DesktopMaintenance>().RunAsync(token)).ConfigureAwait(false);
    }

    // New tracks for the mixes and the radio, received ahead, while the network costs nothing. A desktop has no jobs of the system: the work goes
    // on beside the app.
    private static async Task StockAsync(IServiceProvider services, ILogger logger, CancellationToken token)
    {
        var calm = services.GetRequiredService<BackgroundCalm>();
        try
        {
            for (var wait = FirstStock; ; )
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
                wait = LookForCalm;
                if (!MayLookForNew(services) || !calm.IsCalm || services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                    continue;
                await AppStart.RunStepAsync(logger, "the stock of network tracks", async () => wait = await FillStockAsync(services, token).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
    }

    // One choice for the search and for the receiving: «Кандидаты "Открытий"».
    private static bool MayLookForNew(IServiceProvider services) =>
        services.GetRequiredService<ExternalServices>().IsOperationEnabled(OutboundOperation.DiscoveryCandidates);

    // One run of the stock, which ends as soon as the owner switches the search off. Gives how long to wait after it.
    private static async Task<TimeSpan> FillStockAsync(IServiceProvider services, CancellationToken token)
    {
        var external = services.GetRequiredService<ExternalServices>();
        EventHandler? toggled = null;
        try
        {
            // It takes no turn at the network: nothing counts the traffic here, and the order in the collection would wait for a whole portion of tracks.
            using var allowed = new ConditionWatch(() => MayLookForNew(services), look => external.OperationToggled += toggled = (_, _) => look(),
                _ => external.OperationToggled -= toggled, token);
            return (await services.GetRequiredService<NetworkStock>().RunAsync(allowed.Token).ConfigureAwait(false)).Wait;
        }
        catch (OperationCanceledException)
        {
            return LookForCalm;
        }
    }

    // The mixes are counted from the own library. A desktop has no nightly job: what is due is made while the app is open.
    private static async Task MixesAsync(IServiceProvider services, ILogger logger, CancellationToken token)
    {
        using var timer = new PeriodicTimer(MixesEvery);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            do
            {
                if (services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                    continue;
                await AppStart.RunStepAsync(logger, "the mixes", async () =>
                {
                    TimeZoneInfo.ClearCachedData();
                    await services.GetRequiredService<EditionStore>().FollowZoneAsync(token).ConfigureAwait(false);
                    await services.GetRequiredService<EditionService>().RunDueAsync(ahead: false, token).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await AppStart.RunStepAsync(logger, "the recaps", async () =>
                {
                    await services.GetRequiredService<RecapStore>().RefreshShelfAsync().ConfigureAwait(false);
                    await services.GetRequiredService<RecapService>().RunDueAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
    }
}
