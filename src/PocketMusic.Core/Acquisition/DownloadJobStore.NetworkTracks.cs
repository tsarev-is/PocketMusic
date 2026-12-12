using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// Reads the downloads of tracks outside the collection.
    /// </summary>
    /// <param name="trackIds">
    /// The negative numbers of the tracks; library tracks among them are ignored.
    /// </param>
    /// <returns>
    /// The latest download of each track that has one.
    /// </returns>
    public async Task<IReadOnlyDictionary<long, DownloadJob>> OfNetworkTracksAsync(IReadOnlyCollection<long> trackIds)
    {
        if (!trackIds.Any(NetworkTrackIds.IsNetwork))
        {
            return new Dictionary<long, DownloadJob>();
        }

        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
        {
            var (list, parameters) = Sql.InList(trackIds.Where(NetworkTrackIds.IsNetwork).Select(id => -id).Distinct().ToArray());
            var found = c.Query(
                $"""
                SELECT -n.num, (SELECT max(j.id) FROM download_job j WHERE j.source = substr(n.id, 1, instr(n.id, ':') - 1) AND j.source_id = substr(n.id, instr(n.id, ':') + 1)
                    AND j.superseded = 0) FROM network_track n WHERE n.num IN {list}
                """, r => (Track: r.GetInt64(0), Job: r.GetInt64OrNull(1)), parameters);
            return (IReadOnlyDictionary<long, DownloadJob>)found.Select(row => (row.Track, Job: row.Job is { } id ? Load(c, id) : null)).Where(row => row.Job is not null)
                .ToDictionary(row => row.Track, row => row.Job!);
        }).ConfigureAwait(false);
    }
}
