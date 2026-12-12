using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// What the recheck spent on a day.
/// </summary>
/// <param name="Items">
/// The downloads of finds started; an album is one.
/// </param>
/// <param name="Bytes">
/// The traffic of the passes.
/// </param>
public sealed record RecheckDay(int Items, long Bytes);

/// <summary>
/// The daily limit of the recheck: calendar days of the phone's time zone, kept in the database,
/// so that a restart of the app does not start the day again.
/// </summary>
public sealed class RecheckBudget(LibraryDbWriter writer, IAppSettings settings, TimeProvider time) : IDayTraffic
{
    internal const string LimitKey = "wishlist.recheck.limit";

    /// <summary>
    /// The limit the owner chose: «Экономный» until then.
    /// </summary>
    public DailyLimitPreset Limit
    {
        get => DailyLimitPreset.Of(settings.Get(LimitKey));
        set => settings.Set(LimitKey, value.Name);
    }

    /// <summary>
    /// Reads what today has spent.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The day.
    /// </returns>
    public async Task<RecheckDay> TodayAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("SELECT items, bytes FROM wishlist_recheck_budget WHERE day_local=@day",
            r => new RecheckDay(r.GetInt32(0), r.GetInt64(1)), ("@day", Today)).SingleOrDefault() ?? new RecheckDay(0, 0), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the day has an item and the bytes for one more copy, asked in the transaction that queues it.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="size">
    /// The size the source declared; a copy of an unknown size needs any bytes at all.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the copy may be queued.
    /// </returns>
    internal bool HasRoom(SqliteConnection c, long? size)
    {
        var day = c.Query("SELECT items, bytes FROM wishlist_recheck_budget WHERE day_local=@day", r => new RecheckDay(r.GetInt32(0), r.GetInt64(1)), ("@day", Today))
            .SingleOrDefault() ?? new RecheckDay(0, 0);
        var left = Limit.Bytes - day.Bytes;
        return day.Items < Limit.Items && left > 0 && (size ?? 0) <= left;
    }

    /// <summary>
    /// Takes one item of the day, in the transaction that queues the download of a find.
    /// </summary>
    internal void TakeItem(SqliteConnection c) => c.Execute(
        "INSERT INTO wishlist_recheck_budget (day_local, items) VALUES (@day, 1) ON CONFLICT (day_local) DO UPDATE SET items=items+1", ("@day", Today));

    /// <summary>
    /// Counts traffic to the day it arrived on and to the pass that runs.
    /// </summary>
    Task IDayTraffic.AddAsync(long bytes, bool metered) => bytes <= 0 ? Task.CompletedTask : writer.ExecuteAsync(c =>
    {
        c.Execute("INSERT INTO wishlist_recheck_budget (day_local, bytes) VALUES (@day, @bytes) ON CONFLICT (day_local) DO UPDATE SET bytes=bytes+excluded.bytes",
            ("@day", Today), ("@bytes", bytes));
        c.Execute("UPDATE wishlist_recheck_run SET bytes=bytes+@bytes WHERE finished_at IS NULL", ("@bytes", bytes));
    });

    async Task<long> IDayTraffic.SpentTodayAsync(CancellationToken token) => (await TodayAsync(token).ConfigureAwait(false)).Bytes;

    private string Today => time.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
