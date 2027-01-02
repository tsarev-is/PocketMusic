using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Core.Updates;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;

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
    private static readonly TimeSpan FirstGraph = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan GraphEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan GraphAgain = TimeSpan.FromMinutes(10);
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
        AppStart.LoadSettings(services, logger);
        services.GetRequiredService<PlayerInUse>().Attach(services.GetRequiredService<DesktopPlaybackService>());
        AppStart.PrepareInterface(services);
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
        if (HostFeatures.Current.PlaysNetworkTracks)
            steps.Beside("the stock of network tracks", () => StockAsync(services, steps));
        steps.Beside("the saved sign-ins", () => Task.Run(() => TellOfSecrets(services)));
        await AppStart.OpenLibraryAsync(steps, services, () => services.GetRequiredService<FolderWatcher>(), language, () => StartDownloadsAsync(services, steps))
            .ConfigureAwait(false);
        await AppStart.MeetDevicesAsync(steps, services, isComputer: true).ConfigureAwait(false);
        steps.Beside("the mixes", () => MixesAsync(services, steps));
        steps.Beside("the similar artists", () => GraphAsync(services, steps));
        steps.Beside("the order in the collection", () => MaintainAsync(services, steps));
        if (services.GetService<AppUpdater>() is { } updater)
            steps.Beside("the updates of the app", () => UpdatesAsync(updater, steps));
        await steps.RunAsync("the catch-up backup", () => AppStart.CatchUpBackupAsync(services, steps.Logger)).ConfigureAwait(false);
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
        await AppStart.CheckDownloadsAsync(steps, services).ConfigureAwait(false);
        await AppStart.FollowDownloadsAsync(steps, services).ConfigureAwait(false);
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
        var external = services.GetRequiredService<ExternalServices>();
        for (var wait = FirstStock; ; )
        {
            await Task.Delay(wait, steps.Token).ConfigureAwait(false);
            wait = LookForCalm;
            if (!StockConsent.IsGiven(external) || !calm.IsCalm || services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                continue;
            // It takes no turn at the network: nothing counts the traffic here, and the order in the collection would wait for a whole portion of tracks.
            await steps.RunAsync("the stock of network tracks", async () => wait = await StockConsent.RunAsync(external,
                stop => services.GetRequiredService<NetworkStock>().RunAsync(stop), steps.Token).ConfigureAwait(false) ?? LookForCalm).ConfigureAwait(false);
        }
    }

    // Who is similar to the artists of the library: without it the mixes made here get no new music. Only what is missing or old is asked for, so
    // another look on the same day asks nothing again and goes on where a busy service stopped the last one.
    private static async Task GraphAsync(IServiceProvider services, StartSteps steps)
    {
        for (var wait = FirstGraph; ; )
        {
            await Task.Delay(wait, steps.Token).ConfigureAwait(false);
            wait = GraphAgain;
            if (services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
                continue;
            await steps.RunAsync("the similar artists", async () =>
                wait = await services.GetRequiredService<ArtistGraphRefresh>().RunAsync(steps.Token).ConfigureAwait(false) == GraphRefreshOutcome.Done ? GraphEvery : GraphAgain).ConfigureAwait(false);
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
