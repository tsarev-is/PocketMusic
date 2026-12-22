using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// What became of a marked track.
/// </summary>
public enum MarkState
{
    /// <summary>
    /// Not searched yet.
    /// </summary>
    Waiting,

    /// <summary>
    /// Searched, nothing better found so far.
    /// </summary>
    NothingYet,

    /// <summary>
    /// A copy waits in «Нужна проверка».
    /// </summary>
    Found,

    /// <summary>
    /// The file reaches the quality target: there is nothing to ask for.
    /// </summary>
    AtTarget,

    /// <summary>
    /// The quality of the file is not measured yet.
    /// </summary>
    NotMeasured,
}

/// <summary>
/// A row of «Отмеченные для улучшения».
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// Its artists.
/// </param>
/// <param name="State">
/// What became of it.
/// </param>
public sealed record MarkedTrack(long TrackId, string Title, string Artist, MarkState State);

/// <summary>
/// A copy a search of a mark found, for «Нужна проверка».
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// Its artists.
/// </param>
/// <param name="Offered">
/// The quality the peer declares.
/// </param>
/// <param name="Current">
/// The quality of the file.
/// </param>
/// <param name="Size">
/// The size of the copy.
/// </param>
/// <param name="FileId">
/// The file of the track the copy was found for.
/// </param>
/// <param name="Copy">
/// The identity of the copy: the peer, the path and the size.
/// </param>
public sealed record MarkFind(long TrackId, string Title, string Artist, string Offered, string Current, long Size, long FileId, string Copy);

/// <summary>
/// «Отметки Soulseek»: the tracks the owner marked, searched as a wishlist while the client
/// is connected for another reason. Nothing here connects the client or keeps it open, and nothing is downloaded without a press.
/// </summary>
public sealed class SoulseekMarks : IDisposable
{
    /// <summary>
    /// The searches after which their yield is judged.
    /// </summary>
    public const int JudgedSearches = 50;

    /// <summary>
    /// The least share of marked tracks with a gain, among those searched so far.
    /// </summary>
    public const double LeastShare = 0.2;

    internal const string LowYieldKey = "upgrades.soulseek.low-yield";
    internal const string LastSearchKey = "upgrades.soulseek.last-search";
    private static readonly TimeSpan IntervalWait = TimeSpan.FromSeconds(5);

    private readonly LibraryDbWriter _writer;
    private readonly SoulseekSession _session;
    private readonly OperationGrant _grant;
    private readonly BetterCopySearch _copies;
    private readonly ReplacementRejections _rejections;
    private readonly IAppSettings _settings;
    private readonly BackgroundNetwork _network;
    private readonly TimeProvider _time;
    private readonly ILogger<SoulseekMarks> _logger;
    private readonly Lock _searchLock = new();
    private (long Track, CancellationTokenSource Stop)? _searching;
    private readonly CancellationTokenSource _dispose = new();
    private int _pumping;
    private int _again;
    private bool _started;

    /// <summary>
    /// Initializes a new instance of the <see cref="SoulseekMarks"/> class.
    /// </summary>
    public SoulseekMarks(LibraryDbWriter writer, SoulseekSession session, ExternalServices services, BetterCopySearch copies,
        ReplacementRejections rejections, IAppSettings settings, BackgroundNetwork network, TimeProvider time, ILogger<SoulseekMarks> logger)
    {
        _writer = writer;
        _session = session;
        _grant = services.SoulseekWishlist;
        _copies = copies;
        _rejections = rejections;
        _settings = settings;
        _network = network;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Raised when the marks, what was found or the consent change.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether the owner allows the searches.
    /// </summary>
    public bool Enabled => _grant.Enabled;

    /// <summary>
    /// Completes when the stored consent is read.
    /// </summary>
    public Task Ready => _grant.Ready;

    /// <summary>
    /// Whether the app switched the searches off because they find almost nothing.
    /// </summary>
    public bool StoppedForYield => !Enabled && _settings.Get(LowYieldKey) == "yes";

    /// <summary>
    /// Follows the client: a search goes out when it is connected for another reason.
    /// </summary>
    public void Start()
    {
        if (_started)
            return;
        _started = true;
        _session.Changed += OnSessionChanged;
        _grant.Changed += OnSessionChanged;
        Pump();
    }

    /// <summary>
    /// Gives or withdraws the consent to the searches. The marks stay; a new consent starts the count of the searches again.
    /// </summary>
    /// <param name="enabled">
    /// Whether the searches are allowed.
    /// </param>
    /// <returns>
    /// A task that completes when the consent is saved.
    /// </returns>
    public async Task SetEnabledAsync(bool enabled)
    {
        if (enabled)
        {
            _settings.Set(LowYieldKey, "no");
            if (!Enabled)
                await _writer.ExecuteAsync(c => c.Execute("DELETE FROM upgrade_mark_search")).ConfigureAwait(false);
        }

        await _grant.SetAsync(enabled).ConfigureAwait(false);
        Notify();
    }

    /// <summary>
    /// Marks a track with the version of its primary file, or takes the mark away: its search that is on its way stops. A mark left from a
    /// file that was replaced gives way to the new one, with what was found for that file.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="marked">
    /// Whether the track is marked.
    /// </param>
    /// <returns>
    /// Whether the track is marked now.
    /// </returns>
    public async Task<bool> MarkAsync(long trackId, bool marked)
    {
        var now = Now;
        var result = await _writer.ExecuteAsync(c =>
        {
            if (marked && IsMarked(c, trackId))
                return true;
            c.Execute("DELETE FROM upgrade_mark_find WHERE track_id = @t", ("@t", trackId));
            c.Execute("DELETE FROM upgrade_mark WHERE track_id = @t", ("@t", trackId));
            return marked && c.Execute(
                """
                INSERT INTO upgrade_mark (track_id, expected_file_id, created_at)
                SELECT t.id, tf.file_id, @now FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
                WHERE t.id = @t AND t.state = 'active'
                """, ("@t", trackId), ("@now", now)) > 0;
        }).ConfigureAwait(false);
        if (!result)
            StopSearch(trackId);
        Notify();
        Pump();
        return result;
    }

    /// <summary>
    /// Tells whether a track is marked.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a marked track.
    /// </returns>
    public async Task<bool> IsMarkedAsync(long trackId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => IsMarked(c, trackId)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads «Отмеченные для улучшения».
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The marked tracks in the order of the marks.
    /// </returns>
    public async Task<IReadOnlyList<MarkedTrack>> ListAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<MarkedTrack>>(c =>
        {
            var known = c.Query(
                $"""
                SELECT m.track_id, s.searched_at IS NOT NULL, f.track_id IS NOT NULL FROM {CurrentMarks}
                LEFT JOIN upgrade_mark_search s ON s.track_id = m.track_id AND s.file_id = m.expected_file_id
                LEFT JOIN upgrade_mark_find f ON f.track_id = m.track_id
                ORDER BY m.created_at, m.track_id
                """, r => (Id: r.GetInt64(0), Searched: r.GetBoolean(1), Found: r.GetBoolean(2)));
            var tracks = BetterCopySearch.ReadTracks(c, $"SELECT m.track_id FROM {CurrentMarks}").ToDictionary(track => track.TrackId);
            return known.Where(row => tracks.ContainsKey(row.Id)).Select(row =>
            {
                var track = tracks[row.Id];
                return new MarkedTrack(row.Id, track.Title, string.Join(", ", track.Artists), UpgradeTrack.StateOf(track.Quality, Goal) switch
                {
                    _ when row.Found => MarkState.Found,
                    UpgradeTrackState.Reached => MarkState.AtTarget,
                    UpgradeTrackState.Undetermined => MarkState.NotMeasured,
                    _ => row.Searched ? MarkState.NothingYet : MarkState.Waiting,
                });
            }).ToList();
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the copies that wait for the owner.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The copies, the latest first.
    /// </returns>
    public async Task<IReadOnlyList<MarkFind>> FindsAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<MarkFind>>(c =>
        {
            var hits = c.Query($"SELECT m.track_id, f.hit_json FROM {CurrentMarks} JOIN upgrade_mark_find f ON f.track_id = m.track_id ORDER BY f.found_at DESC",
                r => (Id: r.GetInt64(0), Hit: Parse(r.GetString(1))));
            var tracks = BetterCopySearch.ReadTracks(c, "SELECT track_id FROM upgrade_mark_find").ToDictionary(track => track.TrackId);
            return hits.Where(row => tracks.ContainsKey(row.Id)).Select(row =>
            {
                var track = tracks[row.Id];
                var candidate = Weigh(track, row.Hit, Goal).Choice.Candidate;
                return new MarkFind(row.Id, track.Title, string.Join(", ", track.Artists), candidate.Quality.Caption, track.Quality.Caption,
                    row.Hit.File.Size, track.FileId, candidate.Ref.Key);
            }).ToList();
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Скачать и заменить» of a found copy: the owner's press queues it like a copy of «Найти копию лучше».
    /// </summary>
    /// <param name="find">
    /// The copy as it was shown: another file of the track or another copy found meanwhile is not touched by the press.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<BetterCopyStart> ReplaceAsync(MarkFind find)
    {
        var goal = Goal;
        if (await _writer.Database.ReadAsync(c => ReadShown(c, find, goal)).ConfigureAwait(false) is not { } shown)
            return BetterCopyStart.Changed;
        var (copy, choice) = Weigh(shown.Track, shown.Hit, goal);
        // The journal switches the file only while it is the one read here.
        var start = await _copies.ReplaceAsync(shown.Track, choice, copy).ConfigureAwait(false);
        if (start != BetterCopyStart.NoAccess)
        {
            await _writer.ExecuteAsync(c =>
            {
                if (ReadShown(c, find, goal) is not null)
                    c.Execute("DELETE FROM upgrade_mark_find WHERE track_id = @t", ("@t", find.TrackId));
            }).ConfigureAwait(false);
            Notify();
        }

        return start;
    }

    /// <summary>
    /// «Не подходит»: this copy is not offered for this file again; the mark stays.
    /// </summary>
    /// <param name="find">
    /// The copy as it was shown.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the file of the track or the copy is another one by now: nothing is refused.
    /// </returns>
    public async Task<bool> RejectAsync(MarkFind find)
    {
        var goal = Goal;
        var refused = await _writer.ExecuteAsync(c =>
        {
            if (ReadShown(c, find, goal) is not { } shown)
                return false;
            _rejections.Record(c, Weigh(shown.Track, shown.Hit, goal).Choice.Candidate.Ref, find.TrackId, new(shown.Track.FileId, shown.Track.Sha256 ?? ""),
                RejectionReason.Owner);
            c.Execute("DELETE FROM upgrade_mark_find WHERE track_id = @t", ("@t", find.TrackId));
            return true;
        }).ConfigureAwait(false);
        Notify();
        return refused;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_started)
        {
            _session.Changed -= OnSessionChanged;
            _grant.Changed -= OnSessionChanged;
        }

        _dispose.Cancel();
    }

    // The marks whose track still has the file they were made for: a replaced file ends its mark.
    private const string CurrentMarks =
        """
        upgrade_mark m JOIN track t ON t.id = m.track_id AND t.state = 'active'
        JOIN track_file tf ON tf.track_id = m.track_id AND tf.is_primary = 1 AND tf.file_id = m.expected_file_id
        """;

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    // «Достаточное качество» of the owner.
    private QualityGoal Goal => QualitySettings.GoalOf(_settings);

    private static bool IsMarked(SqliteConnection c, long trackId, long? file = null) =>
        c.Scalar<long>($"SELECT count(*) FROM {CurrentMarks} WHERE m.track_id = @t AND (@f IS NULL OR m.expected_file_id = @f)",
            ("@t", trackId), ("@f", file)) != 0;

    private static SoulseekHit Parse(string json) => JsonSerializer.Deserialize(json, SoulseekJson.Default.SoulseekHit)!;

    // The track and the copy the owner saw, or nothing when either is another one by now.
    private static (TrackCopyFacts Track, SoulseekHit Hit)? ReadShown(SqliteConnection c, MarkFind find, QualityGoal goal)
    {
        if (!IsMarked(c, find.TrackId, find.FileId) || BetterCopySearch.ReadTrack(c, find.TrackId) is not { } track || track.FileId != find.FileId
            || c.Scalar<string?>("SELECT hit_json FROM upgrade_mark_find WHERE track_id = @t", ("@t", find.TrackId)) is not { } json)
            return null;
        var hit = Parse(json);
        return Weigh(track, hit, goal).Choice.Candidate.Ref.Key == find.Copy ? (track, hit) : null;
    }

    private static (NormalizedCopy Copy, CopyChoice Choice) Weigh(TrackCopyFacts track, SoulseekHit hit, QualityGoal goal)
    {
        var copy = ResultNormalizer.Normalize(SoulseekSearch.ToRaw(hit, phrasesReceived: true));
        var candidate = BetterCopySearch.Candidate(copy, track, Sources.SourceIds.Soulseek);
        return (copy, new CopyChoice(candidate, Replacement.Decide(track.Quality, candidate.Quality, goal)));
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Pump();

    private void Notify() => Changed?.Invoke();

    private void StopSearch(long track)
    {
        lock (_searchLock)
        {
            if (_searching is { } searching && searching.Track == track)
                searching.Stop.Cancel();
        }
    }

    private void Pump()
    {
        if (!_started || _dispose.IsCancellationRequested || !_grant.Enabled || _session.OpenWire is null)
            return;
        // What changed while a round runs is looked at once more at its end; written first, so that a round about to end sees it.
        Interlocked.Exchange(ref _again, 1);
        if (Interlocked.Exchange(ref _pumping, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                Interlocked.Exchange(ref _again, 0);
                await SearchMarksAsync(_dispose.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_dispose.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogInformation("The searches of the Soulseek marks stopped ({ErrorType}).", exception.GetType().Name);
            }
            finally
            {
                Interlocked.Exchange(ref _pumping, 0);
                if (Interlocked.Exchange(ref _again, 0) == 1)
                    Pump();
            }
        });
    }

    // One search an interval of the server, for as long as the client stays connected for another reason.
    private async Task SearchMarksAsync(CancellationToken token)
    {
        while (_grant.Enabled && _session.OpenWire is { } wire)
        {
            if (wire.WishlistInterval is not { } interval)
            {
                // The server tells the interval right after the login; without it nothing is sent.
                await Task.Delay(IntervalWait, _time, token).ConfigureAwait(false);
                continue;
            }

            if (Wait(interval) is { } wait)
            {
                await Task.Delay(wait, _time, token).ConfigureAwait(false);
                continue;
            }

            await _session.WaitForPhrasesAsync(token).ConfigureAwait(false);
            if (await NextAsync(token).ConfigureAwait(false) is null)
                return;
            // One automatic load of the network at a time: the traffic of an upgrade is counted for the whole app. Meanwhile the client may
            // have closed, or the mark may be gone: both are looked at again.
            using var turn = await _network.EnterAsync(token).ConfigureAwait(false);
            if (!_grant.Enabled || _session.OpenWire is not { } open || open.WishlistInterval is not { } now || Wait(now) is not null)
                continue;
            if (await NextAsync(token).ConfigureAwait(false) is not { } next)
                return;
            await SearchAsync(open, next, token).ConfigureAwait(false);
        }
    }

    // What is left of the interval of the server since the last search, also one of a process before this one.
    private TimeSpan? Wait(TimeSpan interval) => Wait(_settings, interval, _time);

    internal static TimeSpan? Wait(IAppSettings settings, TimeSpan interval, TimeProvider time) =>
        settings.Get(LastSearchKey) is { } saved && long.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out var last)
            && last + (long)interval.TotalMilliseconds - time.GetUtcNow().ToUnixTimeMilliseconds() is > 0 and var wait && wait <= interval.TotalMilliseconds
            ? TimeSpan.FromMilliseconds(wait) : null;

    // The mark searched longest ago. A track at the target, one not measured yet and one with a copy on its way or waiting get no request.
    private Task<(TrackCopyFacts Track, string Text, SoulseekQuery Query)?> NextAsync(CancellationToken token) =>
        _writer.Database.ReadAsync<(TrackCopyFacts, string, SoulseekQuery)?>(c =>
        {
            foreach (var (id, searches) in c.Query(
                $"""
                SELECT m.track_id, coalesce(s.searches, 0) FROM {CurrentMarks} LEFT JOIN upgrade_mark_search s ON s.track_id = m.track_id
                    AND s.file_id = m.expected_file_id
                WHERE NOT EXISTS (SELECT 1 FROM upgrade_mark_find f WHERE f.track_id = m.track_id)
                ORDER BY coalesce(s.searched_at, 0), m.created_at, m.track_id
                """, r => (r.GetInt64(0), r.GetInt32(1))))
            {
                if (UpgradeTrack.Read(c, id, Goal) is not { State: UpgradeTrackState.Below, Held: false } track)
                    continue;
                var query = new SoulseekQuery(track.Facts.Artists.Count > 0 ? track.Facts.Artists[0] : null, track.Facts.Title);
                // A name in Cyrillic or with marks over its letters has more than one spelling: the searches of the track take turns. A phrase the server excludes is never sent.
                var spellings = query.Steps().First().Spellings
                    .Where(text => !SoulseekShares.Excludes(_session.LatestPhrases, text)).ToList();
                if (spellings.Count > 0)
                    return (track.Facts, spellings[searches % spellings.Count], query);
            }

            return null;
        }, token);

    private async Task SearchAsync(ISoulseekWire wire, (TrackCopyFacts Track, string Text, SoulseekQuery Query) next, CancellationToken token)
    {
        if (await _grant.StartAsync(_settings.Get(DownloadCoordinator.WifiOnlyKey) == "on", token).ConfigureAwait(false) is not { } intent)
            return;
        using var unmarked = new CancellationTokenSource();
        lock (_searchLock)
            _searching = (next.Track.TrackId, unmarked);
        try
        {
            // A mark taken away before this look is seen here, one taken away after it cancels the search.
            if (await _writer.Database.ReadAsync(c => IsMarked(c, next.Track.TrackId, next.Track.FileId), token).ConfigureAwait(false))
                await SendAsync(wire, next, intent, unmarked.Token, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (unmarked.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // The mark is gone; the next one waits for the interval of the server.
        }
        finally
        {
            lock (_searchLock)
                _searching = null;
        }
    }

    private async Task SendAsync(ISoulseekWire wire, (TrackCopyFacts Track, string Text, SoulseekQuery Query) next, OutboundIntent intent,
        CancellationToken unmarked, CancellationToken token)
    {
        var found = await SearchAsync(_session, wire, next.Text, _settings, intent, _time, token, unmarked).ConfigureAwait(false);
        await JudgeAsync(next.Track, next.Query, found).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one search of a wishlist over the open connection and collects its answers. The marks and the nightly recheck share the interval
    /// of the server.
    /// </summary>
    internal static async Task<List<SoulseekHit>> SearchAsync(SoulseekSession session, ISoulseekWire wire, string text, IAppSettings settings,
        OutboundIntent intent, TimeProvider time, CancellationToken token, CancellationToken unmarked = default)
    {
        // The moment is saved first: a search that breaks off still counts against the interval of the server.
        settings.Set(LastSearchKey, time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        var hits = new List<SoulseekHit>();
        using var window = new CancellationTokenSource(SoulseekSearch.Window, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(window.Token, token, intent.OwnerCancellation, unmarked);
        await session.SendAsync(intent, async () =>
        {
            try
            {
                await wire.WishlistSearchAsync(text, SoulseekSearch.Window, hit =>
                {
                    lock (hits)
                        hits.Add(hit);
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (window.IsCancellationRequested && !token.IsCancellationRequested
                && !unmarked.IsCancellationRequested && !intent.OwnerCancellation.IsCancellationRequested)
            {
            }

            return true;
        }, ok => ok, linked.Token).ConfigureAwait(false);

        lock (hits)
            return [.. hits];
    }

    private async Task JudgeAsync(TrackCopyFacts track, SoulseekQuery query, List<SoulseekHit> hits)
    {
        var matches = query.Steps().First().Matches;
        var weighed = SoulseekReference.Order(hits.Where(hit => SoulseekPaths.IsAudio(hit.File.Path) && hit.File.Size > 0
                && matches(SoulseekPaths.Parse(hit.File), hit.File)))
            .Select(hit => (Hit: hit, Weighed: Weigh(track, hit, Goal)))
            .Where(x => BetterCopySearch.Matches(track, x.Weighed.Copy)
                && BetterCopyChoices.SameVersion(track.Version, x.Weighed.Choice.Candidate.Version)
                && x.Weighed.Choice.Decision.Outcome is ReplacementOutcome.Gain or ReplacementOutcome.ManualOnly)
            .ToList();
        var refused = weighed.Count == 0 ? new HashSet<string>() : await _rejections.RejectedAsync(track.TrackId,
            weighed.Select(x => x.Weighed.Choice.Candidate.Ref).ToList(), BetterCopySearch.VerifierVersion).ConfigureAwait(false);
        var best = weighed.Where(x => !refused.Contains(x.Weighed.Choice.Candidate.Ref.Key))
            .OrderByDescending(x => x.Weighed.Choice.Decision.Outcome)
            .ThenByDescending(x => track.Album is { } album && string.Equals(x.Weighed.Copy.Raw.Album, album, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        var gain = best.Hit is not null && best.Weighed.Choice.Decision.Outcome == ReplacementOutcome.Gain;

        var now = Now;
        var (searches, tracks, gains) = await _writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                INSERT INTO upgrade_mark_search (track_id, file_id, searches, gain, searched_at) VALUES (@t, @f, 1, @gain, @now)
                ON CONFLICT (track_id, file_id) DO UPDATE SET searches = searches + 1, gain = max(gain, excluded.gain), searched_at = excluded.searched_at
                """, ("@t", track.TrackId), ("@f", track.FileId), ("@gain", gain), ("@now", now));
            if (best.Hit is { } hit && IsMarked(c, track.TrackId, track.FileId))
                c.Execute("INSERT OR REPLACE INTO upgrade_mark_find (track_id, hit_json, found_at) VALUES (@t, @hit, @now)", ("@t", track.TrackId),
                    ("@hit", JsonSerializer.Serialize(hit, SoulseekJson.Default.SoulseekHit)), ("@now", now));
            // Every search since the consent counts towards the 50. The share is of the tracks marked now, with the file they have now; a track
            // that has not had its turn yet says nothing about the yield: with it a long list would be judged by its length.
            return c.Query(
                $"""
                SELECT (SELECT sum(searches) FROM upgrade_mark_search), count(*), coalesce(sum(s.gain), 0) FROM {CurrentMarks}
                JOIN upgrade_mark_search s ON s.track_id = m.track_id AND s.file_id = m.expected_file_id
                """, r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2))).Single();
        }).ConfigureAwait(false);
        if (searches >= JudgedSearches && tracks > 0 && (double)gains / tracks < LeastShare)
        {
            _logger.LogInformation("The searches of the Soulseek marks found a better copy for {Gains} of {Tracks} tracks: they are switched off.", gains, tracks);
            _settings.Set(LowYieldKey, "yes");
            await _grant.SetAsync(false).ConfigureAwait(false);
        }

        Notify();
    }
}
