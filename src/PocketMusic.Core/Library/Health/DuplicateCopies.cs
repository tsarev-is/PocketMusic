using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Worker;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Looks for copies of one song in the library: what is sure is merged by itself and can be taken back, the rest is kept as an offer to the owner.
/// </summary>
public sealed class DuplicateCopies
{
    private readonly LibraryDbWriter _writer;
    private readonly DuplicateMerger _merger;
    private readonly IPlayingTracks _playing;
    private readonly HealthSignals _signals;
    private readonly ILogger<DuplicateCopies> _logger;
    private readonly IHeavyQueries _heavy;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private string? _looked;

    /// <summary>
    /// Creates the pass.
    /// </summary>
    /// <param name="writer">
    /// The library database writer.
    /// </param>
    /// <param name="merger">
    /// Merges the copies.
    /// </param>
    /// <param name="playing">
    /// What the player holds: such a copy waits.
    /// </param>
    /// <param name="signals">
    /// Tells who shows the offers.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="heavy">
    /// Compares the library, or <see langword="null"/> to do it here.
    /// </param>
    public DuplicateCopies(LibraryDbWriter writer, DuplicateMerger merger, IPlayingTracks playing, HealthSignals signals, ILogger<DuplicateCopies> logger, IHeavyQueries? heavy = null)
    {
        _writer = writer;
        _merger = merger;
        _playing = playing;
        _signals = signals;
        _logger = logger;
        _heavy = heavy ?? new LocalHeavyQueries(writer.Database, logger);
    }

    // What the last look depends on. The library is compared anew only when it changed: the comparison of the fingerprints takes seconds on a large one.
    private static string StampOf(SqliteConnection c) => c.Query(
        """
        SELECT count(*), coalesce(sum(t.id), 0), coalesce(sum(t.release_id), 0), coalesce(sum(length(t.title_norm) + coalesce(t.track_no, 0)), 0),
            (SELECT count(*) FROM file_analysis WHERE state = 'done'), (SELECT count(*) FROM health_dismissal), (SELECT count(*) FROM release WHERE hidden_at IS NULL)
        FROM track t WHERE t.state = 'active'
        """, r => string.Join(':', Enumerable.Range(0, r.FieldCount).Select(i => r.GetInt64(i)))).Single();

    /// <summary>
    /// Whether the library changed since the last look.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when there may be new copies.
    /// </returns>
    internal async Task<bool> IsDueAsync(CancellationToken token) => await _writer.Database.ReadAsync(StampOf, token).ConfigureAwait(false) != _looked;

    /// <summary>
    /// Looks at the library once.
    /// </summary>
    /// <param name="mayGoOn">
    /// Whether the work may still go on.
    /// </param>
    /// <param name="token">
    /// Gives up between two songs.
    /// </param>
    /// <returns>
    /// The number of copies that went to the trash.
    /// </returns>
    internal async Task<int> RunAsync(Func<bool> mayGoOn, CancellationToken token)
    {
        await _turn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var merged = 0;
            var complete = true;
            while (await IsDueAsync(token).ConfigureAwait(false))
            {
                var stamp = await _writer.Database.ReadAsync(StampOf, token).ConfigureAwait(false);
                var (groups, sure) = await Task.Run(() => _heavy.FindDuplicates(token), token).ConfigureAwait(false);
                var before = merged;
                var waiting = new HashSet<long>();
                foreach (var pair in sure)
                {
                    token.ThrowIfCancellationRequested();
                    if (!mayGoOn() || _playing.IsInUse(pair.Kept.TrackId) || _playing.IsInUse(pair.Dropped.TrackId))
                    {
                        complete = false;
                        waiting.Add(pair.Dropped.TrackId);
                        continue;
                    }

                    if ((await _merger.MergeAsync(pair).ConfigureAwait(false)).MergeId != 0)
                    {
                        _logger.LogInformation($"Track {pair.Dropped.TrackId} is a copy of track {pair.Kept.TrackId} and went to the trash.");
                        merged++;
                    }
                }

                if (merged > before)
                {
                    // A group of three copies has another pair now.
                    continue;
                }

                // What only waits for the player to let go of a song joins by itself a little later: nobody is asked about it.
                await OfferAsync([.. groups.Where(group => !group.Copies.Any(copy => waiting.Contains(copy.TrackId)))], token).ConfigureAwait(false);
                _looked = complete ? stamp : null;
                break;
            }

            return merged;
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task OfferAsync(IReadOnlyList<DuplicateGroup> groups, CancellationToken token)
    {
        var offers = groups.Where(g => g.IsQuestion).SelectMany(g => g.Copies.Select(copy => (Track: copy.TrackId, Group: g.Copies.Min(c => c.TrackId)))).OrderBy(o => o.Track).ToList();
        var changed = await _writer.ExecuteAsync(c =>
        {
            if (c.Query("SELECT track_id, group_id FROM duplicate_offer ORDER BY track_id", r => (r.GetInt64(0), r.GetInt64(1))).SequenceEqual(offers))
            {
                return false;
            }

            c.Execute("DELETE FROM duplicate_offer");
            foreach (var (track, group) in offers)
            {
                c.Execute("INSERT INTO duplicate_offer (track_id, group_id) SELECT id, @g FROM track WHERE id = @t", ("@t", track), ("@g", group));
            }

            return true;
        }, token).ConfigureAwait(false);
        if (changed)
        {
            _signals.Raise();
        }
    }
}
