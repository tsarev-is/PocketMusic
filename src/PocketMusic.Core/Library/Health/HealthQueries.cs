using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The categories of «Здоровье библиотеки» as queries of the library database on a reading connection: no table
/// of results is kept, so a fix shows in the counts as soon as it is committed.
/// </summary>
public sealed class HealthQueries(LibraryDatabase database)
{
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
        FROM track t
        JOIN recording rec ON rec.id = t.recording_id
        JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        JOIN file f ON f.id = tf.file_id
        LEFT JOIN release r ON r.id = t.release_id
        LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_artist ra
            WHERE ra.recording_id = rec.id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1)
        WHERE t.state = 'active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL
        """;

    private const string TrackColumns = "t.id, coalesce(t.title_override, rec.title), coalesce(ar.name, ''), t.release_id, f.id, f.sha256";

    /// <summary>
    /// Reads the report.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The counts, the size of the library and the analysis progress.
    /// </returns>
    public Task<HealthReport> ReadReportAsync(CancellationToken token = default) => database.ReadAsync(c =>
    {
        var counts = Enum.GetValues<HealthCategory>().Select(category =>
        {
            var count = Count(c, category);
            return new HealthCount(category, count, AnalysisCategories.Contains(category),
                category == HealthCategory.NoLyrics ? UncheckedLyrics(c) : 0);
        }).ToList();
        return new HealthReport(counts, Tracks(c), Analysis(c));
    }, token);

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
        database.ReadAsync<IReadOnlyList<HealthItem>>(c => Items(c, category), token);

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
        database.ReadAsync(DuplicateFinder.Find, token);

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
        LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_artist ra WHERE ra.recording_id = rec.id AND ra.role = 'primary'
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
    internal static List<HealthItem> Items(SqliteConnection c, HealthCategory category) => category switch
    {
        HealthCategory.NoTags => NoTags(c),
        HealthCategory.LegacyTags => LegacyTags(c),
        HealthCategory.NoCover => NoCover(c),
        HealthCategory.Broken => Broken(c),
        HealthCategory.Upscale => Upscale(c),
        HealthCategory.BelowTarget => BelowTarget(c),
        HealthCategory.Unsupported => Unsupported(c),
        HealthCategory.NoLyrics => NoLyrics(c),
        _ => [],
    };

    /// <summary>
    /// The count of one category: an aggregate where the category is a query, the rows where they need the rules of the analysis.
    /// </summary>
    internal static int Count(SqliteConnection c, HealthCategory category) => category switch
    {
        HealthCategory.NoTags => CountOf(c, NoTagsSql),
        HealthCategory.LegacyTags => CountOf(c, LegacyTagsSql),
        HealthCategory.NoCover => CountOf(c, NoCoverSql),
        HealthCategory.Broken => CountOf(c, BrokenSql) + CountOf(c, UnreadableSql),
        HealthCategory.NoLyrics => CountOf(c, NoLyricsSql),
        HealthCategory.Duplicates => DuplicateFinder.Find(c).Sum(group => group.Copies.Count),
        _ => Items(c, category).Count,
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
        "SELECT count(*) FROM track t LEFT JOIN release r ON r.id = t.release_id WHERE t.state = 'active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL");

    private static HealthItem Track(SqliteDataReader r, HealthCategory category) => new(category, r.GetString(1), r.GetString(2))
    {
        TrackId = r.GetInt64(0), ReleaseId = r.GetInt64OrNull(3), FileId = r.GetInt64(4), Sha256 = r.GetStringOrNull(5),
    };

    private static readonly string NoTagsSql = $"""
        SELECT {TrackColumns},
            CASE WHEN EXISTS (SELECT 1 FROM health_recognize h WHERE h.file_id = f.id) OR e.outcome = 'pending' THEN 'recognizing' ELSE e.outcome END {TrackBase}
          AND (f.fact_title = 0 OR (f.facts_read_at IS NOT NULL AND f.fact_artist IS NULL) OR ar.id IS NULL OR ar.kind = 'unknown')
          AND coalesce(e.outcome, '') <> 'found'
        """.Replace("LEFT JOIN release r", "LEFT JOIN enrichment_item e ON e.file_id = f.id LEFT JOIN release r", StringComparison.Ordinal);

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
          AND f.fact_legacy_tags = 1 AND f.publish_state = 'published'
        """;

    private static List<HealthItem> LegacyTags(SqliteConnection c) => c.Query(
        LegacyTagsSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id",
        r => Track(r, HealthCategory.LegacyTags));

    private static readonly string NoCoverSql = $"""
        SELECT r.id, r.title, coalesce(ar.name, ''), b.state
        FROM release r
        LEFT JOIN cover_origin o ON o.release_id = r.id
        LEFT JOIN artist ar ON ar.id = r.album_artist_id
        LEFT JOIN health_batch_item b ON b.kind = 'covers' AND b.subject_id = r.id
        WHERE r.hidden_at IS NULL AND {CoverAlbum.NeedsCover}
          AND EXISTS (SELECT 1 FROM track t WHERE t.release_id = r.id AND t.state = 'active' AND t.hidden_at IS NULL)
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
        SELECT {TrackColumns} {TrackBase.Replace("LEFT JOIN release r", "JOIN file_analysis a ON a.file_id = f.id LEFT JOIN release r", StringComparison.Ordinal)}
          AND f.publish_state = 'published' AND a.state = 'failed'
        """;

    private const string UnreadableSql = "SELECT path FROM scan_skip WHERE code = '" + LibraryCodes.Unreadable + "'";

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
            {TrackBase.Replace("LEFT JOIN release r", "JOIN file_analysis a ON a.file_id = f.id LEFT JOIN release r", StringComparison.Ordinal)}
              AND f.publish_state = 'published' AND a.state = 'done' AND a.band_limit_hz IS NOT NULL
            ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id
            """,
            r => (Item: Track(r, HealthCategory.Upscale) with { CutoffHz = r.GetInt32(6) }, Codec: r.GetString(7),
                Bitrate: r.GetInt32OrNull(8), Rate: r.GetInt32OrNull(9)))
            .Where(row => AnalysisTuning.SuspectedUpscale(row.Item.CutoffHz, row.Codec, row.Bitrate, row.Rate)
                && !dismissed.Contains(UpscaleKey(row.Item)) && !dismissed.Contains("file:" + row.Item.FileId))
            .Select(row => row.Item)
            .ToList();
    }

    private static List<HealthItem> BelowTarget(SqliteConnection c) => c.Query(
        $"""
        SELECT {TrackColumns}, f.codec, a.effective_bitrate_kbps, a.bitrate_mode,
            a.transcode_confidence = 'high' AND a.transcode_reference_cutoff_hz IS NOT NULL,
            EXISTS (SELECT 1 FROM clip_counterpart k WHERE k.file_id = f.id AND k.file_sha256 = f.sha256)
        {TrackBase.Replace("LEFT JOIN release r", "JOIN file_analysis a ON a.file_id = f.id LEFT JOIN release r", StringComparison.Ordinal)}
          AND f.publish_state = 'published' AND a.state = 'done'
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
            var state = QualityTarget.Of(facts);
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
        SELECT {TrackColumns} {TrackBase.Replace("LEFT JOIN release r", "JOIN lyrics l ON l.recording_id = rec.id LEFT JOIN release r", StringComparison.Ordinal)}
          AND l.outcome = 'none'
        """;

    private static List<HealthItem> NoLyrics(SqliteConnection c) => c.Query(
        NoLyricsSql + " ORDER BY coalesce(t.title_override, rec.title) COLLATE NOCASE, t.id",
        r => Track(r, HealthCategory.NoLyrics) with { Note = HealthNote.NotInLrclib });

    /// <summary>
    /// Tracks whose lyrics were never looked for (or the service did not answer): «Не проверено: N».
    /// </summary>
    internal static int UncheckedLyrics(SqliteConnection c) => (int)c.Scalar<long>(
        $"""
        SELECT count(*) {TrackBase.Replace("LEFT JOIN release r", "LEFT JOIN lyrics l ON l.recording_id = rec.id LEFT JOIN release r", StringComparison.Ordinal)}
          AND (l.recording_id IS NULL OR l.outcome IN ('unchecked', 'unavailable'))
        """);

    /// <summary>
    /// Tracks whose lyrics were never looked for: the subjects of «Найти тексты».
    /// </summary>
    internal static List<long> UncheckedLyricsTracks(SqliteConnection c) => c.Query(
        $"""
        SELECT t.id {TrackBase.Replace("LEFT JOIN release r", "LEFT JOIN lyrics l ON l.recording_id = rec.id LEFT JOIN release r", StringComparison.Ordinal)}
          AND (l.recording_id IS NULL OR l.outcome IN ('unchecked', 'unavailable'))
        ORDER BY t.id
        """, r => r.GetInt64(0));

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
