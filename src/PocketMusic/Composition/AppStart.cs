using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
using PocketMusic.Core.Sources.Soulseek;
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
/// The steps of the start every head of the app shares.
/// </summary>
public static class AppStart
{
    /// <summary>
    /// Registers the pages of every section of the app.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    public static void RegisterPages(IServiceProvider services)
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
    /// Runs one step of the start: one that fails does not hold the others.
    /// </summary>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="step">
    /// The step in the words of the log.
    /// </param>
    /// <param name="run">
    /// The step itself.
    /// </param>
    /// <returns>
    /// A task that completes with the step.
    /// </returns>
    public static async Task RunStepAsync(ILogger logger, string step, Func<Task> run)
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

    /// <summary>
    /// Builds the search index once the database is migrated, and again after a restore.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <returns>
    /// A task that completes after the first check.
    /// </returns>
    public static async Task EnsureSearchIndexAsync(IServiceProvider services, ILogger logger)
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
    /// Goes on with the import a stopped process left.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <returns>
    /// A task that completes with the recovery.
    /// </returns>
    public static async Task RecoverImportAsync(IServiceProvider services, ILogger logger)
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

    /// <summary>
    /// Settles the listening journal a stopped process left and loads the favourites.
    /// </summary>
    /// <param name="services">
    /// The services of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <returns>
    /// A task that completes with the recovery.
    /// </returns>
    public static async Task RecoverJournalAsync(IServiceProvider services, ILogger logger)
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
