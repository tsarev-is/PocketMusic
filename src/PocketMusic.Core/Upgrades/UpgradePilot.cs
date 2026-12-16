using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// A track the owner may put on the list of the pilot.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// Its artist.
/// </param>
/// <param name="Format">
/// The format of its file, as shown.
/// </param>
/// <param name="FromClip">
/// Whether it is the sound of a clip.
/// </param>
/// <param name="EstimatedBytes">
/// The traffic a better copy would take.
/// </param>
public sealed record PilotCandidate(long TrackId, string Title, string Artist, string Format, bool FromClip, long EstimatedBytes);

/// <summary>
/// Where the pilot stands.
/// </summary>
public enum PilotStage
{
    /// <summary>
    /// The copy check is not calibrated in this version of the app: the pilot cannot begin.
    /// </summary>
    AwaitsCheck,

    /// <summary>
    /// No list is confirmed.
    /// </summary>
    NoList,

    /// <summary>
    /// The list is confirmed, the consent is not given or is withdrawn: there are no requests.
    /// </summary>
    NeedsConsent,

    /// <summary>
    /// The consent is given, the base time of the owner's downloads is not measured yet: there are no requests.
    /// </summary>
    Measuring,

    /// <summary>
    /// The pilot works when the conditions hold.
    /// </summary>
    Running,

    /// <summary>
    /// Every track of the list is done: the report is ready.
    /// </summary>
    Finished,

    /// <summary>
    /// The owner closed the report.
    /// </summary>
    Closed,
}

/// <summary>
/// The pilot as its screen shows it.
/// </summary>
/// <param name="Stage">
/// Where it stands.
/// </param>
/// <param name="Tracks">
/// The tracks of the list.
/// </param>
/// <param name="Done">
/// The tracks done.
/// </param>
/// <param name="BaselineSamples">
/// The owner's downloads measured for the base time.
/// </param>
/// <param name="Today">
/// What today has spent.
/// </param>
/// <param name="Report">
/// The counts so far.
/// </param>
/// <param name="Decisions">
/// The decision about each route, once the pilot ended.
/// </param>
public sealed record PilotStatus(PilotStage Stage, int Tracks, int Done, int BaselineSamples, UpgradeDay Today, PilotReport Report,
    IReadOnlyList<RouteDecision> Decisions);

/// <summary>
/// The pilot of the upgrades: the list the owner confirms, the separate consent, the
/// withdrawal at any moment, and the report.
/// </summary>
public sealed class UpgradePilot
{
    /// <summary>
    /// The downloads of the owner the base time needs before the first request.
    /// </summary>
    public const int LeastSamples = 50;

    /// <summary>
    /// The tracks chosen when the list opens.
    /// </summary>
    public const int SuggestedTracks = 40;

    private readonly LibraryDbWriter _writer;
    private readonly UpgradeBudget _budget;
    private readonly OperationGrant _grant;
    private readonly DownloadCoordinator _downloads;
    private readonly IUpgradeScheduler _scheduler;
    private readonly TimeProvider _time;
    private readonly CopyCheckEvidence _evidence;
    private readonly ILogger<UpgradePilot> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpgradePilot"/> class.
    /// </summary>
    public UpgradePilot(LibraryDbWriter writer, UpgradeBudget budget, ExternalServices services, DownloadCoordinator downloads, IUpgradeScheduler scheduler,
        TimeProvider time, CopyCheckEvidence evidence, ILogger<UpgradePilot> logger)
    {
        _writer = writer;
        _budget = budget;
        _grant = services.QualityUpgrades;
        _downloads = downloads;
        _scheduler = scheduler;
        _time = time;
        _evidence = evidence;
        _logger = logger;
    }

    /// <summary>
    /// Raised when the list, the consent or the counts change.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Lists the tracks below the target that suit a route. Everything is read from the library, nothing is requested.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The tracks by title.
    /// </returns>
    public async Task<IReadOnlyList<PilotCandidate>> PreviewAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<PilotCandidate>>(c =>
        {
            var rows = new List<PilotCandidate>();
            foreach (var item in HealthQueries.Items(c, HealthCategory.BelowTarget))
            {
                if (item.TrackId is { } id && UpgradeTrack.Read(c, id) is { Routes.Count: > 0 } track)
                    rows.Add(new PilotCandidate(id, item.Title, item.Subtitle, track.Facts.Quality.Caption, track.Facts.Quality.FromClip, track.EstimatedBytes));
            }

            return rows;
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Confirms the list: the pilot asks for these tracks and no others. It starts nothing without the consent. A new list replaces the one
    /// before it until the pilot runs; a running or an ended pilot keeps its list and its counts, and there is no second one.
    /// </summary>
    /// <param name="tracks">
    /// The tracks.
    /// </param>
    /// <returns>
    /// How many tracks are on the list; tracks that no longer suit a route are left out.
    /// </returns>
    public async Task<int> ConfirmAsync(IReadOnlyCollection<long> tracks)
    {
        if (!_evidence.Calibrated)
            return 0;
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var count = await _writer.ExecuteAsync(c =>
        {
            if (PilotRow.Read(c) is { } before && (_grant.Enabled || before.FinishedAt is not null))
                return 0;
            c.Execute("DELETE FROM upgrade_pilot_candidate");
            c.Execute("DELETE FROM upgrade_pilot_track");
            c.Execute("DELETE FROM upgrade_pilot");
            var position = 0;
            var added = 0;
            foreach (var id in tracks.Distinct())
            {
                if (UpgradeTrack.Read(c, id) is not { Routes: { Count: > 0 } routes } track)
                    continue;
                added++;
                foreach (var route in routes)
                    c.Execute(
                        "INSERT INTO upgrade_pilot_track (track_id, route, position, expected_file_id) VALUES (@track, @route, @position, @file)",
                        ("@track", id), ("@route", UpgradeRoutes.Name(route)), ("@position", position++), ("@file", track.Facts.FileId));
            }

            if (added > 0)
                c.Execute("INSERT INTO upgrade_pilot (id, confirmed_at) VALUES (1, @now)", ("@now", now));
            return added;
        }).ConfigureAwait(false);
        Changed?.Invoke();
        return count;
    }

    /// <summary>
    /// Gives the consent to the pilot; the work starts when the phone has the power and is on an unmetered Wi-Fi.
    /// </summary>
    /// <returns>
    /// A task that completes when the consent is saved.
    /// </returns>
    public async Task AllowAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        if (!_evidence.Calibrated || await _writer.Database.ReadAsync(PilotRow.Read).ConfigureAwait(false) is not { FinishedAt: null })
            return;
        await _grant.SetAsync(true).ConfigureAwait(false);
        _scheduler.Schedule(TimeSpan.Zero);
        Changed?.Invoke();
    }

    /// <summary>
    /// Withdraws the consent: the requests and the process stop, the unfinished replacement is rolled back, the files of the tracks stay.
    /// The list and the counts stay too, so that the pilot can go on under a new consent.
    /// </summary>
    /// <returns>
    /// A task that completes when nothing of the pilot runs.
    /// </returns>
    public async Task StopAsync()
    {
        // The new number is saved first, then the work is cancelled.
        await _grant.SetAsync(false).ConfigureAwait(false);
        _scheduler.Cancel();
        var stopped = await _downloads.WithdrawUpgradesAsync().ConfigureAwait(false);
        _logger.LogInformation("The pilot of the upgrades is stopped by the owner; {Count} downloads were withdrawn.", stopped);
        Changed?.Invoke();
    }

    /// <summary>
    /// Closes the report of a finished pilot. The consent ends with it, once no copy of the pilot waits for the owner's decision any more:
    /// a withdrawal would take those copies away.
    /// </summary>
    /// <returns>
    /// A task that completes when it is saved.
    /// </returns>
    public async Task CloseAsync()
    {
        await _writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_pilot SET closed_at = @now WHERE finished_at IS NOT NULL",
            ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()))).ConfigureAwait(false);
        await EndConsentAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    private async Task EndConsentAsync()
    {
        if (_grant.Enabled && await _writer.Database.ReadAsync(c => PilotRow.Read(c) is { ClosedAt: not null } && c.Scalar<long>(
                "SELECT count(*) FROM file_swap WHERE kind = 'upgrade' AND state IN ('review', 'pending')") == 0).ConfigureAwait(false))
            await _grant.SetAsync(false).ConfigureAwait(false);
    }

    /// <summary>
    /// At the start of the app: rolls back what a withdrawal cut short by the end of the process left, and asks for the job again.
    /// </summary>
    /// <returns>
    /// A task that completes when the work is settled.
    /// </returns>
    public async Task ResumeAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        await _grant.Ready.ConfigureAwait(false);
        await _downloads.WithdrawUpgradesAsync().ConfigureAwait(false);
        await EndConsentAsync().ConfigureAwait(false);
        if ((await ReadStatusAsync().ConfigureAwait(false)).Stage is PilotStage.Measuring or PilotStage.Running)
            _scheduler.Schedule(TimeSpan.Zero);
    }

    /// <summary>
    /// Reads where the pilot stands.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The status.
    /// </returns>
    public async Task<PilotStatus> ReadStatusAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _grant.Ready.WaitAsync(token).ConfigureAwait(false);
        var today = await _budget.TodayAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
        {
            var pilot = PilotRow.Read(c);
            var (tracks, done) = c.Query(
                """
                SELECT count(DISTINCT track_id), count(DISTINCT CASE WHEN NOT EXISTS (SELECT 1 FROM upgrade_pilot_track o
                    WHERE o.track_id = p.track_id AND o.state = 'pending') THEN track_id END) FROM upgrade_pilot_track p
                """, r => (r.GetInt32(0), r.GetInt32(1))).Single();
            var samples = pilot?.BaselineSamples ?? DownloadLatency.Read(c, 0, null).Count;
            var stage = pilot switch
            {
                null => _evidence.Calibrated ? PilotStage.NoList : PilotStage.AwaitsCheck,
                { ClosedAt: not null } => PilotStage.Closed,
                { FinishedAt: not null } => PilotStage.Finished,
                _ when !_evidence.Calibrated => PilotStage.AwaitsCheck,
                _ when !_grant.Enabled => PilotStage.NeedsConsent,
                { BaselineAt: null } => PilotStage.Measuring,
                _ => PilotStage.Running,
            };
            return new PilotStatus(stage, tracks, done, samples, today, Report(c, pilot), Decisions(c));
        }, token).ConfigureAwait(false);
    }

    private static List<RouteDecision> Decisions(SqliteConnection c) => c.Query("SELECT route, failed, missing FROM upgrade_pilot_route ORDER BY route",
        r => new RouteDecision(UpgradeRoutes.Parse(r.GetString(0)), Thresholds(r.GetString(1)), Thresholds(r.GetString(2))));

    private static List<PilotThreshold> Thresholds(string names) =>
        names.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Enum.Parse<PilotThreshold>).ToList();

    internal static PilotReport Report(SqliteConnection c, PilotRow? pilot)
    {
        var routes = c.Query(
            """
            SELECT route, sum(state <> 'skipped'), sum(available), sum(same_version), sum(applied), sum(bytes), sum(requests), sum(requests_on_target)
            FROM upgrade_pilot_track GROUP BY route ORDER BY route
            """,
            r => new RouteReport(UpgradeRoutes.Parse(r.GetString(0)), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt64(5),
                r.GetInt32(6), r.GetInt32(7)));
        var during = pilot?.FirstRequestAt is { } from ? DownloadLatency.Read(c, from, pilot.FinishedAt) : [];
        return new PilotReport(routes, pilot?.BaselineP95Ms, pilot?.BaselineSamples ?? 0, DownloadLatency.P95(during), during.Count);
    }

    internal void RaiseChanged() => Changed?.Invoke();
}

/// <summary>
/// The row of the pilot.
/// </summary>
internal sealed record PilotRow(long? BaselineP95Ms, int? BaselineSamples, long? BaselineAt, long? FirstRequestAt, long? PausedUntil, long? FinishedAt,
    long? ClosedAt)
{
    internal static PilotRow? Read(SqliteConnection c) => c.Query(
        "SELECT baseline_p95_ms, baseline_samples, baseline_at, first_request_at, paused_until, finished_at, closed_at FROM upgrade_pilot WHERE id = 1",
        r => new PilotRow(r.GetInt64OrNull(0), r.GetInt32OrNull(1), r.GetInt64OrNull(2), r.GetInt64OrNull(3), r.GetInt64OrNull(4), r.GetInt64OrNull(5),
            r.GetInt64OrNull(6))).SingleOrDefault();
}
