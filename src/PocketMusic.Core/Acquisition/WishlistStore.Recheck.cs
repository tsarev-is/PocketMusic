using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition;

public sealed partial class WishlistStore
{
    private const string BetterMode = "better";

    private static string ModeName(WishlistMode mode) => mode == WishlistMode.Better ? BetterMode : "any";

    /// <summary>
    /// Chooses which copies the nightly recheck downloads for a track. A copy below the target that «Копия лучше» kept back is sure: with
    /// «Любая копия» the next pass takes it.
    /// </summary>
    /// <param name="id">
    /// The item.
    /// </param>
    /// <param name="mode">
    /// The mode.
    /// </param>
    /// <returns>
    /// A task that completes when the mode is saved.
    /// </returns>
    public async Task SetModeAsync(long id, WishlistMode mode)
    {
        await writer.Ready.ConfigureAwait(false);
        if (await writer.ExecuteAsync(c =>
        {
            var changed = c.Execute("UPDATE external_item SET recheck_mode=@mode WHERE id=@id AND kind='recording' AND recheck_mode<>@mode",
                ("@id", id), ("@mode", ModeName(mode)));
            // A copy taken for «Любая копия» says nothing about the target: it is not downloaded for «Копия лучше», and the next check, or a
            // search of the owner, finds the copy again.
            if (changed > 0 && mode == WishlistMode.Better)
                c.Execute("""
                    UPDATE external_item SET search_state='New', copy_count=0 WHERE id=@id AND search_state='Found' AND recheck_at>=coalesce(last_searched_at,0)
                    """, ("@id", id));
            if (changed > 0 && mode == WishlistMode.Any)
                c.Execute("""
                    UPDATE external_item SET search_state='Found', copy_count=1, found_below_target=NULL, active_download_id=NULL
                    WHERE id=@id AND search_state='BelowTarget'
                    """, ("@id", id));
            return changed;
        }).ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }

    /// <summary>
    /// «Ни один не подходит»: these copies are not offered for the item again, and the item waits for other ones.
    /// </summary>
    /// <param name="id">
    /// The item.
    /// </param>
    /// <param name="copies">
    /// The source and the ID of each copy.
    /// </param>
    /// <returns>
    /// A task that completes when they are remembered.
    /// </returns>
    public async Task RejectAsync(long id, IReadOnlyCollection<(string Source, string SourceId)> copies)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c =>
        {
            if (c.Execute("UPDATE external_item SET search_state='NoSource', copy_count=0 WHERE id=@id", ("@id", id)) == 0)
                return;
            foreach (var (source, sourceId) in copies)
                c.Execute("INSERT OR IGNORE INTO wishlist_rejection (item_id, source, source_id) VALUES (@id, @source, @sid)",
                    ("@id", id), ("@source", source), ("@sid", sourceId));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    internal async Task<IReadOnlySet<(string Source, string SourceId)>> RejectedAsync(long id) =>
        (await writer.Database.ReadAsync(c => c.Query("SELECT source, source_id FROM wishlist_rejection WHERE item_id=@id",
            r => (r.GetString(0), r.GetString(1)), ("@id", id))).ConfigureAwait(false)).ToHashSet();

    /// <summary>
    /// The next item of a nightly pass: first the finds an earlier night had no room for, then the items whose term came, the never searched
    /// ones first, then by the last search and the order of «Желаемое». What the owner listens to or likes is not read.
    /// </summary>
    /// <param name="due">
    /// An item searched later than this has not come to its term.
    /// </param>
    /// <param name="night">
    /// The start of the night: an item whose source did not answer an earlier night is tried again.
    /// </param>
    /// <param name="passed">
    /// The items this pass has dealt with.
    /// </param>
    /// <param name="found">
    /// Whether the finds that wait for room are asked for.
    /// </param>
    /// <returns>
    /// The item, or <see langword="null"/>.
    /// </returns>
    internal async Task<WishlistItem?> NextForRecheckAsync(DateTimeOffset due, DateTimeOffset night, IReadOnlyCollection<long> passed, bool found)
    {
        await writer.Ready.ConfigureAwait(false);
        var filter = found
            ? "AND search_state='Found' AND active_download_id IS NULL AND recheck_at IS NOT NULL AND recheck_at>=coalesce(last_searched_at,0) AND recheck_at<@night"
            : """
              AND (max(coalesce(last_searched_at,0), coalesce(recheck_at,0))<=@due
                  OR recheck_failures BETWEEN 1 AND 2 AND recheck_at<@night AND recheck_at>=coalesce(last_searched_at,0))
              """;
        return await writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT {Columns} FROM external_item WHERE status='wishlist' AND id NOT IN (SELECT value FROM json_each(@passed))
                AND NOT EXISTS (SELECT 1 FROM download_job j WHERE j.id=active_download_id AND j.state NOT IN ('imported','failed','cancelled'))
                {filter}
            ORDER BY max(coalesce(last_searched_at,0), coalesce(recheck_at,0)), created_at, id LIMIT 1
            """, Read, ("@passed", "[" + string.Join(',', passed) + "]"), ("@due", due.ToUnixTimeMilliseconds()), ("@night", night.ToUnixTimeMilliseconds()))
            .SingleOrDefault()).ConfigureAwait(false);
    }

    // The wish as the pass read it. A search, a download, another edition or another mode since then makes what the pass decided stale.
    private const string Unchanged = """
        id=@id AND status='wishlist' AND source=@source AND source_id=@sid AND recheck_mode=@mode AND last_searched_at IS @last
        AND active_download_id IS @active AND recheck_at IS @recheck
        """;

    private static (string, object?)[] Same(WishlistItem item) =>
    [
        ("@id", item.Id), ("@source", item.Source), ("@sid", item.SourceId), ("@mode", ModeName(item.Mode)),
        ("@last", item.LastSearchedAt?.ToUnixTimeMilliseconds()), ("@active", item.ActiveDownloadId),
        ("@recheck", item.RecheckedAt?.ToUnixTimeMilliseconds()),
    ];

    internal static bool IsUnchanged(SqliteConnection c, WishlistItem item) =>
        c.Scalar<long>($"SELECT count(*) FROM external_item WHERE {Unchanged}", Same(item)) != 0;

    /// <summary>
    /// Whether the owner did nothing with the wish since it was read.
    /// </summary>
    internal Task<bool> IsUnchangedAsync(WishlistItem item) => writer.Database.ReadAsync(c => IsUnchanged(c, item));

    /// <summary>
    /// Saves what a nightly check found, unless the owner did something with the wish meanwhile.
    /// </summary>
    /// <param name="item">
    /// The wish as it was read before the check.
    /// </param>
    /// <param name="state">
    /// The outcome.
    /// </param>
    /// <param name="count">
    /// The copies found.
    /// </param>
    /// <param name="below">
    /// The quality of the copy below the target.
    /// </param>
    /// <param name="night">
    /// The day of the night, for the count of the nights without an answer.
    /// </param>
    /// <param name="also">
    /// Runs in the same transaction: the kept copies and the counters.
    /// </param>
    /// <returns>
    /// The wish as it is now, or <see langword="null"/> when the outcome is stale and nothing was written.
    /// </returns>
    internal async Task<WishlistItem?> SaveRecheckAsync(WishlistItem item, WishlistSearchState state, int count, string? below, string night,
        Action<SqliteConnection> also)
    {
        var saved = await writer.ExecuteAsync(c =>
        {
            if (c.Execute(
                $"""
                UPDATE external_item SET recheck_at=@time, search_state=@state, copy_count=@count, found_below_target=@below, active_download_id=NULL
                WHERE {Unchanged}
                """, [.. Same(item), ("@time", time.GetUtcNow().ToUnixTimeMilliseconds()), ("@state", state.ToString()), ("@count", count), ("@below", below)]) == 0)
                return false;
            if (state == WishlistSearchState.Unavailable)
                CountFailure(c, item.Id, night);
            else
                c.Execute("UPDATE external_item SET recheck_failures=0, recheck_failed_on=NULL WHERE id=@id", ("@id", item.Id));
            also(c);
            return true;
        }).ConfigureAwait(false);
        if (!saved)
            return null;
        Changed?.Invoke();
        return await GetAsync(item.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets a find that can not be used any more: the wish is checked again.
    /// </summary>
    internal async Task ForgetFindAsync(WishlistItem item)
    {
        if (await writer.ExecuteAsync(c => c.Execute(
            $"UPDATE external_item SET search_state='New', copy_count=0, recheck_at=NULL, active_download_id=NULL WHERE {Unchanged}", Same(item)))
            .ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }

    /// <summary>
    /// Counts a night in which the download of the find failed, each night once.
    /// </summary>
    /// <returns>
    /// The nights in a row.
    /// </returns>
    internal Task<int> CountFailureAsync(long id, string night) => writer.ExecuteAsync(c => CountFailure(c, id, night));

    private static int CountFailure(SqliteConnection c, long id, string night)
    {
        c.Execute("UPDATE external_item SET recheck_failures=recheck_failures+1, recheck_failed_on=@night WHERE id=@id AND recheck_failed_on IS NOT @night",
            ("@id", id), ("@night", night));
        return c.Scalar<int?>("SELECT recheck_failures FROM external_item WHERE id=@id", ("@id", id)) ?? int.MaxValue;
    }

    /// <summary>
    /// The item a download was queued for, while it is still in the list.
    /// </summary>
    internal Task<WishlistItem?> OfDownloadAsync(long job) => writer.Database.ReadAsync(c =>
        c.Query($"SELECT {Columns} FROM external_item WHERE active_download_id=@job LIMIT 1", Read, ("@job", job)).SingleOrDefault());

    /// <summary>
    /// What the collection has of a track: its file, the quality and whether other work holds it.
    /// </summary>
    internal Task<UpgradeTrack?> TrackAsync(long track, QualityGoal goal = QualityGoal.Standard) => writer.Database.ReadAsync(c => UpgradeTrack.Read(c, track, goal));

    /// <summary>
    /// Tells whether the upgrades or the marks for Soulseek already look for a better copy of a track.
    /// </summary>
    internal Task<bool> IsUpgradedElsewhereAsync(long track) => writer.Database.ReadAsync(c => c.Scalar<long>(
        """
        SELECT EXISTS (SELECT 1 FROM upgrade_pilot_track WHERE track_id=@t AND state='pending') OR EXISTS (SELECT 1 FROM upgrade_mark WHERE track_id=@t)
        """, ("@t", track)) != 0);
}
