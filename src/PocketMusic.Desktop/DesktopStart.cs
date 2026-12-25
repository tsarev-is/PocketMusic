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
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Lyrics;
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
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Core.Updates;
using PocketMusic.Core.Upgrades;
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
    /// <param name="steps">
    /// Runs the steps, until the app is closed.
    /// </param>
    /// <returns>
    /// A task that completes after the first pass.
    /// </returns>
    public static async Task RunAsync(IServiceProvider services, Func<string?> language, StartSteps steps)
    {
        var (logger, token) = (steps.Logger, steps.Token);
        await steps.RunAsync("clearing the previous export copies", () => services.GetRequiredService<HistoryExportCache>().ClearPreviousCopies()).ConfigureAwait(false);
        await steps.RunAsync("the folder watcher", () => services.GetRequiredService<FolderWatcher>()).ConfigureAwait(false);
        steps.Beside("the recovery of the import", () => AppStart.RecoverImportAsync(services, logger));
        steps.Beside("the recovery of the journal", () => AppStart.RecoverJournalAsync(services, logger));
        if (HostFeatures.Current.PlaysNetworkTracks)
        {
            // A ♥ on a track outside the collection downloads it, and the limit of the cache follows its setting.
            await steps.RunAsync("the keeper of network tracks", () => services.GetRequiredService<NetworkTrackKeeper>()).ConfigureAwait(false);
            await steps.RunAsync("the limit of the network cache", () => services.GetRequiredService<NetworkCacheLimit>()).ConfigureAwait(false);
            steps.Beside("the stock of network tracks", () => StockAsync(services, steps));
        }

        steps.Beside("the downloads", () => StartDownloadsAsync(services, steps));
        steps.Beside("the search index", () => AppStart.EnsureSearchIndexAsync(services, logger));
        steps.Beside("the names in the language of the interface", () => AppStart.RefreshLocalizedNamesAsync(services, language, logger));
        await steps.RunAsync("the saved sign-ins", () => TellOfSecrets(services)).ConfigureAwait(false);
        await steps.RunAsync("the library", () => services.GetRequiredService<LibraryStartup>().StartAsync(token)).ConfigureAwait(false);
        steps.Beside("the recovery of transfers", () => services.GetRequiredService<AccountTransferService>().RecoverAsync(token));
        steps.Beside("the lyrics", () => services.GetRequiredService<LyricsIndexer>().RunAsync());
        await steps.RunAsync("the remote control of the phones", () => services.GetRequiredService<Core.Sync.RemoteHost>().Start()).ConfigureAwait(false);
        steps.Beside("the music of the paired phones", () => services.GetRequiredService<Core.Sync.RemoteFollow>().RunAsync(token));
        steps.Beside("the paired phones", () => services.GetRequiredService<Core.Sync.DeviceLink>().RunAsync(isComputer: true, token));
        steps.Beside("the mixes", () => MixesAsync(services, steps));
        steps.Beside("the order in the collection", () => MaintainAsync(services, steps));
        if (services.GetService<AppUpdater>() is { } updater)
            steps.Beside("the updates of the app", () => UpdatesAsync(updater, steps));
        await steps.RunAsync("the catch-up backup", () => AppStart.CatchUpBackupAsync(services, logger)).ConfigureAwait(false);
    }

    // The app goes on without them, and they come back by themselves: the owner only must not take it for a lost sign-in.
    private static void TellOfSecrets(IServiceProvider services)
    {
        if (services.GetRequiredService<ISecretStore>().IsUnavailable)
            Dispatcher.UIThread.Post(() => services.GetRequiredService<SnackbarQueue>().Show(new(Strings.Settings_SecretsUnavailable)));
    }

    // A look at every start, and one a day while the app stays in the tray. The new version is only downloaded: the owner installs it.
    private static async Task UpdatesAsync(AppUpdater updater, StartSteps steps)
    {
        await steps.RunAsync("the check for a new version", updater.CheckAtOpeningAsync).ConfigureAwait(false);
        for (var wait = FirstUpdate; ; wait = UpdatesEvery)
        {
            await Task.Delay(wait, steps.Token).ConfigureAwait(false);
            await steps.RunAsync("the new version of the app", () => updater.RunAutomaticallyAsync(steps.Token)).ConfigureAwait(false);
        }
    }

    private static async Task StartDownloadsAsync(IServiceProvider services, StartSteps steps)
    {
        await services.GetRequiredService<LibraryDbWriter>().Ready.WaitAsync(steps.Token).ConfigureAwait(false);
        await steps.RunAsync("the check of the downloads", () => services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync()).ConfigureAwait(false);
        await steps.RunAsync("the account of Soulseek", () => services.GetRequiredService<SoulseekSession>().Ready.WaitAsync(steps.Token)).ConfigureAwait(false);
        services.GetRequiredService<INetworkStatus>().Changed += (_, _) => Recheck();
        services.GetRequiredService<IStorageAccess>().Changed += (_, _) => Recheck();
        await steps.RunAsync("the waiting downloads", RecheckAsync).ConfigureAwait(false);
        await steps.RunAsync("the wishes the collection has", () => services.GetRequiredService<WishlistOwnership>().Start()).ConfigureAwait(false);

        void Recheck() => steps.Beside("the waiting downloads", RecheckAsync);
        Task RecheckAsync() => services.GetRequiredService<DownloadCoordinator>().RecheckAsync();
    }

    // The order in the collection. What an earlier run left half done is settled first.
    private static async Task MaintainAsync(IServiceProvider services, StartSteps steps)
    {
        await steps.RunAsync("the end of the scan", () => services.GetRequiredService<Reconciler>().Completion.WaitAsync(steps.Token)).ConfigureAwait(false);
        await AppStart.StartEnrichmentAsync(steps, services).ConfigureAwait(false);
        await steps.RunAsync("the marks for Soulseek", () => services.GetRequiredService<SoulseekMarks>().Start()).ConfigureAwait(false);
        await steps.RunAsync("the maintenance", () => services.GetRequiredService<DesktopMaintenance>().RunAsync(steps.Token)).ConfigureAwait(false);
    }

    // New tracks for the mixes and the radio, received ahead, while the network costs nothing. A desktop has no jobs of the system: the work goes
    // on beside the app.
    private static async Task StockAsync(IServiceProvider services, StartSteps steps)
    {
        var calm = services.GetRequiredService<BackgroundCalm>();
        for (var wait = FirstStock; ; )
        {
            await Task.Delay(wait, steps.Token).ConfigureAwait(false);
            wait = LookForCalm;
            if (!MayLookForNew(services) || !calm.IsCalm || services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                continue;
            await steps.RunAsync("the stock of network tracks", async () => wait = await FillStockAsync(services, steps.Token).ConfigureAwait(false)).ConfigureAwait(false);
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
    private static async Task MixesAsync(IServiceProvider services, StartSteps steps)
    {
        using var timer = new PeriodicTimer(MixesEvery);
        await Task.Delay(TimeSpan.FromSeconds(3), steps.Token).ConfigureAwait(false);
        do
        {
            if (services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                continue;
            await steps.RunAsync("the mixes", async () =>
            {
                TimeZoneInfo.ClearCachedData();
                await services.GetRequiredService<EditionStore>().FollowZoneAsync(steps.Token).ConfigureAwait(false);
                await services.GetRequiredService<EditionService>().RunDueAsync(ahead: false, steps.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            await steps.RunAsync("the recaps", async () =>
            {
                await services.GetRequiredService<RecapStore>().RefreshShelfAsync().ConfigureAwait(false);
                await services.GetRequiredService<RecapService>().RunDueAsync(steps.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(steps.Token).ConfigureAwait(false));
    }
}
