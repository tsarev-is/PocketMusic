using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Composition;

/// <summary>
/// The phases of the start every head of the app shares: before the window, the library, the downloads, the enrichment. A head puts its own steps
/// between them.
/// </summary>
public static class AppStart
{
    /// <summary>
    /// Brings back the settings, also those of a restore that was cut off.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public static void LoadSettings(IServiceProvider services, ILogger logger)
    {
        var settings = services.GetRequiredService<ISettingsStore>();
        try
        {
            if (!services.GetRequiredService<IStorageAccess>().AwaitingUpgradeGrant)
                services.GetRequiredService<RestoreSwitcher>().RecoverAtStartup();
            settings.Reload();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Settings could not be loaded at startup.");
        }
    }

    /// <summary>
    /// Makes ready what the first screen needs, once the settings and the player are there.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    public static void PrepareInterface(IServiceProvider services)
    {
        services.GetRequiredService<PlaybackSettingsBridge>();
        // A radio goes on also when the system started the process for its notification and no screen is open.
        services.GetRequiredService<PocketMusic.Core.Recommendations.Endless.EndlessQueue>().Start();
        RegisterPages(services);
        HeadingMarker.Install();
    }

    private static void RegisterPages(IServiceProvider services)
    {
        var pages = services.GetRequiredService<PageRegistry>();
        PocketMusic.Stats.StatisticsView.Register(pages,
            () => services.GetRequiredService<PocketMusic.Stats.StatisticsViewModel>());
        PocketMusic.Stats.RecapsView.Register(pages, services);
        PocketMusic.Stats.RecapView.Register(pages, services);
        PocketMusic.Editions.EditionPages.Register(pages, services);
        SettingsPages.Register(pages, services);
        PocketMusic.Upgrades.UpgradePages.Register(pages, services);
        PocketMusic.Health.HealthPages.Register(pages, services);
        services.GetRequiredService<PocketMusic.Health.BetterCopyFlow>();
        services.GetRequiredService<PocketMusic.Downloads.MobileDownloadPrompt>();
        services.GetRequiredService<PocketMusic.Sync.QueueArrivals>();
        PocketMusic.Imports.AccountTransferPages.Register(pages, services);
        PocketMusic.Imports.HistoryImportPages.Register(pages, services);
        PocketMusic.Search.NetworkPages.Register(pages, services);
        PocketMusic.Downloads.DownloadsPages.Register(pages,
            services.GetRequiredService<PocketMusic.Downloads.DownloadsViewModel>);
    }

    /// <summary>
    /// Opens the library: migrations, reconciliation, the first-run step, the scan and the purge of the trash. What does not need the scan goes on beside it.
    /// </summary>
    /// <param name="steps">
    /// Runs the steps.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="watcher">
    /// Begins to watch the folders of the collection, which follows its status.
    /// </param>
    /// <param name="language">
    /// Gives the language of the interface, or <c>null</c> for the default one.
    /// </param>
    /// <param name="downloads">
    /// The downloads, which wait for the database by themselves.
    /// </param>
    /// <returns>
    /// A task that completes after the first pass.
    /// </returns>
    public static async Task OpenLibraryAsync(StartSteps steps, IServiceProvider services, Action watcher, Func<string?> language, Func<Task> downloads)
    {
        await steps.RunAsync("clearing the previous export copies", () => services.GetRequiredService<HistoryExportCache>().ClearPreviousCopies()).ConfigureAwait(false);
        await steps.RunAsync("the watcher of the collection", watcher).ConfigureAwait(false);

        // These wait only for the database, not for the scan, which can take minutes. Nobody waits for them: without a database (a failed migration)
        // they never end, and the start must go on to its own screens. What another process left of an import is told apart from the files this one
        // is receiving, so files shared during the start are safe.
        steps.Beside("the recovery of the import", async () =>
        {
            await services.GetRequiredService<ImportService>().ResumeAsync().ConfigureAwait(false);
            await services.GetRequiredService<ImportProgressService>().RefreshAsync().ConfigureAwait(false);
        });
        steps.Beside("the recovery of the listening journal", async () =>
        {
            await services.GetRequiredService<ListeningJournal>().RecoverAsync().ConfigureAwait(false);
            await services.GetRequiredService<IFavoritesService>().EnsureLoadedAsync().ConfigureAwait(false);
        });
        steps.Beside("the downloads", downloads);
        steps.Beside("the search index", () => EnsureSearchIndexAsync(steps, services));
        steps.Beside("the names in the language of the interface", () => RefreshLocalizedNamesAsync(services, language, steps.Logger));
        await steps.RunAsync("the library", () => services.GetRequiredService<LibraryStartup>().StartAsync(steps.Token)).ConfigureAwait(false);
        steps.Beside("the recovery of transfers", () => services.GetRequiredService<AccountTransferService>().RecoverAsync(steps.Token));

        // Lyrics are read from the tags at a low priority, and again on every library change.
        steps.Beside("the lyrics", () => services.GetRequiredService<LyricsIndexer>().RunAsync());
    }

    /// <summary>
    /// Renames what the app named itself to the interface language once the database is migrated.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="interfaceLanguage">
    /// Gives the language applied, or <c>null</c> for the default one. It is asked once the database is ready: the owner may have changed
    /// it during the migration.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <returns>
    /// A task that completes after the rename.
    /// </returns>
    public static async Task RefreshLocalizedNamesAsync(IServiceProvider services, Func<string?> interfaceLanguage, ILogger logger)
    {
        try
        {
            var writer = services.GetRequiredService<LibraryDbWriter>();
            await writer.Ready.ConfigureAwait(false);
            var language = PocketMusic.Core.Text.UiLanguage.Culture(interfaceLanguage() ?? PocketMusic.Core.Text.UiLanguage.English);
            var renamed = await writer.ExecuteAsync(connection => LocalizedNames.Refresh(connection, language)).ConfigureAwait(false);
            if (renamed > 0)
                logger.LogInformation("Renamed {Count} generated names to the interface language.", renamed);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Generated names could not be renamed to the interface language.");
        }
    }

    private static async Task EnsureSearchIndexAsync(StartSteps steps, IServiceProvider services)
    {
        await services.GetRequiredService<LibraryDbWriter>().Ready.WaitAsync(steps.Token).ConfigureAwait(false);
        var index = services.GetRequiredService<PocketMusic.Core.Search.Index.SearchIndexMaintainer>();

        // After a restore the database is another file: its index is built again once the collection is ready. This is followed before the first
        // check, which may fail or take long.
        var status = services.GetRequiredService<ICollectionStatus>();
        status.StatusChanged += (_, _) =>
        {
            if (status.Status == CollectionStatus.Ready)
                steps.Beside("the search index", () => index.EnsureAsync());
        };
        await index.EnsureAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the library is settled, so that the downloads may publish into it.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="token">
    /// Ends the wait.
    /// </param>
    /// <returns>
    /// A task that completes when the downloads may start.
    /// </returns>
    public static async Task WaitForDownloadStartupAsync(IServiceProvider services, CancellationToken token)
    {
        var status = await BackupJobPolicy.WaitForOutcomeAsync(services.GetRequiredService<ICollectionStatus>(), TimeSpan.FromMinutes(2), token)
            .ConfigureAwait(false);
        if (status == CollectionStatus.Ready)
            await services.GetRequiredService<Reconciler>().Completion.WaitAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reconciles the downloads a stopped process left, once the database is ready.
    /// </summary>
    /// <param name="steps">
    /// Runs the steps.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <returns>
    /// A task that completes when the queue agrees with the files.
    /// </returns>
    public static async Task CheckDownloadsAsync(StartSteps steps, IServiceProvider services)
    {
        if (HostFeatures.Current.PlaysNetworkTracks)
        {
            // A ♥ on a track outside the collection downloads it, and the limit of the cache follows its setting, from the start of the app.
            await steps.RunAsync("the keeper of network tracks", () => services.GetRequiredService<NetworkTrackKeeper>()).ConfigureAwait(false);
            await steps.RunAsync("the limit of the network cache", () => services.GetRequiredService<NetworkCacheLimit>()).ConfigureAwait(false);
        }

        // One that fails is made again by the next look at the downloads.
        await steps.RunAsync("the check of the downloads", () => services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync()).ConfigureAwait(false);
        await steps.RunAsync("the account of Soulseek", () => services.GetRequiredService<SoulseekSession>().Ready.WaitAsync(steps.Token)).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets the queue run: a returned network, a granted access or a freed volume lets waiting downloads go on without a touch.
    /// </summary>
    /// <param name="steps">
    /// Runs the steps.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <returns>
    /// A task that completes after the first look at the waiting downloads.
    /// </returns>
    public static async Task FollowDownloadsAsync(StartSteps steps, IServiceProvider services)
    {
        const string Waiting = "the waiting downloads";
        void Recheck(object? sender, EventArgs e) => steps.Beside(Waiting, RecheckAsync);
        Task RecheckAsync() => services.GetRequiredService<DownloadCoordinator>().RecheckAsync();

        await steps.RunAsync("the return of the network", () => services.GetRequiredService<INetworkStatus>().Changed += Recheck).ConfigureAwait(false);
        await steps.RunAsync("the return of the storage", () => services.GetRequiredService<IStorageAccess>().Changed += Recheck).ConfigureAwait(false);
        await steps.RunAsync(Waiting, RecheckAsync).ConfigureAwait(false);
        await steps.RunAsync("the wishes the collection has", () => services.GetRequiredService<WishlistOwnership>().Start()).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets the paired devices meet this one.
    /// </summary>
    /// <param name="steps">
    /// Runs the steps.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="isComputer">
    /// Whether this device is the one that listens.
    /// </param>
    /// <returns>
    /// A task that completes when they may come.
    /// </returns>
    public static async Task MeetDevicesAsync(StartSteps steps, IServiceProvider services, bool isComputer)
    {
        await steps.RunAsync("the remote control", () => services.GetRequiredService<RemoteHost>().Start()).ConfigureAwait(false);
        // It listens before anybody can come: a device that connects at once tells only once that it plays.
        steps.Beside("the music of the paired devices", () => services.GetRequiredService<RemoteFollow>().RunAsync(steps.Token));
        steps.Beside("the paired devices", () => Task.Run(() => services.GetRequiredService<DeviceLink>().RunAsync(isComputer, steps.Token)));
    }

    /// <summary>
    /// Settles what an earlier run left half done in the collection once the scan has ended, and lets its order be kept from now on.
    /// </summary>
    /// <param name="steps">
    /// Runs the steps.
    /// </param>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <returns>
    /// A task that completes when nothing is left half done.
    /// </returns>
    public static async Task StartEnrichmentAsync(StartSteps steps, IServiceProvider services)
    {
        // Imported tracks wait for MusicBrainz; the coordinator also settles the tag writes a killed process left.
        await steps.RunAsync("the enrichment", () => services.GetRequiredService<EnrichmentCoordinator>().StartAsync(steps.Token)).ConfigureAwait(false);
        // A batch of the health report («Найти обложки», «Найти тексты») goes on from where the unloaded process left it.
        await steps.RunAsync("the batch of the health report", () => services.GetRequiredService<HealthBatch>().Resume()).ConfigureAwait(false);
        // «Распознать» asked before the unload: the tracks whose AcoustID answered go on to the search by tags.
        await steps.RunAsync("the recognition asked before", () => services.GetRequiredService<HealthFixes>().FollowUpAsync()).ConfigureAwait(false);
        // «Отменить» of a file in the trash of the report that failed or was cut off: the file goes back to its place.
        await steps.RunAsync("the return of files from the trash", () => services.GetRequiredService<HealthFixes>().RecoverAsync()).ConfigureAwait(false);
        // «Исправить теги» killed in the middle: the file is indexed with its new tags, or left as it was, and the copies go.
        await steps.RunAsync("the recovery of the tags", () => services.GetRequiredService<LegacyTagsFix>().RecoverAsync(steps.Token)).ConfigureAwait(false);
        // The tidy pass follows the library, the answers of AcoustID and its switch.
        await steps.RunAsync("the tidy pass", () => services.GetRequiredService<TidyCoordinator>().Start()).ConfigureAwait(false);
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
    public static async Task CatchUpBackupAsync(IServiceProvider services, ILogger logger)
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
}
