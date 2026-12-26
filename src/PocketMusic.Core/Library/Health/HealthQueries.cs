using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Worker;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The categories of «Здоровье библиотеки» as queries of the library database on a reading connection: no table
/// of results is kept, so a fix shows in the counts as soon as it is committed.
/// </summary>
public sealed class HealthQueries(LibraryDatabase database, QualitySettings? quality = null, IHeavyQueries? heavy = null)
{
    private readonly IHeavyQueries _heavy = heavy ?? new LocalHeavyQueries(database, NullLogger.Instance);

    /// <summary>
    /// The categories that depend on the analysis of the files: they say «проверено N из M» until it is complete.
    /// </summary>
    public static readonly IReadOnlySet<HealthCategory> AnalysisCategories = new HashSet<HealthCategory>
    {
        HealthCategory.Duplicates, HealthCategory.Broken, HealthCategory.Upscale, HealthCategory.BelowTarget,
    };

    // Visible tracks with their primary file; the artist is the first primary artist of the recording.
    private const string TrackBase =
        """
        FROM v_track_visible t
        JOIN recording rec ON rec.id = t.recording_id
        JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        JOIN file f ON f.id = tf.file_id
        LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra
            WHERE ra.recording_id = rec.id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1)
        """;

    private const string TrackColumns = "t.id, coalesce(t.title_override, rec.title), coalesce(ar.name, ''), t.release_id, f.id, f.sha256";

    // «Ниже цели качества» follows «Достаточное качество» of the owner.
    private QualityGoal Goal => quality?.Goal ?? QualityGoal.Standard;

    /// <summary>
    /// Reads the report.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The counts, the size of the library and the analysis progress.
    /// </returns>
    public async Task<HealthReport> ReadReportAsync(CancellationToken token = default)
    {
        var duplicates = await ReadDuplicatesAsync(token).ConfigureAwait(false);
        return await database.ReadAsync(c => ReadReport(c, duplicates), token).ConfigureAwait(false);
    }

    private HealthReport ReadReport(SqliteConnection c, IReadOnlyList<DuplicateGroup> duplicates)
    {
        // The rules over the names of the whole library run once for both the count and the pass.
        var names = TidyNames.Read(c);
        var counts = Enum.GetValues<HealthCategory>().Select(category =>
        {
            var count = category switch
            {
                HealthCategory.UntidyNames => names.Count(name => name.Offered),
                HealthCategory.Duplicates => duplicates.Sum(group => group.Copies.Count),
                _ => Count(c, category, Goal),
            };
            return new HealthCount(category, count, AnalysisCategories.Contains(category),
                category == HealthCategory.NoLyrics ? UncheckedLyrics(c) : 0);
        }).ToList();
        return new HealthReport(counts, Tracks(c), Analysis(c))
        {
            TidyDue = names.Any(name => name.Due) || TidyCovers.Candidates(c).Count > 0 || AlbumRegroups.HasChanged(c),
            Questions = HealthQuestions.Read(c).CountBy(question => question.Category).ToDictionary(),
        };
    }

    /// <summary>
    /// Reads the rows of one category (every category but <see cref="HealthCategory.Duplicates"/>, which has groups).
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The rows.
    /// </returns>
    public Task<IReadOnlyList<HealthItem>> ReadItemsAsync(HealthCategory category, CancellationToken token = default) =>
        database.ReadAsync<IReadOnlyList<HealthItem>>(c => Items(c, category, Goal), token);

    /// <summary>
    /// Reads where the analysis of files is: «Проверить снова» waits while it is not done or failed.
    /// </summary>
    /// <param name="fileIds">
    /// The files.
    /// </param>
    /// <returns>
    /// The state of each file that has a row of the analysis.
    /// </returns>
    public Task<IReadOnlyDictionary<long, string>> ReadAnalysisStatesAsync(IReadOnlyList<long> fileIds) =>
        database.ReadAsync<IReadOnlyDictionary<long, string>>(c => fileIds.Distinct()
            .Select(id => (Id: id, State: c.Scalar<string?>("SELECT state FROM file_analysis WHERE file_id = @f", ("@f", id))))
            .Where(row => row.State is not null)
            .ToDictionary(row => row.Id, row => row.State!));

    /// <summary>
    /// Reads the groups of possible duplicates.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The groups.
    /// </returns>
    public Task<IReadOnlyList<DuplicateGroup>> ReadDuplicatesAsync(CancellationToken token = default) =>
        Task.Run(() => _heavy.FindDuplicates(token).Groups, token);

    /// <summary>
    /// Reads what waits for a decision of the owner.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The questions.
    /// </returns>
    public Task<IReadOnlyList<HealthQuestion>> ReadQuestionsAsync(CancellationToken token = default) => database.ReadAsync(HealthQuestions.Read, token);

    /// <summary>
    /// The query of a search for another copy of a track: its artist and title.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// «Artist Title», or <see langword="null"/> for an unknown track.
    /// </returns>
    public Task<string?> SearchQueryAsync(long trackId) => database.ReadAsync(c => c.Query(
        """
        SELECT trim(CASE WHEN ar.kind = 'unknown' THEN '' ELSE coalesce(ar.name, '') END || ' ' || coalesce(t.title_override, rec.title))
        FROM track t JOIN recording rec ON rec.id = t.recording_id
        LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id = rec.id AND ra.role = 'primary'
            ORDER BY ra.position LIMIT 1)
        WHERE t.id = @t
        """, r => r.GetString(0), ("@t", trackId)).FirstOrDefault());

    /// <summary>
    /// Reads the rows of one category on a connection.
    /// </summary>
    /// <param name="c">
    /// A reading connection.
    /// </param>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// The rows.
    /// </returns>
    internal static List<HealthItem> Items(SqliteConnection c, HealthCategory category, QualityGoal goal = QualityGoal.Standard) => category switch
    {
        HealthCategory.NoTags => NoTags(c),
        HealthCategory.LegacyTags => LegacyTags(c),
        HealthCategory.NoCover => NoCover(c),
        HealthCategory.Broken => Broken(c),
        HealthCategory.Upscale => Upscale(c),
        HealthCategory.BelowTarget => BelowTarget(c, goal),
        HealthCategory.Unsupported => Unsupported(c),
        HealthCategory.NoLyrics => NoLyrics(c),
        HealthCategory.UntidyNames => UntidyNames(c),
        HealthCategory.ScatteredAlbums => Albums(c, HealthCategory.ScatteredAlbums, ScatteredAlbumsSql).Select(row => row.Item).ToList(),
        HealthCategory.AutoFixed => AutoFixed(c),
        _ => [],
    };

    /// <summary>
    /// The count of one category (every one but <see cref="HealthCategory.Duplicates"/>): an aggregate where the category is a query, the rows where they
    /// need the rules of the analysis.
    /// </summary>
    internal static int Count(SqliteConnection c, HealthCategory category, QualityGoal goal = QualityGoal.Standard) => category switch
    {
        HealthCategory.NoTags => CountOf(c, NoTagsSql),
        HealthCategory.LegacyTags => CountOf(c, LegacyTagsSql),
        HealthCategory.NoCover => CountOf(c, NoCoverSql),
        HealthCategory.Broken => CountOf(c, BrokenSql) + CountOf(c, UnreadableSql),
        HealthCategory.NoLyrics => CountOf(c, NoLyricsSql),
        HealthCategory.AutoFixed => CountOf(c, AutoFixedNamesSql) + CountOf(c, AutoFixedCoversSql) + CountOf(c, GatheredAlbumsSql) + CountOf(c, MergedCopiesSql),
        HealthCategory.ScatteredAlbums => CountOf(c, ScatteredAlbumsSql),
        _ => Items(c, category, goal).Count,
    };

    private static int CountOf(SqliteConnection c, string sql) => (int)c.Scalar<long>($"SELECT count(*) FROM ({sql})");

    /// <summary>
    /// The key of «Не показывать для этого файла»: the SHA-256 of the file, or <c>file:&lt;ID&gt;</c> while it is not hashed yet (a trigger
    /// moves it to the SHA-256 once the hash is known).
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string UpscaleKey(HealthItem item) => item.Sha256 ?? "file:" + item.FileId;

    /// <summary>
    /// Tracks whose lyrics were never looked for or are not found: the subjects of «Найти тексты».
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The tracks.
    /// </returns>
    public Task<IReadOnlyList<long>> ReadLyricsSubjectsAsync(CancellationToken token = default) => database.ReadAsync<IReadOnlyList<long>>(c =>
        [.. UncheckedLyricsTracks(c), .. NoLyrics(c).Select(item => item.TrackId!.Value)], token);

    /// <summary>
    /// Counts the tracks whose lyrics were never looked for («Не проверено: N»).
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The count.
    /// </returns>
    public Task<int> CountUncheckedLyricsAsync(CancellationToken token = default) => database.ReadAsync(UncheckedLyrics, token);

    internal static HealthAnalysis Analysis(SqliteConnection c) => c.Query(
        """
        SELECT count(CASE WHEN a.state <> 'pending' THEN 1 END), count(*) FROM file_analysis a
        JOIN file f ON f.id = a.file_id WHERE f.publish_state = 'published'
        """, r => new HealthAnalysis(r.GetInt64(0), r.GetInt64(1))).Single();

    private static long Tracks(SqliteConnection c) => c.Scalar<long>(
        "SELECT count(*) FROM v_track_visible");

    private static HealthItem Track(SqliteDataReader r, HealthCategory category) => new(category, r.GetString(1), r.GetString(2))
    {
        TrackId = r.GetInt64(0), ReleaseId = r.GetInt64OrNull(3), FileId = r.GetInt64(4), Sha256 = r.GetStringOrNull(5),
    };

    private static readonly string NoTagsSql = $"""
        SELECT {TrackColumns},
            CASE WHEN EXISTS (SELECT 1 FROM health_recognize h WHERE h.file_id = f.id) OR e.outcome = 'pending' THEN 'recognizing' ELSE e.outcome END
        {TrackBase}
        LEFT JOIN enrichment_item e ON e.file_id = f.id
        WHERE (f.fact_title = 0 OR (f.facts_read_at IS NOT NULL AND f.fact_artist IS NULL) OR ar.id IS NULL OR ar.kind = 'unknown')
          AND coalesce(e.outcome, '') <> 'found'
        """;

    private static List<HealthItem> NoTags(SqliteConnection c) => c.Query(
        NoTagsSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id",
        r => Track(r, HealthCategory.NoTags) with
        {
            Note = r.GetStringOrNull(6) switch
            {
                "needs_review" => HealthNote.NeedsReview,
                "not_found" => HealthNote.NotRecognized,
                "recognizing" => HealthNote.Recognizing,
                _ => HealthNote.None,
            },
        });

    private static readonly string LegacyTagsSql = $"""
        SELECT {TrackColumns} {TrackBase}
        WHERE f.fact_legacy_tags = 1 AND f.publish_state = 'published'
        """;

    private static List<HealthItem> LegacyTags(SqliteConnection c) => c.Query(
        LegacyTagsSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id",
        r => Track(r, HealthCategory.LegacyTags));

    // The «+» keeps the lookup of an album's tracks on the index of the album: the planner would take the one of the state and read every track
    // of the library for each album.
    private static readonly string NoCoverSql = $"""
        SELECT r.id, r.title, coalesce(ar.name, ''), b.state
        FROM release r
        LEFT JOIN cover_origin o ON o.release_id = r.id
        LEFT JOIN artist ar ON ar.id = r.album_artist_id
        LEFT JOIN health_batch_item b ON b.kind = 'covers' AND b.subject_id = r.id
        WHERE r.hidden_at IS NULL AND {CoverAlbum.NeedsCover}
          AND EXISTS (SELECT 1 FROM track t WHERE t.release_id = r.id AND +t.state = 'active' AND t.hidden_at IS NULL)
        """;

    private static List<HealthItem> NoCover(SqliteConnection c) => c.Query(
        NoCoverSql + " ORDER BY coalesce(ar.name, '') COLLATE NOCASE, r.title COLLATE NOCASE, r.id",
        r => new HealthItem(HealthCategory.NoCover, r.GetString(1), r.GetString(2))
        {
            ReleaseId = r.GetInt64(0),
            Note = r.GetStringOrNull(3) switch
            {
                "failed" => HealthNote.ServiceUnavailable,
                _ => HealthNote.None,
            },
        });

    private static readonly string BrokenSql = $"""
        SELECT {TrackColumns} {TrackBase}
        JOIN file_analysis a ON a.file_id = f.id
        WHERE f.publish_state = 'published' AND a.state = 'failed'
        """;

    // A file of a track that could not be read for a moment stays with its track: it is no broken file to throw away.
    private const string UnreadableSql = "SELECT path FROM scan_skip WHERE code = '" + LibraryCodes.Unreadable + "' AND NOT EXISTS ("
        + HealthFixes.TrackFileSql + "scan_skip.path)";

    // The files the analyzer could not decode, then the files of the collection the scanner could not read (they have no track).
    private static List<HealthItem> Broken(SqliteConnection c) =>
    [
        .. c.Query(BrokenSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id", r => Track(r, HealthCategory.Broken)),
        .. c.Query(UnreadableSql + " ORDER BY path", r => new HealthItem(HealthCategory.Broken, Path.GetFileName(r.GetString(0)), r.GetString(0))
        {
            Path = r.GetString(0),
        }),
    ];

    private static List<HealthItem> Upscale(SqliteConnection c)
    {
        var dismissed = Dismissed(c, "upscale");
        return c.Query(
            $"""
            SELECT {TrackColumns}, a.band_limit_hz, f.codec, coalesce(a.effective_bitrate_kbps, a.nominal_bitrate_kbps, f.bitrate), f.sample_rate
            {TrackBase}
            JOIN file_analysis a ON a.file_id = f.id
            WHERE f.publish_state = 'published' AND a.state = 'done' AND a.band_limit_hz IS NOT NULL
            ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id
            """,
            r => (Item: Track(r, HealthCategory.Upscale) with { CutoffHz = r.GetInt32(6) }, Codec: r.GetString(7),
                Bitrate: r.GetInt32OrNull(8), Rate: r.GetInt32OrNull(9)))
            .Where(row => AnalysisTuning.SuspectedUpscale(row.Item.CutoffHz, row.Codec, row.Bitrate, row.Rate)
                && !dismissed.Contains(UpscaleKey(row.Item)) && !dismissed.Contains("file:" + row.Item.FileId))
            .Select(row => row.Item)
            .ToList();
    }

    private static List<HealthItem> BelowTarget(SqliteConnection c, QualityGoal goal) => c.Query(
        $"""
        SELECT {TrackColumns}, f.codec, a.effective_bitrate_kbps, a.bitrate_mode,
            a.transcode_confidence = 'high' AND a.transcode_reference_cutoff_hz IS NOT NULL,
            EXISTS (SELECT 1 FROM clip_counterpart k WHERE k.file_id = f.id AND k.file_sha256 = f.sha256)
        {TrackBase}
        JOIN file_analysis a ON a.file_id = f.id
        WHERE f.publish_state = 'published' AND a.state = 'done'
        ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id
        """,
        r =>
        {
            var facts = new QualityFacts(r.GetString(6), r.IsDBNull(7) ? null : r.GetInt32(7))
            {
                V0 = r.GetStringOrNull(8) == nameof(AudioBitrateMode.LameV0),
                TranscodeConfirmed = !r.IsDBNull(9) && r.GetBoolean(9),
                FromClip = r.GetBoolean(10),
            };
            var state = QualityTarget.Of(facts, goal);
            BelowTargetReason? reason = state == TargetState.Undetermined ? null
                : facts.FromClip ? BelowTargetReason.Clip
                : facts.TranscodeConfirmed ? BelowTargetReason.Transcode
                : state == TargetState.Below ? BelowTargetReason.Bitrate
                : null;
            return Track(r, HealthCategory.BelowTarget) with { Reason = reason, Format = facts.Caption };
        }).Where(item => item.Reason is not null).ToList();

    private static List<HealthItem> Unsupported(SqliteConnection c)
    {
        var dismissed = Dismissed(c, "unsupported");
        return c.Query("SELECT path, container, size FROM unsupported_file ORDER BY path",
                r => new HealthItem(HealthCategory.Unsupported, Path.GetFileName(r.GetString(0)), r.GetString(0))
                {
                    Path = r.GetString(0), Format = UnsupportedFormats.Label(r.GetString(1)), Size = r.GetInt64(2),
                })
            .Where(item => !dismissed.Contains(item.Path!))
            .ToList();
    }

    private static readonly string NoLyricsSql = $"""
        SELECT {TrackColumns} {TrackBase}
        JOIN lyrics l ON l.recording_id = rec.id
        WHERE l.outcome = 'none'
        """;

    private static List<HealthItem> NoLyrics(SqliteConnection c) => c.Query(
        NoLyricsSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id",
        r => Track(r, HealthCategory.NoLyrics) with { Note = HealthNote.NotInLrclib });

    /// <summary>
    /// Tracks whose lyrics were never looked for (or the service did not answer): «Не проверено: N».
    /// </summary>
    internal static int UncheckedLyrics(SqliteConnection c) => (int)c.Scalar<long>(
        $"""
        SELECT count(*) {TrackBase}
        LEFT JOIN lyrics l ON l.recording_id = rec.id
        WHERE (l.recording_id IS NULL OR l.outcome IN ('unchecked', 'unavailable'))
        """);

    /// <summary>
    /// Tracks whose lyrics were never looked for: the subjects of «Найти тексты».
    /// </summary>
    internal static List<long> UncheckedLyricsTracks(SqliteConnection c) => c.Query(
        $"""
        SELECT t.id {TrackBase}
        LEFT JOIN lyrics l ON l.recording_id = rec.id
        WHERE (l.recording_id IS NULL OR l.outcome IN ('unchecked', 'unavailable'))
        ORDER BY t.id
        """, r => r.GetInt64(0));

    // The tracks the tidy pass did not tidy by itself: what is not sure, what waits for it, and what it was not allowed to touch yet.
    private static List<HealthItem> UntidyNames(SqliteConnection c) => TidyNames.Read(c)
        .Where(candidate => candidate.Offered)
        .OrderBy(candidate => candidate.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(candidate => candidate.TrackId)
        .Select(candidate => new HealthItem(HealthCategory.UntidyNames, candidate.Title, candidate.Artist)
        {
            TrackId = candidate.TrackId,
            ReleaseId = candidate.ReleaseId,
            FileId = candidate.FileId,
            FixedTitle = candidate.NewTitle,
            FixedArtist = candidate.NewArtist,
            TidyReasons = candidate.Proposal.Reasons,
            Note = candidate.State == TidyState.Waiting ? HealthNote.Recognizing : HealthNote.None,
        })
        .ToList();

    private const string AutoFixedNamesSql =
        """
        SELECT x.file_id, x.before_title, coalesce(t.title_override, rec.title), t.id, t.release_id,
            coalesce((SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE ra.recording_id = rec.id AND ra.role = 'primary'
                AND a.kind <> 'unknown' ORDER BY ra.position LIMIT 1), ''), x.reasons, x.updated_at
        FROM tidy_name x
        JOIN track_file tf ON tf.file_id = x.file_id AND tf.is_primary = 1
        JOIN v_track_visible t ON t.id = tf.track_id
        JOIN recording rec ON rec.id = t.recording_id
        WHERE x.state = 'fixed' AND x.automatic = 1
        """;

    private const string AutoFixedCoversSql =
        """
        SELECT x.release_id, r.title, coalesce(ar.name, ''), x.reason, x.updated_at
        FROM tidy_cover x JOIN release r ON r.id = x.release_id
        LEFT JOIN artist ar ON ar.id = r.album_artist_id
        WHERE x.state = 'fixed' AND r.hidden_at IS NULL
        """;

    // While the copy is in the trash it can be put back.
    private const string MergedCopiesSql =
        """
        SELECT m.id, coalesce(t.title_override, rec.title),
            coalesce((SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE ra.recording_id = rec.id AND ra.role = 'primary'
                AND a.kind <> 'unknown' ORDER BY ra.position LIMIT 1), ''), t.id, t.release_id, m.created_at
        FROM duplicate_merge m JOIN v_track_visible t ON t.id = m.kept_track_id JOIN recording rec ON rec.id = t.recording_id
        WHERE m.automatic = 1 AND m.accepted = 0 AND m.undone_at IS NULL
            AND EXISTS (SELECT 1 FROM duplicate_merge_move v JOIN track o ON o.id = v.ref_a WHERE v.merge_id = m.id AND v.kind = 'trashed' AND o.state = 'trashed')
        """;

    private const string ScatteredAlbumsSql =
        """
        SELECT g.id, coalesce(g.title, ''), coalesce(g.artist, ''), g.matched, g.total, g.updated_at, g.candidates, g.release_id
        FROM album_change g WHERE g.state = 'offer'
        """;

    // Also an album the owner chose the edition of: it is taken back here as well.
    private const string GatheredAlbumsSql =
        """
        SELECT g.id, coalesce(g.title, ''), coalesce(g.artist, ''), g.matched, g.total, g.updated_at, NULL, g.release_id
        FROM album_change g WHERE g.kind = 'regroup' AND g.state = 'done' AND g.decision IS NULL AND g.undo_of IS NULL
        """;

    private static List<(long At, HealthItem Item)> Albums(SqliteConnection c, HealthCategory category, string sql) => c.Query(sql + " ORDER BY g.updated_at DESC, g.id",
        r => (At: r.GetInt64(5), Item: new HealthItem(category, r.GetString(1), r.GetString(2))
        {
            ChangeId = r.GetInt64(0),
            ReleaseId = r.GetInt64OrNull(7),
            Matched = r.GetInt32(3),
            Total = r.GetInt32(4),
            Candidates = r.GetStringOrNull(6),
        }));

    // What the app tidied by itself, the latest first.
    private static List<HealthItem> AutoFixed(SqliteConnection c) =>
    [
        .. c.Query(AutoFixedNamesSql, r => (At: r.GetInt64(7), Item: new HealthItem(HealthCategory.AutoFixed, r.GetString(2), r.GetString(5))
        {
            FileId = r.GetInt64(0),
            BeforeTitle = r.GetStringOrNull(1),
            FixedTitle = r.GetString(2),
            TrackId = r.GetInt64(3),
            ReleaseId = r.GetInt64OrNull(4),
            TidyReasons = (Tags.TidyReason)r.GetInt64(6),
        }))
        .Concat(c.Query(AutoFixedCoversSql, r => (At: r.GetInt64(4), Item: new HealthItem(HealthCategory.AutoFixed, r.GetString(1), r.GetString(2))
        {
            ReleaseId = r.GetInt64(0),
            CoverReason = TidyCovers.Parse(r.GetStringOrNull(3)),
        })))
        .Concat(Albums(c, HealthCategory.AutoFixed, GatheredAlbumsSql))
        .Concat(c.Query(MergedCopiesSql, r => (At: r.GetInt64(5), Item: new HealthItem(HealthCategory.AutoFixed, r.GetString(1), r.GetString(2))
        {
            MergeId = r.GetInt64(0),
            TrackId = r.GetInt64(3),
            ReleaseId = r.GetInt64OrNull(4),
        })))
        .OrderByDescending(row => row.At).ThenBy(row => row.Item.Title, StringComparer.CurrentCultureIgnoreCase)
        .Select(row => row.Item),
    ];

    private static HashSet<string> Dismissed(SqliteConnection c, string kind) =>
        c.Query("SELECT subject_key FROM health_dismissal WHERE kind = @k", r => r.GetString(0), ("@k", kind)).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// The names of the containers the library does not take, as the owner reads them.
/// </summary>
public static class UnsupportedFormats
{
    /// <summary>
    /// Turns the format the sniffer named into a label: «MAC» is APE, «wvpk» WavPack.
    /// </summary>
    /// <param name="format">
    /// The format of <c>unsupported_file.container</c>.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Label(string format) => format switch
    {
        "MAC" => "APE",
        "wvpk" => "WavPack",
        "FORM" => "AIFF",
        "MPCK" => "Musepack",
        _ => format,
    };
}
