using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// Why a pass ended.
/// </summary>
public enum RecheckStop
{
    /// <summary>
    /// Every item whose term came is checked, or the night had its 50 checks.
    /// </summary>
    Done,

    /// <summary>
    /// The limit of the day is spent.
    /// </summary>
    Limit,

    /// <summary>
    /// Music played.
    /// </summary>
    Music,

    /// <summary>
    /// There was no network without a tariff.
    /// </summary>
    Network,

    /// <summary>
    /// The phone left the charger, and the battery did not allow the work.
    /// </summary>
    Charging,

    /// <summary>
    /// It was 06:00.
    /// </summary>
    Window,

    /// <summary>
    /// The owner switched the recheck off.
    /// </summary>
    Consent,

    /// <summary>
    /// No source can be asked: each is switched off or asked to wait.
    /// </summary>
    Sources,

    /// <summary>
    /// The phone: the system ended the work, the phone was warm, or the folder could not be written.
    /// </summary>
    System,
}

/// <summary>
/// The outcome of a pass; it never leaves the phone.
/// </summary>
/// <param name="Id">
/// The row.
/// </param>
/// <param name="RunId">
/// The entry of the outbound journal.
/// </param>
/// <param name="StartedAt">
/// When it began.
/// </param>
/// <param name="FinishedAt">
/// When it ended last; <see langword="null"/> while it runs or when its process died.
/// </param>
/// <param name="Checked">
/// The items checked.
/// </param>
/// <param name="Queued">
/// The downloads started.
/// </param>
/// <param name="Choice">
/// The items that wait for the owner's choice.
/// </param>
/// <param name="BelowTarget">
/// The items with a copy below the target.
/// </param>
/// <param name="Bytes">
/// The traffic.
/// </param>
/// <param name="Stop">
/// Why it ended.
/// </param>
public sealed record RecheckRun(long Id, Guid RunId, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int Checked, int Queued, int Choice,
    int BelowTarget, long Bytes, RecheckStop? Stop);

/// <summary>
/// The last 30 passes. A pass that was stopped and goes on the same night stays one pass.
/// </summary>
public sealed class RecheckRuns(LibraryDbWriter writer, RecheckNight night, TimeProvider time)
{
    internal const int Kept = 30;
    private const string Columns = "id, run_id, started_at, finished_at, checked, queued, choice, below_target, bytes, stop_reason";

    /// <summary>
    /// Reads the last pass.
    /// </summary>
    /// <returns>
    /// The pass, or <see langword="null"/> before the first one.
    /// </returns>
    public async Task<RecheckRun?> LastAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(Last).ConfigureAwait(false);
    }

    /// <summary>
    /// Begins the pass of this night, or goes on with it.
    /// </summary>
    internal Task<RecheckRun> OpenAsync()
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var start = night.Start.ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            // What a process that died left open is closed at its beginning: nothing is known of its end.
            c.Execute("UPDATE wishlist_recheck_run SET finished_at=started_at, stop_reason='system' WHERE finished_at IS NULL AND started_at<@start", ("@start", start));
            if (Last(c) is { } run && run.StartedAt.ToUnixTimeMilliseconds() >= start)
            {
                c.Execute("UPDATE wishlist_recheck_run SET finished_at=NULL, stop_reason=NULL WHERE id=@id", ("@id", run.Id));
                return run with { FinishedAt = null, Stop = null };
            }

            c.Execute("INSERT INTO wishlist_recheck_run (run_id, started_at) VALUES (@run, @now)", ("@run", Guid.NewGuid().ToString("D")), ("@now", now));
            c.Execute($"DELETE FROM wishlist_recheck_run WHERE id NOT IN (SELECT id FROM wishlist_recheck_run ORDER BY id DESC LIMIT {Kept})");
            return Last(c)!;
        });
    }

    internal Task CloseAsync(long id, RecheckStop stop) => writer.ExecuteAsync(c => c.Execute(
        "UPDATE wishlist_recheck_run SET finished_at=@now, stop_reason=@stop WHERE id=@id",
        ("@id", id), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()), ("@stop", stop.ToString().ToLowerInvariant())));

    internal static void Count(SqliteConnection c, long id, int @checked = 0, int queued = 0, int choice = 0, int below = 0) => c.Execute(
        "UPDATE wishlist_recheck_run SET checked=checked+@checked, queued=queued+@queued, choice=choice+@choice, below_target=below_target+@below WHERE id=@id",
        ("@id", id), ("@checked", @checked), ("@queued", queued), ("@choice", choice), ("@below", below));

    internal Task<int> CheckedAsync(long id) => writer.Database.ReadAsync(c =>
        c.Scalar<int?>("SELECT checked FROM wishlist_recheck_run WHERE id=@id", ("@id", id)) ?? 0);

    private static RecheckRun? Last(SqliteConnection c) => c.Query($"SELECT {Columns} FROM wishlist_recheck_run ORDER BY id DESC LIMIT 1",
        r => new RecheckRun(r.GetInt64(0), Guid.Parse(r.GetString(1)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)),
            r.GetInt64OrNull(3) is { } end ? DateTimeOffset.FromUnixTimeMilliseconds(end) : null, r.GetInt32(4), r.GetInt32(5), r.GetInt32(6),
            r.GetInt32(7), r.GetInt64(8), Enum.TryParse<RecheckStop>(r.GetStringOrNull(9), ignoreCase: true, out var stop) ? stop : null))
        .SingleOrDefault();
}
