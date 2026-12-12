using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// The limits of one day.
/// </summary>
/// <param name="Tracks">
/// The full downloads that may start.
/// </param>
/// <param name="Bytes">
/// The traffic.
/// </param>
public sealed record UpgradeLimits(int Tracks, long Bytes)
{
    /// <summary>
    /// The limits of the pilot: 5 tracks and 50 MB a day.
    /// </summary>
    public static UpgradeLimits Pilot { get; } = new(DailyLimitPreset.Economy.Items, DailyLimitPreset.Economy.Bytes);
}

/// <summary>
/// What the upgrades spent on a day.
/// </summary>
/// <param name="Tracks">
/// The full downloads started.
/// </param>
/// <param name="Bytes">
/// The traffic.
/// </param>
/// <param name="MobileBytes">
/// The part of it over a metered network.
/// </param>
public sealed record UpgradeDay(int Tracks, long Bytes, long MobileBytes);

/// <summary>
/// The daily budget of the upgrades: calendar days of the phone's time zone, kept in the database, so that a
/// restart of the app does not start the day again.
/// </summary>
public sealed class UpgradeBudget(LibraryDbWriter writer, TimeProvider time)
{
    /// <summary>
    /// Reads what today has spent.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The day.
    /// </returns>
    public async Task<UpgradeDay> TodayAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => Read(c, Today), token).ConfigureAwait(false);
    }

    /// <summary>
    /// The time until the next day of the phone.
    /// </summary>
    internal TimeSpan UntilTomorrow
    {
        get
        {
            var now = time.GetLocalNow();
            return now.Date.AddDays(1) - now.DateTime;
        }
    }

    /// <summary>
    /// Counts traffic to the day it arrived on, and to the track of the pilot it was for.
    /// </summary>
    /// <param name="bytes">
    /// The bytes.
    /// </param>
    /// <param name="metered">
    /// Whether the network is metered.
    /// </param>
    /// <param name="item">
    /// The track and the route of the pilot, if any.
    /// </param>
    /// <returns>
    /// A task that completes when the bytes are saved.
    /// </returns>
    internal Task AddAsync(long bytes, bool metered, UpgradeItemKey? item) => bytes <= 0 ? Task.CompletedTask : writer.ExecuteAsync(c =>
    {
        c.Execute(
            """
            INSERT INTO upgrade_budget (day_local, bytes_total, bytes_mobile) VALUES (@day, @bytes, @mobile)
            ON CONFLICT (day_local) DO UPDATE SET bytes_total = bytes_total + excluded.bytes_total, bytes_mobile = bytes_mobile + excluded.bytes_mobile
            """, ("@day", Today), ("@bytes", bytes), ("@mobile", metered ? bytes : 0));
        if (item is { } key)
            c.Execute("UPDATE upgrade_pilot_track SET bytes = bytes + @bytes WHERE track_id = @track AND route = @route",
                ("@bytes", bytes), ("@track", key.TrackId), ("@route", UpgradeRoutes.Name(key.Route)));
    });

    /// <summary>
    /// Tells whether a full download may start today: the day has a track left, or the download took one before.
    /// </summary>
    /// <param name="item">
    /// The track and the route.
    /// </param>
    /// <param name="limit">
    /// The tracks of a day.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it may.
    /// </returns>
    internal Task<bool> HasTrackAsync(UpgradeItemKey item, int limit) => writer.Database.ReadAsync(c => IsCharged(c, item) || Read(c, Today).Tracks < limit);

    /// <summary>
    /// Takes one track of the day for a full download that starts now; the continuation of one that started takes nothing.
    /// </summary>
    /// <param name="item">
    /// The track and the route.
    /// </param>
    /// <param name="limit">
    /// The tracks of a day.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the day has no track left.
    /// </returns>
    internal Task<bool> TakeTrackAsync(UpgradeItemKey item, int limit) => writer.ExecuteAsync(c =>
    {
        var day = Today;
        if (IsCharged(c, item))
            return true;
        if (Read(c, day).Tracks >= limit)
            return false;
        c.Execute("INSERT INTO upgrade_budget (day_local, tracks) VALUES (@day, 1) ON CONFLICT (day_local) DO UPDATE SET tracks = tracks + 1", ("@day", day));
        c.Execute("UPDATE upgrade_pilot_track SET charged = 1 WHERE track_id = @track AND route = @route",
            ("@track", item.TrackId), ("@route", UpgradeRoutes.Name(item.Route)));
        return true;
    });

    private static bool IsCharged(SqliteConnection c, UpgradeItemKey item) => c.Scalar<long>(
        "SELECT charged FROM upgrade_pilot_track WHERE track_id = @track AND route = @route",
        ("@track", item.TrackId), ("@route", UpgradeRoutes.Name(item.Route))) != 0;

    private string Today => time.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static UpgradeDay Read(SqliteConnection c, string day) => c.Query(
        "SELECT tracks, bytes_total, bytes_mobile FROM upgrade_budget WHERE day_local = @day",
        r => new UpgradeDay(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2)), ("@day", day)).SingleOrDefault() ?? new UpgradeDay(0, 0, 0);
}
