using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;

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
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// <see cref="BackgroundResult.Later"/> while either pass has something left.
    /// </returns>
    internal static async Task<BackgroundResult> RunAsync(MaintenanceBatches batches, IMaintenanceWork names, IMaintenanceWork albums, CancellationToken token)
    {
        batches.ResetCursor(names.Name);
        return await batches.RunAsync(names, token).ConfigureAwait(false) == MaintenanceOutcome.Done
            && await batches.RunAsync(albums, token).ConfigureAwait(false) == MaintenanceOutcome.Done ? BackgroundResult.Done : BackgroundResult.Later;
    }
}
