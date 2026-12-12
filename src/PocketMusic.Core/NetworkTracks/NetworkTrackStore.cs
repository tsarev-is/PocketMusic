using System.Globalization;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Reads and marks the network tracks for the playback and the screens.
/// </summary>
/// <param name="writer">
/// The library.
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
public sealed class NetworkTrackStore(LibraryDbWriter writer, TimeProvider clock)
{
    /// <summary>
    /// How often a stream may break on one day before the radio leaves the track for the next one.
    /// </summary>
    internal const int FailuresPerDay = 2;

    /// <summary>
    /// Reads tracks by the numbers queues hold.
    /// </summary>
    /// <param name="trackIds">
    /// The numbers; library tracks among them are ignored.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The tracks that are known.
    /// </returns>
    public async Task<IReadOnlyList<NetworkTrack>> ReadAsync(IReadOnlyCollection<long> trackIds, CancellationToken cancellationToken = default)
    {
        if (!trackIds.Any(NetworkTrackIds.IsNetwork))
        {
            return [];
        }

        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => NetworkTrackTable.Read(c, trackIds), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds a track by its stable ID, with the format of the stream that was received last.
    /// </summary>
    internal async Task<(NetworkTrack Track, string? Format)?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => NetworkTrackTable.Find(c, id) is { } track
            ? ((NetworkTrack, string?)?)(track, c.Scalar<string?>("SELECT format_id FROM network_track WHERE id = @id", ("@id", id))) : null, cancellationToken).ConfigureAwait(false);
    }

    internal async Task SetFormatAsync(string id, string? format, CancellationToken cancellationToken = default)
    {
        await writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET format_id = @format WHERE id = @id AND format_id IS NOT @format", ("@id", id), ("@format", format)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes down that the stream of a track broke or could not be found.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// A task that completes with the failure written.
    /// </returns>
    public async Task FailedAsync(string id)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => c.Execute(
            "UPDATE network_track SET failures = CASE WHEN failed_day IS @day THEN failures + 1 ELSE 1 END, failed_day = @day WHERE id = @id",
            ("@id", id), ("@day", Day(clock.GetLocalNow())))).ConfigureAwait(false);
    }

    /// <summary>
    /// The day of the phone a failure counts for.
    /// </summary>
    internal static string Day(DateTimeOffset local) => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
