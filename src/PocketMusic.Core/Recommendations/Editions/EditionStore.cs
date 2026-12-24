using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// Each frozen list of tracks is written in one transaction. File availability and first opening are tracked separately.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
public sealed class EditionStore(LibraryDbWriter writer, TimeProvider clock)
{
    // The current edition, the previous one, and one that waits for its hour since the night.
    private const int KeptPlaylists = 3;
    private const int KeptDays = 120;

    /// <summary>
    /// How long editions of «Сейчас подходит» are kept, and how long a mix without an edition in the last run shows its last one.
    /// </summary>
    internal const int KeptSlotDays = 14;
    private const int MaxDaysAhead = 8;

    private readonly Lock _zoneLock = new();
    private (TimeZoneInfo Zone, Task Done)? _followed;
    private MixNumbers _numbers = MixNumbers.None;

    /// <summary>
    /// Raised after an edition is published or first seen, or an offer changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised when a reading of the mixes finds them called by other numbers than before: a mix is gone or has come back.
    /// </summary>
    public event Action? NumbersChanged;

    /// <summary>
    /// The numbers the mixes are called by, as the last reading of the mixes found them; every mix is called by its slot before the first one.
    /// </summary>
    public MixNumbers Numbers => Volatile.Read(ref _numbers);

    /// <summary>
    /// The time by the clock of the phone.
    /// </summary>
    internal DateTime Local => clock.GetLocalNow().DateTime;

    /// <summary>
    /// Marks just the edition that was opened or started. Reading headers and saving a playlist do not count.
    /// </summary>
    /// <param name="issueId">
    /// The published issue ID.
    /// </param>
    /// <returns>
    /// A task that completes after the first opening is recorded.
    /// </returns>
    public async Task MarkSeenAsync(long issueId)
    {
        if (await writer.ExecuteAsync(c => c.Execute(
            "UPDATE generated_issue SET seen_at = @now WHERE id = @id AND seen_at IS NULL AND state = 'ready'",
            ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", issueId))).ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }

    /// <summary>
    /// The newest visible edition of each slot. A different mix can have a different publication day.
    /// </summary>
    /// <param name="list">
    /// The scheduled list to read.
    /// </param>
    /// <returns>
    /// Visible cards in slot order, or a hint when there is no edition.
    /// </returns>
    public async Task<IReadOnlyList<EditionState>> HomeAsync(EditionList list)
    {
        await ReadyAsync(default).ConfigureAwait(false);
        return Shown(await writer.Database.ReadAsync(c => States(c, list, home: true)).ConfigureAwait(false));
    }

    /// <summary>
    /// Reads the numbers the mixes are called by now, by the rule that chooses the mixes shown.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The numbers, also kept as <see cref="Numbers"/>.
    /// </returns>
    public async Task<MixNumbers> NumbersAsync(CancellationToken cancellationToken = default)
    {
        // Only reads, like OpenAsync: the feeds that ask while holding their own locks never wait for a write.
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var local = Local;
        var numbers = await writer.Database.ReadAsync(c => ReadNumbers(c, local), cancellationToken).ConfigureAwait(false);
        Remember(numbers);
        return numbers;
    }

    /// <summary>
    /// Four distinct local covers in track order, including offers that have since been downloaded.
    /// </summary>
    /// <param name="issueId">
    /// The published issue ID.
    /// </param>
    /// <returns>
    /// Up to four distinct artwork IDs.
    /// </returns>
    public Task<IReadOnlyList<long>> CoversAsync(long issueId) =>
        writer.Database.ReadAsync<IReadOnlyList<long>>(c => c.Query(
            $"""
            SELECT {Sql.HomeCover} AS art
            FROM generated_issue_item i LEFT JOIN release_offer o ON o.id = i.offer_id
            JOIN v_track_visible t ON t.id = coalesce(i.track_id, o.owned_track_id)
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN file f ON f.id = (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id)
            WHERE i.issue_id = @id AND art IS NOT NULL GROUP BY art ORDER BY min(i.pos) LIMIT 4
            """, r => r.GetInt64(0), ("@id", issueId)));

    /// <summary>
    /// What every list shows now.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The lists in their order; the mixes of the last day one after another.
    /// </returns>
    public async Task<IReadOnlyList<EditionState>> StatesAsync(CancellationToken cancellationToken = default)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        return Shown(await writer.Database.ReadAsync(c => EditionCatalog.All.SelectMany(list => States(c, list)).ToArray(), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// What one list shows now.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="slot">
    /// The number of a mix, 0 for the others.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The state; a hint when there is no edition.
    /// </returns>
    public async Task<EditionState> StateAsync(EditionList list, int slot, CancellationToken cancellationToken = default)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var (state, states) = await writer.Database.ReadAsync(c =>
        {
            var states = States(c, list);
            return (states.FirstOrDefault(s => s.Slot == slot) ??
                new EditionState(list, slot, null, states[0].Hint ?? EditionHint.SmallCollection) { Next = states[0].Next, NextHour = states[0].NextHour, LastIssueId = LastReady(c, list, slot) },
                states);
        }, cancellationToken).ConfigureAwait(false);
        Shown(states);
        return state;
    }

    /// <summary>
    /// Reads an edition as it came out.
    /// </summary>
    /// <param name="issueId">
    /// The edition.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The edition, or <see langword="null"/> when it is gone.
    /// </returns>
    public async Task<Edition?> OpenAsync(long issueId, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var local = Local;
        var (edition, numbers) = await writer.Database.ReadAsync(c =>
        {
            // A mix is called by the number of its slot among the mixes shown now, also an edition of «Прошлый выпуск».
            var edition = Open(c, issueId);
            if (edition is not { Slot: > 0 } || edition.List != EditionCatalog.Mix)
            {
                return (edition, (MixNumbers?)null);
            }

            var numbers = ReadNumbers(c, local);
            return (edition with { Number = numbers.Of(edition.Slot) }, numbers);
        }, cancellationToken).ConfigureAwait(false);
        if (numbers is not null)
        {
            Remember(numbers);
        }

        return edition;
    }

    /// <summary>
    /// Finds the list a playlist of an edition belongs to: the queue knows only the playlist.
    /// </summary>
    /// <param name="playlistId">
    /// The playlist.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The edition, or <see langword="null"/> for a playlist of the owner.
    /// </returns>
    public async Task<long?> IssueOfPlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long?>(
            """
            SELECT i.id FROM generated_issue i JOIN playlist p ON p.id = i.playlist_id
            WHERE p.id = @id AND p.kind = 'generated' AND p.created_at = i.created_at
            """, ("@id", playlistId)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes what happened to an offer.
    /// </summary>
    /// <param name="offerId">
    /// The offer.
    /// </param>
    /// <param name="status">
    /// The new state.
    /// </param>
    /// <param name="jobId">
    /// The download, for <see cref="OfferStatus.Queued"/>.
    /// </param>
    /// <returns>
    /// A task that completes with the change written.
    /// </returns>
    public async Task MarkOfferAsync(long offerId, OfferStatus status, long? jobId = null)
    {
        await writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE release_offer SET status = @status, job_id = coalesce(@job, job_id) WHERE id = @id", ("@id", offerId), ("@status", Code(status)), ("@job", jobId));
            if (jobId is { } job)
            {
                // A release whose tracks are all here already has ended before the offer knew its download.
                Imported(c, job);
            }
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Writes down that the edition an offer stands for is in the collection whole, so that its row plays.
    /// </summary>
    /// <param name="offerId">
    /// The offer.
    /// </param>
    /// <param name="trackId">
    /// A track of that edition.
    /// </param>
    /// <returns>
    /// A task that completes with the change written.
    /// </returns>
    internal async Task MarkOwnedAsync(long offerId, long trackId)
    {
        await writer.ExecuteAsync(c => c.Execute("UPDATE release_offer SET owned_track_id = @track WHERE id = @id", ("@id", offerId), ("@track", trackId))).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Called when a download has ended with everything imported: the offer it was queued for becomes the first track of that edition. A part
    /// of it, or another edition of the same title, changes nothing.
    /// </summary>
    /// <param name="connection">
    /// The library, in the transaction that ends the download.
    /// </param>
    /// <param name="jobId">
    /// The download of the release.
    /// </param>
    internal static void Imported(SqliteConnection connection, long jobId) => connection.Execute(
        """
        UPDATE release_offer SET owned_track_id = (SELECT d.track_id FROM download_job d WHERE d.parent_id = @job AND d.superseded = 0 AND d.track_id IS NOT NULL
            ORDER BY coalesce(d.item_index, 0), d.id LIMIT 1)
        WHERE job_id = @job AND EXISTS (SELECT 1 FROM download_job WHERE id = @job AND state = 'imported')
            AND NOT EXISTS (SELECT 1 FROM download_job WHERE parent_id = @job AND superseded = 0 AND state <> 'imported')
        """, ("@job", jobId));

    /// <summary>
    /// Follows the phone into another time zone: an edition that was out stays out, the others come out by the new clock.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes when the moments are written.
    /// </returns>
    public async Task FollowZoneAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var zone = clock.LocalTimeZone;
        var changed = await writer.ExecuteAsync(c =>
        {
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();

            // The saved moment belongs to the zone the phone was in until now.
            var count = c.Execute("UPDATE generated_issue SET released = 1 WHERE released = 0 AND visible_utc <= @now", ("@now", now));
            foreach (var (id, from, utc) in c.Query("SELECT id, visible_from, visible_utc FROM generated_issue WHERE released = 0", r => (r.GetInt64(0), r.GetString(1), r.GetInt64(2))))
            {
                var moment = EditionSchedule.ToUtc(EditionSchedule.ParseMoment(from), zone).ToUnixTimeMilliseconds();
                if (moment != utc)
                {
                    count += c.Execute("UPDATE generated_issue SET visible_utc = @utc WHERE id = @id", ("@utc", moment), ("@id", id));
                }
            }

            return count > 0;
        }, cancellationToken).ConfigureAwait(false);
        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Writes the editions of a list in one transaction: an interrupted run leaves nothing of them.
    /// </summary>
    /// <param name="chosen">
    /// The editions of one list and one day: one, or one for each mix.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <param name="replace">
    /// Whether the edition of this day gives way to the new one, unless that one is empty. A mix that was not made again stays, with its number.
    /// </param>
    /// <param name="published">
    /// Gets the numbers of the editions written, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the list already has an edition of this day or a later one, and it is no provisional one that still
    /// waits for its hour; also when too few of the chosen tracks are still there.
    /// </returns>
    internal async Task<bool> PublishAsync(IReadOnlyList<EditionDraft> chosen, CancellationToken cancellationToken = default, bool replace = false,
        ICollection<long>? published = null)
    {
        if (chosen.Count == 0)
        {
            return false;
        }

        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var issues = new List<long>();
        var written = await writer.ExecuteAsync(c =>
        {
            issues.Clear();
            var drafts = Present(c, chosen);
            if (drafts.Length == 0)
            {
                return false;
            }

            string? replaced = null;
            var (list, at) = (drafts[0].List, drafts[0].At);
            if (replace)
            {
                // Nothing to show is no reason to take away what is there.
                if (drafts.All(d => d.Rows.Count == 0) && HasEdition(c, list, at))
                {
                    return false;
                }

                var day = EditionSchedule.Key(list, at);
                replaced = list == EditionCatalog.Mix ? Recordings(c, day) : null;

                // The line of a day without mixes has the number 0.
                foreach (var slot in drafts.Select(d => d.Slot).Append(0).Distinct())
                {
                    RemovePlaylists(c, c.Query("SELECT id, playlist_id FROM generated_issue WHERE generator = @list AND issue_date = @day AND slot = @slot AND playlist_id IS NOT NULL",
                        r => (r.GetInt64(0), r.GetInt64(1)), ("@list", list.Generator), ("@day", day), ("@slot", slot)));
                    c.Execute("DELETE FROM generated_issue WHERE generator = @list AND issue_date = @day AND slot = @slot", ("@list", list.Generator), ("@day", day), ("@slot", slot));
                }
            }
            else if (HasEdition(c, list, at))
            {
                if (drafts.Any(d => d.Provisional) || Waiting(c, list, at) is not { } waiting)
                {
                    return false;
                }

                RemovePlaylists(c, c.Query("SELECT id, playlist_id FROM generated_issue WHERE id = @id AND playlist_id IS NOT NULL", r => (r.GetInt64(0), r.GetInt64(1)), ("@id", waiting)));
                c.Execute("DELETE FROM generated_issue WHERE id = @id", ("@id", waiting));
            }

            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var draft in drafts)
            {
                issues.Add(Write(c, draft, now));
            }

            if (replace)
            {
                // Also the mixes that stay: together with the new ones they are another run than the one that came from a paired device.
                c.Execute("UPDATE generated_issue SET remade = 1, made = NULL WHERE generator = @list AND issue_date = @day",
                    ("@list", list.Generator), ("@day", EditionSchedule.Key(list, at)));
            }

            if (replaced is not null)
            {
                c.Execute("UPDATE generated_issue SET replaced_json = @replaced WHERE id = @id", ("@replaced", replaced), ("@id", issues[0]));
            }

            if (drafts.Any(d => d.Facet is not null && d.Rows.Count > 0))
            {
                c.Execute("INSERT OR IGNORE INTO taste_state VALUES (@key, @now)", ("@key", FacetMixesKey), ("@now", now));
            }

            Compact(c, list, at);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (written)
        {
            foreach (var issue in issues)
            {
                published?.Add(issue);
            }

            Changed?.Invoke();
        }

        return written;
    }

    /// <summary>
    /// Takes over a run of a list a paired device has made, in the place of the own one of that day.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="day">
    /// The date of the run.
    /// </param>
    /// <param name="chosen">
    /// The editions of the run.
    /// </param>
    /// <param name="made">
    /// Where and when it was made.
    /// </param>
    /// <param name="remade">
    /// Whether the owner had it made anew.
    /// </param>
    /// <param name="seen">
    /// Whether the owner has looked at it.
    /// </param>
    /// <param name="wins">
    /// Tells, while nothing else is written, whether it wins over the run that is here now.
    /// </param>
    /// <returns>
    /// Whether it was taken: not when what is hidden or disliked here leaves too little of it.
    /// </returns>
    internal async Task<bool> TakeAsync(EditionList list, string day, IReadOnlyList<EditionDraft> chosen, string made, bool remade, bool seen, Func<SqliteConnection, bool> wins)
    {
        // Lists are made some hours ahead. One of a day far from now would also push out the ones that are here.
        var local = Local;
        if (chosen.Count == 0 || chosen.Any(d => EditionSchedule.Key(list, d.At) != day) || chosen.All(d => d.Rows.Count == 0) || chosen[0].At > local.AddDays(MaxDaysAhead))
            return false;
        await ReadyAsync(default).ConfigureAwait(false);
        var taken = await writer.ExecuteAsync(c =>
        {
            var drafts = Present(c, chosen);
            if (drafts.Length < chosen.Count || !wins(c))
                return false;
            var former = c.Query("SELECT id, playlist_id FROM generated_issue WHERE generator = @list AND issue_date = @day", r => (Id: r.GetInt64(0), Playlist: r.GetInt64OrNull(1)),
                ("@list", list.Generator), ("@day", day));
            RemovePlaylists(c, former.Where(f => f.Playlist is not null).Select(f => (f.Id, f.Playlist!.Value)));
            c.Execute("DELETE FROM generated_issue WHERE generator = @list AND issue_date = @day", ("@list", list.Generator), ("@day", day));
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var draft in drafts)
            {
                c.Execute("UPDATE generated_issue SET made = @made, remade = @remade, seen_at = @seen WHERE id = @id",
                    ("@made", made), ("@remade", remade), ("@seen", seen ? now : null), ("@id", Write(c, draft, now)));
            }

            Compact(c, list, chosen[0].At < local ? chosen[0].At : local);
            return true;
        }).ConfigureAwait(false);
        if (taken)
            Changed?.Invoke();
        return taken;
    }

    /// <summary>
    /// Marks a run as looked at on a paired device.
    /// </summary>
    /// <param name="generator">
    /// The list.
    /// </param>
    /// <param name="day">
    /// The date of the run.
    /// </param>
    /// <returns>
    /// A task that ends when it is written.
    /// </returns>
    internal async Task SeenAsync(string generator, string day)
    {
        if (await writer.ExecuteAsync(c => c.Execute("UPDATE generated_issue SET seen_at = @now WHERE generator = @list AND issue_date = @day AND seen_at IS NULL AND state = 'ready'",
            ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@list", generator), ("@day", day))).ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }

    // Outlives the editions themselves: they are deleted after a while, and an empty one says nothing to anybody.
    private const string FacetMixesKey = "facet_mixes_at";

    /// <summary>
    /// Whether the owner has had mixes by the sound before.
    /// </summary>
    internal static bool HadFacetMixes(SqliteConnection connection) => connection.Scalar<long?>("SELECT value FROM taste_state WHERE key = @key", ("@key", FacetMixesKey)) is not null;

    /// <summary>
    /// Whether a list has an edition of a day, or of a later one the phone has already seen in another time zone. Of a list with several editions a day a
    /// later one counts only when it is out: the next one is made while this one can still be missing.
    /// </summary>
    internal bool HasEdition(SqliteConnection connection, EditionList list, DateTime at) => connection.Scalar<long>(
        $"SELECT EXISTS (SELECT 1 FROM generated_issue WHERE generator = @list AND (issue_date = @day OR issue_date > @day {(list.Every is null ? "" : "AND " + Visible)}))",
        ("@list", list.Generator), ("@day", EditionSchedule.Key(list, at)), Moment()) != 0;

    /// <summary>
    /// The editions of now, made or not.
    /// </summary>
    internal IReadOnlyList<(EditionList List, DateTime At)> Due()
    {
        var local = Local;
        return [.. EditionCatalog.All.Select(list => (list, EditionSchedule.DueAt(list, local)))];
    }

    /// <summary>
    /// The lists that have no edition of the moment they need now.
    /// </summary>
    /// <param name="ahead">
    /// Whether the editions of the coming morning count as needed once the night has begun.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    internal async Task<IReadOnlyList<(EditionList List, DateTime At)>> MissingAsync(bool ahead, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var local = Local;

        // A list with several editions a day first gets the one that is due: the next one does not stand in for it.
        return await writer.Database.ReadAsync(c => EditionCatalog.All.SelectMany(list => new[]
            {
                (List: list, At: ahead && list.Every is null ? EditionSchedule.TargetAt(list, local) : EditionSchedule.DueAt(list, local)),
                (List: list, At: ahead ? EditionSchedule.TargetAt(list, local) : EditionSchedule.DueAt(list, local)),
            }).Distinct().Where(pair => !HasEdition(c, pair.List, pair.At)).ToArray(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The edition of a list that was made without the data of its day and still waits for its hour.
    /// </summary>
    internal async Task<DateTime?> ProvisionalAsync(EditionList list, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var at = EditionSchedule.TargetAt(list, Local);
        return await writer.Database.ReadAsync(c => Waiting(c, list, at) is null ? (DateTime?)null : at, cancellationToken).ConfigureAwait(false);
    }

    private long? Waiting(SqliteConnection connection, EditionList list, DateTime at) => connection.Scalar<long?>(
        $"SELECT id FROM generated_issue WHERE generator = @list AND issue_date = @day AND provisional = 1 AND NOT {Visible}",
        ("@list", list.Generator), ("@day", EditionSchedule.Key(list, at)), Moment());

    // The moments follow the time zone before anything asks what is out by them.
    private async Task ReadyAsync(CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task done;
        lock (_zoneLock)
        {
            var zone = clock.LocalTimeZone;
            if (_followed is not { } followed || !followed.Zone.Equals(zone) || followed.Done.IsFaulted)
            {
                _followed = followed = (zone, FollowZoneAsync());
            }

            done = followed.Done;
        }

        await done.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static ReleaseOffer ReadOffer(SqliteDataReader r, int at = 0) =>
        new(r.GetInt64(at), r.GetString(at + 1), r.GetString(at + 2), r.GetStringOrNull(at + 3))
        {
            ArtistMbid = r.GetStringOrNull(at + 4),
            ArtistId = r.GetInt64OrNull(at + 5),
            Date = r.GetStringOrNull(at + 6),
            Url = r.GetStringOrNull(at + 7),
            Copy = r.GetStringOrNull(at + 8) is { } copy ? ReadCopy(copy) : null,
            Reason = Explanation.FromJson(r.GetStringOrNull(at + 9)),
            Score = r.GetDouble(at + 10),
            Status = Status(r.GetString(at + 11)),
            JobId = r.GetInt64OrNull(at + 12),
            ExposureId = r.GetInt64OrNull(at + 13),
            OwnedTrackId = r.GetInt64OrNull(at + 14),
        };

    /// <summary>
    /// The columns <see cref="ReadOffer"/> reads, of a table named <c>o</c>.
    /// </summary>
    internal const string OfferColumns =
        "o.id, o.key, o.artist, o.title, o.artist_mbid, o.artist_id, o.release_date, o.url, o.copy_json, o.reason_json, o.score, o.status, o.job_id, o.exposure_id, o.owned_track_id";

    /// <summary>
    /// Writes an offer, or brings a known one up to date; what the owner said about it stays.
    /// </summary>
    internal static long WriteOffer(SqliteConnection connection, string list, ReleaseOffer offer, string? week, int position, long now)
    {
        connection.Execute(
            """
            INSERT INTO release_offer (list, key, kind, artist, artist_mbid, artist_id, title, release_date, url, copy_json, reason_json, score, week, pos, status, created_at)
            VALUES (@list, @key, @kind, @artist, @mbid, @artistId, @title, @date, @url, @copy, @reason, @score, @week, @pos, @status, @now)
            ON CONFLICT (list, key) DO UPDATE SET artist = excluded.artist, artist_id = excluded.artist_id, title = excluded.title, release_date = excluded.release_date,
                url = coalesce(excluded.url, url), copy_json = coalesce(excluded.copy_json, copy_json), reason_json = excluded.reason_json, score = excluded.score,
                week = excluded.week, pos = excluded.pos, exposure_id = CASE WHEN week IS excluded.week THEN exposure_id END, created_at = excluded.created_at,
                status = CASE WHEN status IN ('offered', 'missing') THEN excluded.status ELSE status END
            """,
            ("@list", list), ("@key", offer.Key), ("@kind", offer.Title is null ? "artist" : "release"), ("@artist", offer.Artist), ("@mbid", offer.ArtistMbid),
            ("@artistId", offer.ArtistId), ("@title", offer.Title), ("@date", offer.Date), ("@url", offer.Url),
            ("@copy", offer.Copy is null ? null : JsonSerializer.Serialize(offer.Copy, RecommendationJson.Default.RawResult)), ("@reason", offer.Reason?.ToJson()),
            ("@score", offer.Score), ("@week", week), ("@pos", position), ("@status", Code(offer.Status)), ("@now", now));
        return connection.Scalar<long>("SELECT id FROM release_offer WHERE list = @list AND key = @key", ("@list", list), ("@key", offer.Key));
    }

    internal void NotifyChanged() => Changed?.Invoke();

    private static string Code(OfferStatus status) => status.ToString().ToLowerInvariant();

    private static OfferStatus Status(string code) => Enum.Parse<OfferStatus>(code, ignoreCase: true);

    private static Sources.RawResult? ReadCopy(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, RecommendationJson.Default.RawResult);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // What the mixes of a day hold and what they replaced that day, each recording with whether it opened a mix: the next ones made the same day must not
    // bring it back.
    private static string? Recordings(SqliteConnection connection, string day) => connection.Scalar<string?>(
        """
        WITH issue AS (SELECT id, replaced_json FROM generated_issue WHERE generator = @list AND issue_date = @day)
        SELECT CASE WHEN count(*) > 0 THEN json_group_object(CAST(recording AS TEXT), opened) END FROM (SELECT recording, max(opened) AS opened FROM (
            SELECT coalesce(t.recording_id, m.recording_id) AS recording, m.pos = 0 AS opened FROM issue i JOIN generated_issue_item m ON m.issue_id = i.id
                LEFT JOIN track t ON t.id = m.track_id
            UNION ALL SELECT CAST(r.key AS INTEGER), r.value FROM issue i, json_each(i.replaced_json) r) WHERE recording IS NOT NULL GROUP BY recording)
        """, ("@list", RecommendationSurfaces.Mix), ("@day", day));

    // Between the choice and the writing the owner may hide, exclude or dislike a track, and the night search clears its store: only what Open would
    // show comes out. An edition that has too few without the others is not written: the one before it stays, and the next run chooses again.
    private EditionDraft[] Present(SqliteConnection connection, IReadOnlyList<EditionDraft> drafts)
    {
        var chosen = drafts.SelectMany(d => d.Rows).Select(r => r.Entry.TrackId).OfType<long>().ToHashSet();
        var network = NetworkTrackTable.Read(connection, chosen).ToDictionary(t => t.TrackId);
        var (list, parameters) = Sql.InList(chosen.Concat(network.Values.Select(t => t.OwnedTrackId).OfType<long>()).Where(id => !NetworkTrackIds.IsNetwork(id)).Distinct().ToArray());
        var local = connection.Query($"SELECT track_id FROM v_track_status WHERE status <> 'hidden' AND track_id IN {list}", r => r.GetInt64(0), parameters).ToHashSet();
        var disliked = Dislikes.Tracks(connection);
        var excluded = ExcludedArtists.Tracks(connection);
        var artists = ExcludedArtists.Read(connection);
        return [.. drafts.Select(draft => (Draft: draft, Rows: draft.Rows.Where(r => r.Entry.TrackId is { } id ? Shows(id, OutAt(draft)) : r.Offer is not { } offer || !artists.Has(offer)).ToArray()))
            .Where(d => d.Rows.Length == d.Draft.Rows.Count || d.Rows.Length >= (d.Draft.List == EditionCatalog.Mix ? EditionGenerators.MixMinimum : 1))
            .Select(d => d.Draft with { Rows = d.Rows })];

        bool Shows(long id, long outAt) => !(disliked.TryGetValue(id, out var said) && said < outAt) && !(excluded.TryGetValue(id, out said) && said < outAt) &&
            (!NetworkTrackIds.IsNetwork(id) ? local.Contains(id) : network.TryGetValue(id, out var track) && (track.OwnedTrackId is { } own ? local.Contains(own) : !track.Refused));
    }

    private long OutAt(EditionDraft draft) => EditionSchedule.ToUtc(draft.At, clock.LocalTimeZone).ToUnixTimeMilliseconds();

    // The number of the edition.
    private long Write(SqliteConnection connection, EditionDraft draft, long now)
    {
        var visible = draft.At;
        long? playlist = null;
        if (draft.Rows.Any(r => r.Offer is null))
        {
            // A mix is stored by its slot; MixPlaylistNames calls it by the number it has when it is shown.
            var name = new Edition(0, draft.List, draft.Slot, draft.Day, []) { Subtitle = draft.Subtitle }.Title;
            playlist = connection.Insert(
                "INSERT INTO playlist (name, name_norm, kind, source, created_at, modified_at) VALUES (@name, @norm, 'generated', @source, @now, @now)",
                ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@source", draft.List.Generator), ("@now", now));
        }

        var issue = connection.Insert(
            """
            INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, provisional, state, hint, playlist_id, subtitle, artists_json, cold_start, created_at,
                facet_model, facet_f16, first_by_sound, family)
            VALUES (@list, @slot, @day, @from, @utc, @provisional, @state, @hint, @playlist, @subtitle, @artists, @cold, @now, @model, @center, @first, @family)
            """,
            ("@list", draft.List.Generator), ("@slot", draft.Slot), ("@day", EditionSchedule.Key(draft.List, visible)), ("@from", EditionSchedule.Format(visible)),
            ("@utc", OutAt(draft)), ("@provisional", draft.Provisional), ("@state", draft.Rows.Count > 0 ? "ready" : "empty"),
            ("@hint", draft.Rows.Count > 0 ? null : (draft.Hint ?? EditionHint.NotReady).ToString()), ("@playlist", playlist), ("@subtitle", draft.Subtitle),
            ("@artists", JsonSerializer.Serialize(draft.Artists.ToArray(), RecommendationJson.Default.Int64Array)), ("@cold", draft.ColdStart), ("@now", now),
            ("@model", draft.Facet?.Model), ("@center", draft.Facet is { } facet ? Analysis.Sound.SoundMath.Pack(facet.Center) : null), ("@first", draft.FirstBySound),
            ("@family", GenreFamilies.Code(draft.Family)));
        var network = NetworkTrackTable.Read(connection, draft.Rows.Select(r => r.Entry.TrackId ?? 0)).ToDictionary(t => t.TrackId);
        NetworkTrackTable.Offered(connection, network.Keys, now);
        for (var i = 0; i < draft.Rows.Count; i++)
        {
            var row = draft.Rows[i];
            if (row.Entry.TrackId is { } number && NetworkTrackIds.IsNetwork(number))
            {
                // Without an address: the stream is found when the row plays. The playlist of the edition holds only tracks of the library.
                var track = network[number];
                connection.Execute(
                    """
                    INSERT INTO generated_issue_item (issue_id, pos, recording_id, network_track_id, network_json, reason_json, score_json)
                    VALUES (@issue, @pos, @recording, @id, @snapshot, @reason, @score)
                    """,
                    ("@issue", issue), ("@pos", i), ("@recording", number), ("@id", track.Id),
                    ("@snapshot", JsonSerializer.Serialize(new NetworkSnapshot(track.Artist, track.Title, track.DurationMs), RecommendationJson.Default.NetworkSnapshot)),
                    ("@reason", row.Entry.Reason?.ToJson()), ("@score", row.Entry.ScoreJson()));
                continue;
            }

            var offer = row.Offer is { } outside ? WriteOffer(connection, draft.List.Generator, outside, null, i, now) : (long?)null;
            connection.Execute("INSERT INTO generated_issue_item (issue_id, pos, track_id, recording_id, offer_id, reason_json, offer_json) VALUES (@issue, @pos, @track, @recording, @offer, @reason, @snapshot)",
                ("@issue", issue), ("@pos", i), ("@track", row.Entry.TrackId), ("@recording", offer is null ? row.RecordingId : null), ("@offer", offer),
                ("@reason", row.Entry.Reason?.ToJson()),
                ("@snapshot", row.Offer is null ? null : JsonSerializer.Serialize(new OfferSnapshot(row.Offer.Artist, row.Offer.Title, row.Offer.Date), RecommendationJson.Default.OfferSnapshot)));
            if (offer is null)
            {
                connection.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id, added_at, reason_json, score_json) VALUES (@playlist, @pos, @track, @now, @reason, @score)",
                    ("@playlist", playlist), ("@pos", i), ("@track", row.Entry.TrackId), ("@now", now), ("@reason", row.Entry.Reason?.ToJson()), ("@score", row.Entry.ScoreJson()));
            }
        }

        return issue;
    }

    // Older editions stay as their tracks and reasons: they feed the rule of four weeks and «Прошлый выпуск».
    private static void Compact(SqliteConnection connection, EditionList list, DateTime at)
    {
        var old = connection.Query(
            """
            SELECT i.id, i.playlist_id FROM generated_issue i JOIN playlist p ON p.id = i.playlist_id AND p.kind = 'generated' AND p.created_at = i.created_at
            WHERE i.generator = @list AND (SELECT count(*) FROM generated_issue n WHERE n.generator = i.generator AND n.slot = i.slot AND n.playlist_id IS NOT NULL
                AND n.issue_date > i.issue_date) >= @kept
            """,
            r => (Issue: r.GetInt64(0), Playlist: r.GetInt64(1)), ("@list", list.Generator), ("@kept", KeptPlaylists));
        RemovePlaylists(connection, old);
        connection.Execute("DELETE FROM generated_issue WHERE generator = @list AND issue_date < @day",
            ("@list", list.Generator), ("@day", EditionSchedule.Key(list, at.AddDays(list.Every is null ? -KeptDays : -KeptSlotDays))));
    }

    private static void RemovePlaylists(SqliteConnection connection, IEnumerable<(long Issue, long Playlist)> editions)
    {
        foreach (var (issue, playlist) in editions)
        {
            connection.Execute("UPDATE generated_issue SET playlist_id = NULL WHERE id = @id", ("@id", issue));
            connection.Execute("DELETE FROM playlist_item WHERE playlist_id = @id", ("@id", playlist));
            connection.Execute("DELETE FROM playlist WHERE id = @id", ("@id", playlist));
        }
    }

    private static long? Previous(SqliteConnection connection, long issueId) => connection.Scalar<long?>(
        $"""
        SELECT p.id FROM generated_issue i JOIN generated_issue p ON p.generator = i.generator AND p.slot = i.slot AND p.issue_date < i.issue_date AND p.state = 'ready'
            AND p.family IS i.family AND {Counts("p")}
        WHERE i.id = @id ORDER BY p.issue_date DESC LIMIT 1
        """, ("@id", issueId));

    // A mix made before the families stands for its number only until the first mix with a family is out: then its number may belong to another kind of
    // music. A run saved ahead of its hour leaves the mixes before it on Home until then.
    private static string OfFamily(string issue) =>
        $"({issue}.slot = 0 OR {issue}.family IS NOT NULL OR NOT EXISTS (SELECT 1 FROM generated_issue f WHERE f.generator = {issue}.generator AND f.family IS NOT NULL "
        + "AND (f.released = 1 OR f.visible_from <= @local)))";

    // A mix shorter than the shortest one, made before the rule, is no edition of its number.
    private static string Counts(string issue) =>
        $"({issue}.generator <> '{RecommendationSurfaces.Mix}' OR {issue}.state <> 'ready' OR (SELECT count(*) FROM generated_issue_item m WHERE m.issue_id = {issue}.id) >= {EditionGenerators.MixMinimum})";

    // «Out» is by the clock on the wall; an edition that was out before a flight to the west stays out.
    private const string Visible = "(released = 1 OR visible_from <= @local)";

    private (string, object?) Moment() => ("@local", EditionSchedule.Format(Local));

    private long? LastReady(SqliteConnection connection, EditionList list, int slot) => connection.Scalar<long?>(
        $"SELECT id FROM generated_issue i WHERE generator = @list AND slot = @slot AND state = 'ready' AND {Visible} AND {Counts("i")} AND {OfFamily("i")} ORDER BY issue_date DESC LIMIT 1",
        [("@list", list.Generator), ("@slot", slot), Moment()]);

    // The visible editions of a list, each with its place among the editions of its slot.
    private static string Ranked(string columns) =>
        $"""
        WITH issues AS (
            SELECT id, slot, issue_date, state, hint, subtitle, cold_start, seen_at, first_by_sound, artists_json, {Counts("i")} AS counts, max(issue_date) OVER () AS last_run
            FROM generated_issue i WHERE generator = @list AND {Visible} AND {OfFamily("i")}
        ),
        visible_issues AS (
            SELECT *, state = 'ready' AND counts OR hint IS '{nameof(EditionHint.NoSoundOfWeek)}' AS eligible,
                max(issue_date) OVER (PARTITION BY slot) AS slot_run
            FROM issues
        ),
        ranked_issues AS (
            SELECT *, row_number() OVER (PARTITION BY slot ORDER BY eligible DESC, issue_date DESC) AS slot_rank FROM visible_issues
        )
        SELECT {columns} FROM ranked_issues
        """;

    // A mix is shown by its last edition of at least the shortest length, of the latest run or while it is kept: on Home, on the list page
    // and in the numbers the mixes are called by alike.
    private static string ShownMix(EditionList list, DateTime local) =>
        $"slot > 0 AND slot_rank = 1 AND eligible AND state = 'ready' AND (issue_date = last_run OR issue_date >= '{EditionSchedule.Key(list, local.AddDays(-KeptSlotDays))}')";

    /// <summary>
    /// Reads the numbers the mixes are called by: the slots of the mixes shown at a moment, by the rule of <see cref="HomeAsync"/>.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="local">
    /// The time by the clock of the phone.
    /// </param>
    /// <returns>
    /// The numbers.
    /// </returns>
    internal static MixNumbers ReadNumbers(SqliteConnection connection, DateTime local) => new(connection.Query(
        $"{Ranked("slot")} WHERE {ShownMix(EditionCatalog.Mix, local)} ORDER BY slot", r => r.GetInt32(0),
        [("@list", EditionCatalog.Mix.Generator), ("@local", EditionSchedule.Format(local))]));

    /// <summary>
    /// The names of the playlists of mixes by the numbers the mixes are called by now: a playlist is stored with the number of its slot.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="playlists">
    /// Playlists of any kind.
    /// </param>
    /// <param name="local">
    /// The time by the clock of the phone.
    /// </param>
    /// <returns>
    /// The name of each of them that belongs to an edition of a mix.
    /// </returns>
    internal static IReadOnlyDictionary<long, string> MixPlaylistNames(SqliteConnection connection, IReadOnlyList<long> playlists, DateTime local)
    {
        if (playlists.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        var (ids, parameters) = Sql.InList(playlists);
        var slots = connection.Query(
            $"""
            SELECT p.id, g.slot FROM generated_issue g JOIN playlist p ON p.id = g.playlist_id AND p.kind = 'generated' AND p.created_at = g.created_at
            WHERE g.generator = '{RecommendationSurfaces.Mix}' AND g.slot > 0 AND p.id IN {ids}
            """, r => (Id: r.GetInt64(0), Slot: r.GetInt32(1)), parameters);
        if (slots.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        var numbers = ReadNumbers(connection, local);
        return slots.ToDictionary(s => s.Id, s => EditionCatalog.Mix.TitleOf(numbers.Of(s.Slot)));
    }

    // Keeps the numbers of a reading of the mixes; one that ends later with older numbers is put right by the next one.
    private void Remember(MixNumbers numbers)
    {
        if (!Interlocked.Exchange(ref _numbers, numbers).Equals(numbers))
        {
            NumbersChanged?.Invoke();
        }
    }

    // The mixes among the states are the ones shown now.
    private IReadOnlyList<EditionState> Shown(IReadOnlyList<EditionState> states)
    {
        if (states.Any(s => s.List == EditionCatalog.Mix))
        {
            Remember(new MixNumbers(states.Where(s => s.List == EditionCatalog.Mix).Select(s => s.Slot)));
        }

        return states;
    }

    private IReadOnlyList<EditionState> States(SqliteConnection connection, EditionList list, bool home = false)
    {
        var local = Local;
        // An empty run or a run with fewer mixes still arrived on time. Home keeps the last
        // playable card of each slot, while the list page shows the actual result of the latest run.
        // A week without an analyzed listen has no mood: the one of an earlier week is behind «Прошлый выпуск».
        var latest = $"slot = 0 AND {(home ? "slot_rank = 1" : "issue_date = last_run")} OR {ShownMix(list, local)}";
        var rows = connection.Query(
            $"{Ranked("id, slot, issue_date, state, hint, subtitle, cold_start, seen_at, last_run, slot_run = last_run, first_by_sound, artists_json")} WHERE {latest} ORDER BY slot",
            r => (Id: r.GetInt64(0), Slot: r.GetInt32(1), At: EditionSchedule.ParseKey(list, r.GetString(2)), Ready: r.GetString(3) == "ready", Hint: r.GetStringOrNull(4),
                Subtitle: r.GetStringOrNull(5), Cold: r.GetBoolean(6), Unseen: r.IsDBNull(7),
                LastRun: EditionSchedule.ParseKey(list, r.GetString(8)), InLastRun: r.GetBoolean(9), First: r.GetBoolean(10), ArtistsJson: r.GetStringOrNull(11)),
            [("@list", list.Generator), ("@local", EditionSchedule.Format(local))]);

        // The line of a run without mixes stands for the mixes only while none of them is shown.
        if (rows.Any(r => r.Slot > 0))
        {
            rows = rows.Where(r => r.Slot > 0).ToList();
        }

        var next = EditionSchedule.NextAt(list, local);
        var nextHour = list.Every is null ? (int?)null : next.Hour;
        if (rows.Count == 0)
        {
            return [new EditionState(list, 0, null, EditionHint.NotReady) { Next = DateOnly.FromDateTime(next), NextHour = nextHour }];
        }

        var due = EditionSchedule.DueAt(list, local);
        var numbers = new MixNumbers(rows.Select(r => r.Slot));
        return rows.Select(row => new EditionState(list, row.Slot, row.Ready ? row.Id : null,
            row.Ready ? null : Enum.TryParse<EditionHint>(row.Hint, out var hint) ? hint : EditionHint.NotReady)
        {
            Number = numbers.Of(row.Slot),
            Delayed = row.InLastRun && row.LastRun < due,
            IsNew = row.Ready && row.Unseen,
            Day = DateOnly.FromDateTime(row.At),
            Hour = list.Every is null ? null : row.At.Hour,
            Next = DateOnly.FromDateTime(next),
            NextHour = nextHour,
            Subtitle = ReadSubtitle(connection, list, row.Subtitle, row.ArtistsJson),
            ColdStart = row.Cold,
            FirstBySound = row.First,
            LastIssueId = row.Ready ? row.Id : LastReady(connection, list, row.Slot),
        }).ToArray();
    }

    private static string? ReadSubtitle(SqliteConnection connection, EditionList list, string? subtitle, string? artistsJson)
    {
        if (list != EditionCatalog.Mix || subtitle is null || subtitle.StartsWith("mix:{", StringComparison.Ordinal) || artistsJson is null)
            return subtitle;

        // Verify the original list against the saved artist IDs before interpreting a conjunction inside an artist name.
        var artists = connection.Query(
            """
            SELECT a.name FROM json_each(CASE WHEN json_valid(@artists) THEN @artists ELSE '[]' END) ids
            LEFT JOIN artist a ON a.id = ids.value
            ORDER BY ids.key LIMIT 3
            """, row => row.GetStringOrNull(0), ("@artists", artistsJson));
        return artists.Any(name => name is null) ? subtitle
            : MixSubtitle.Recover(subtitle, artists.OfType<string>().ToArray())?.Save() ?? subtitle;
    }

    private static Edition? Open(SqliteConnection connection, long issueId)
    {
        var head = connection.Query(
            """
            SELECT i.generator, i.slot, i.issue_date, i.subtitle, i.cold_start, p.id, i.first_by_sound, i.artists_json, i.visible_utc FROM generated_issue i
            LEFT JOIN playlist p ON p.id = i.playlist_id AND p.kind = 'generated' AND p.created_at = i.created_at WHERE i.id = @id AND i.state = 'ready'
            """,
            r => (Generator: r.GetString(0), Slot: r.GetInt32(1), Day: r.GetString(2), Subtitle: r.GetStringOrNull(3), Cold: r.GetBoolean(4), Playlist: r.GetInt64OrNull(5),
                First: r.GetBoolean(6), ArtistsJson: r.GetStringOrNull(7), OutAt: r.GetInt64(8)), ("@id", issueId));
        if (head.Count == 0 || EditionCatalog.Find(head[0].Generator) is not { } list)
        {
            return null;
        }

        var items = connection.Query(
            $"""
            SELECT i.pos, coalesce(i.track_id, n.owned_track_id), i.reason_json, i.offer_id, i.offer_json, {OfferColumns}, i.network_track_id, i.network_json, -n.num, coalesce(n.refused, 0) FROM generated_issue_item i
            LEFT JOIN release_offer o ON o.id = i.offer_id LEFT JOIN network_track n ON n.id = i.network_track_id
            WHERE i.issue_id = @id ORDER BY i.pos
            """,
            r => (Position: r.GetInt32(0), Track: r.GetInt64OrNull(1), Reason: Explanation.FromJson(r.GetStringOrNull(2)),
                Offer: r.IsDBNull(3) || r.IsDBNull(5) ? null : AsItCameOut(ReadOffer(r, 5), r.GetStringOrNull(4)),
                Network: r.GetStringOrNull(20), Shown: r.GetStringOrNull(21), Number: r.GetInt64OrNull(22), Never: r.GetBoolean(23)), ("@id", issueId));
        var rows = new List<EditionRow>(items.Count);
        foreach (var item in items)
        {
            // A release that was downloaded since stands here with its track, while the collection has it.
            if ((item.Track ?? item.Offer?.OwnedTrackId) is { } id && Track(connection, id, item.Position, item.Reason) is { } row)
            {
                rows.Add(row);
            }
            else if (item is { Network: not null, Never: true })
            {
                // «Никогда» takes the row out of the editions that are out already too.
                continue;
            }
            else if (item is { Network: { } stream, Shown: { } json, Number: { } number, Track: null } && JsonSerializer.Deserialize(json, RecommendationJson.Default.NetworkSnapshot) is { } shown)
            {
                rows.Add(new EditionRow(item.Position, number, null, item.Reason)
                {
                    NetworkId = stream, Playable = true, Title = shown.Title, Artist = shown.Artist, DurationMs = shown.DurationMs,
                    Cover = NetworkTrackTable.Read(connection, [number]).Select(NetworkCovers.KeyOf).FirstOrDefault(),
                });
            }
            else if (item.Offer is { } offer)
            {
                rows.Add(new EditionRow(item.Position, null, offer with { Reason = item.Reason }, item.Reason) { Title = offer.Title ?? offer.Artist, Artist = offer.Artist });
            }
        }

        // What was disliked or excluded before the edition came out is not offered in it: a mix of the morning may have been made before the answer.
        var disliked = Dislikes.Tracks(connection);
        if (disliked.Count > 0)
        {
            rows = [.. rows.Where(row => row.TrackId is not { } id || !disliked.TryGetValue(id, out var said) || said >= head[0].OutAt)
                .Select(row => row.TrackId is { } id && disliked.ContainsKey(id) ? row with { Disliked = true } : row)];
        }

        var artists = ExcludedArtists.Read(connection);
        if (!artists.IsEmpty)
        {
            var excluded = ExcludedArtists.Tracks(connection);
            long? ExcludedAt(EditionRow row) => row.TrackId is { } id ? excluded.TryGetValue(id, out var at) ? at : null
                : row.Offer is { } offer ? artists.Of(offer).Select(artist => (long?)artist.At).Min() : null;
            rows = [.. rows.Select(row => (Row: row, At: ExcludedAt(row))).Where(r => r.At is not { } at || at >= head[0].OutAt)
                .Select(r => r.At is null ? r.Row : r.Row with { Excluded = true })];
        }

        var at = EditionSchedule.ParseKey(list, head[0].Day);
        return new Edition(issueId, list, head[0].Slot, DateOnly.FromDateTime(at), rows)
        {
            Hour = list.Every is null ? null : at.Hour,
            Subtitle = ReadSubtitle(connection, list, head[0].Subtitle, head[0].ArtistsJson),
            ColdStart = head[0].Cold,
            FirstBySound = head[0].First,
            PlaylistId = head[0].Playlist,
            PreviousId = Previous(connection, issueId),
        };
    }

    /// <summary>
    /// The first track of a release the collection has, also a part of it, by the group or by the title.
    /// </summary>
    internal static long? OwnedTrack(SqliteConnection connection, ReleaseOffer offer) => offer.Title is null ? null : connection.Scalar<long?>(
        """
        SELECT t.id FROM v_track_visible t JOIN v_track_playable_file f ON f.track_id = t.id JOIN release r ON r.id = t.release_id
        JOIN artist a ON a.id = r.album_artist_id LEFT JOIN release_group g ON g.id = r.release_group_id
        WHERE g.mbid = @group OR pm_norm(r.title) = pm_norm(@title) AND (a.id = @artistId OR a.mbid = @mbid OR pm_norm(a.name) = pm_norm(@artist))
        ORDER BY coalesce(t.disc_no, 1), t.track_no, t.id LIMIT 1
        """,
        ("@group", offer.ReleaseGroup), ("@title", offer.Title), ("@artistId", offer.ArtistId), ("@mbid", offer.ArtistMbid), ("@artist", offer.Artist));

    // What the row says is of the edition; what happened to the release, and its copy, are of now.
    private static ReleaseOffer AsItCameOut(ReleaseOffer offer, string? snapshot) =>
        snapshot is not null && JsonSerializer.Deserialize(snapshot, RecommendationJson.Default.OfferSnapshot) is { } shown
            ? offer with { Artist = shown.Artist, Title = shown.Title, Date = shown.Date } : offer;

    private static EditionRow? Track(SqliteConnection connection, long trackId, int position, Explanation? reason) => connection.Query(
        """
        SELECT coalesce(t.title_override, c.title), (SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                WHERE ra.recording_id = t.recording_id ORDER BY ra.position)), r.title, coalesce(c.duration_ms, f.duration_ms, 0), w.sha256, s.status
        FROM track t JOIN recording c ON c.id = t.recording_id JOIN v_track_status s ON s.track_id = t.id LEFT JOIN release r ON r.id = t.release_id
        LEFT JOIN file f ON f.id = (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id) LEFT JOIN artwork w ON w.id = coalesce(f.artwork_id, r.artwork_id)
        WHERE t.id = @id AND s.status <> 'hidden'
        """,
        r => new EditionRow(position, trackId, null, reason)
        {
            Title = r.GetString(0), Artist = r.GetStringOrNull(1) ?? string.Empty, Album = r.GetStringOrNull(2), DurationMs = r.GetInt64(3), Cover = r.GetStringOrNull(4),
            Playable = r.GetString(5) == "visible",
        }, ("@id", trackId)).FirstOrDefault();
}
