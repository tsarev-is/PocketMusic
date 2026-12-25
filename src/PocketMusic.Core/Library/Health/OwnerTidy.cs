using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The order in the collection the owner asks for by hand: the names from the first file, then the albums.
/// </summary>
internal static class OwnerTidy
{
    /// <summary>
    /// Runs both passes. The albums are gathered by the names: they follow only a pass that has come to its end.
    /// </summary>
    /// <param name="batches">
    /// Runs the works.
    /// </param>
    /// <param name="names">
    /// The pass over the names.
    /// </param>
    /// <param name="albums">
    /// The pass that gathers albums.
    /// </param>
    /// <param name="calm">
    /// Tells whether the passes may work at this moment.
    /// </param>
    /// <param name="switches">
    /// The switch of the passes.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// <see cref="BackgroundResult.Later"/> while either pass has something left.
    /// </returns>
    internal static async Task<BackgroundResult> RunAsync(MaintenanceBatches batches, IMaintenanceWork names, IMaintenanceWork albums, BackgroundCalm calm,
        BackgroundSwitches switches, CancellationToken token)
    {
        batches.ResetCursor(names.Name);

        // The passes step over what they may not do at the moment and call it their end. This run stops at the first such file instead, also when
        // the Wi-Fi comes back at once.
        using var moment = calm.Begin(token);
        using var run = ScheduledRun.Begin(() => moment.Holds && switches.Tidy);
        return await IsDoneAsync(names).ConfigureAwait(false) && await IsDoneAsync(albums).ConfigureAwait(false) ? BackgroundResult.Done : BackgroundResult.Later;

        async Task<bool> IsDoneAsync(IMaintenanceWork work) =>
            await batches.RunAsync(work, token).ConfigureAwait(false) == MaintenanceOutcome.Done && ScheduledRun.MayGoOn;
    }
}
