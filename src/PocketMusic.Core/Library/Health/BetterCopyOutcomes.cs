using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A copy of «Найти копию лучше» replaced the file of a track, or the copies of an album replaced its files.
/// </summary>
/// <param name="SwapId">
/// The replacement in the journal: «Отменить» undoes it.
/// </param>
/// <param name="Album">
/// Whether a whole album was replaced («Альбом заменён»).
/// </param>
public sealed record CopyReplaced(long SwapId, bool Album)
{
    /// <summary>
    /// How many tracks of the album got a new file: those the check was not sure of kept theirs.
    /// </summary>
    public int Tracks { get; init; }
}

/// <summary>
/// A copy the owner pressed for did not take the place of the file of a track.
/// </summary>
/// <param name="Title">
/// The title of the track.
/// </param>
/// <param name="Reason">
/// Why: it waits for the owner's answer, is another recording, or its quality was not confirmed.
/// </param>
public sealed record CopyNotReplaced(string Title, DownloadReason Reason);

/// <summary>
/// What happens to a copy of «Найти копию лучше» after its download: the quality the source declared is confirmed on the downloaded file («Качество не
/// подтвердилось» refuses it without a question), the track of an album waits for the others, and every refusal of the check or of the
/// owner («Оставить как есть») is remembered for the version of the file the candidate was meant for.
/// </summary>
public sealed class BetterCopyOutcomes : IReplacementCandidates
{
    private readonly LibraryDbWriter _writer;
    private readonly FileSwapService _swaps;
    private readonly ReplacementRejections _rejections;
    private readonly TagReader _tags;
    private readonly AlbumReplacement _albums;
    private readonly ILogger<BetterCopyOutcomes> _logger;
    private readonly IAudioAnalyzer? _audio;
    private readonly QualitySettings? _quality;
    // The tracks refused in an album whose replacement tells for all of them: a refused track leaves its album before the job ends.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, bool> _ofAlbum = new();

    /// <summary>
    /// Creates the outcomes and follows the journal.
    /// </summary>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="swaps">
    /// The replacement journal.
    /// </param>
    /// <param name="rejections">
    /// The refused candidates.
    /// </param>
    /// <param name="tags">
    /// Reads the downloaded file.
    /// </param>
    /// <param name="albums">
    /// The albums replaced whole.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="audio">
    /// The decoder that measures the effective bitrate of a downloaded copy.
    /// </param>
    /// <param name="quality">
    /// «Достаточное качество», which the measured copy is weighed by.
    /// </param>
    public BetterCopyOutcomes(LibraryDbWriter writer, FileSwapService swaps, ReplacementRejections rejections, TagReader tags,
        AlbumReplacement albums, ILogger<BetterCopyOutcomes> logger, IAudioAnalyzer? audio = null, QualitySettings? quality = null)
    {
        _audio = audio;
        _quality = quality;
        _writer = writer;
        _swaps = swaps;
        _rejections = rejections;
        _tags = tags;
        _albums = albums;
        _logger = logger;
        swaps.DownloadSettled += job => _ = Task.Run(async () =>
        {
            try
            {
                await SettledAsync(job).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Could not follow the outcome of better copy {Job}.", job);
            }
        });
        swaps.Keeping += RecordKept;
        albums.Lost += () => AlbumLost?.Invoke();
        albums.Replaced += (swap, count) => Replaced?.Invoke(new CopyReplaced(swap, true) { Tracks = count });
        // The albums of an earlier start go on: a track staged before the process ended, or an album decided in «Нужна проверка».
        _ = Task.Run(async () =>
        {
            try
            {
                await writer.Ready.ConfigureAwait(false);
                await albums.ReconcileAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Could not go on with the album replacements.");
            }
        });
    }

    /// <summary>
    /// Raised when a copy replaced a file («Копия заменена · Отменить») or an album («Альбом заменён · Отменить»), on any thread.
    /// </summary>
    public event Action<CopyReplaced>? Replaced;

    /// <summary>
    /// Raised when a copy the owner pressed for did not replace the file, on any thread.
    /// </summary>
    public event Action<CopyNotReplaced>? NotReplaced;

    /// <summary>
    /// Raised when no track of the copy of an album could be downloaded («Альбом не заменён: копия не скачалась»), on any thread.
    /// </summary>
    public event Action? AlbumLost;

    /// <summary>
    /// Measures a downloaded copy instead of <see cref="Measure"/>, with whether the name of V0 its source gave counts (tests answer for it).
    /// </summary>
    internal Func<string, bool, QualityFacts?>? Measuring { get; set; }

    /// <inheritdoc />
    public async Task<CandidateGate> BeforeSwapAsync(DownloadJob job, string staged, CancellationToken token)
    {
        var row = await ReadAsync(job.Id, token).ConfigureAwait(false);
        if (row is null || job.Replacement is not { } target)
        {
            return CandidateGate.Go;
        }

        var current = await _writer.Database.ReadAsync(c => BetterCopySearch.ReadTrack(c, target.TrackId), token).ConfigureAwait(false);
        if (current is null)
        {
            // The track is gone: the journal refuses the candidate against the version it expects.
            return CandidateGate.Go;
        }

        // Every file is measured, a track of an album too: a copy whose quality cannot be measured is not confirmed either.
        QualityFacts? measured;
        try
        {
            // Nobody chose a copy of «Заменять автоматически»: only the header of its encoder tells V0, not what its source called it.
            var namedV0 = row.Declared.V0 && !job.AutoReplace;
            // The copy check follows at once, except for a track of an album, which waits for the others: only the work without a press goes
            // through such an album in one go. Then the sound decoded here serves the check too.
            var checkFollows = row.Album is null || FileSwapService.AttendedGuard is not null;
            bool? chosen = checkFollows ? job.IsChosenCopy : null;
            measured = Measuring is { } measuring ? measuring(staged, namedV0) : Measure(staged, token, namedV0, chosen);
        }
        catch (InvalidDataException exception) when (DecodeInterruptedException.Is(exception))
        {
            // The process ended while it measured this copy: not measured is not «Качество не подтвердилось». The copy waits for «Повторить».
            _logger.LogWarning("Better copy {Job} is held back: the app closed while it was measured.", job.Id);
            return CandidateGate.Interrupted;
        }

        if (measured is not null && !Replacement.Confirm(current.Quality, row.Declared, measured, _quality?.Goal ?? QualityGoal.Standard).Rejected)
        {
            return row.Album is { } album
                ? await _albums.HoldAsync(album, job, staged, token).ConfigureAwait(false) ? CandidateGate.Held : CandidateGate.Go
                : CandidateGate.Go;
        }

        _logger.LogInformation("Better copy {Job} declared {Declared} but measured {Measured}.", job.Id, row.Declared.Caption,
            measured?.Caption ?? "nothing");
        await _rejections.RecordAsync(row.Candidate, target.TrackId, target.Expected, RejectionReason.NotConfirmed, BetterCopySearch.VerifierVersion)
            .ConfigureAwait(false);
        if (row.Album is { } refused)
        {
            // The other tracks of the album go on.
            if (job.IsChosenCopy)
                _ofAlbum[job.Id] = true;
            await _albums.RefuseAsync(refused, job.Id, token).ConfigureAwait(false);
        }

        return CandidateGate.NotConfirmed;
    }

    /// <inheritdoc />
    public Task<FileSwapCandidate> DescribeAsync(DownloadJob job, FileSwapCandidate candidate, CancellationToken token) =>
        _writer.Database.ReadAsync(c => BetterCopySearch.WithSource(c, job.Id, candidate), token);

    /// <inheritdoc />
    public async Task RejectedAsync(DownloadJob job, CancellationToken token)
    {
        if (job.Replacement is { } target && await ReadAsync(job.Id, token).ConfigureAwait(false) is { } row)
        {
            await _rejections.RecordAsync(row.Candidate, target.TrackId, target.Expected, RejectionReason.DifferentRecording,
                BetterCopySearch.VerifierVersion).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task NotReplacedAsync(DownloadJob job, DownloadReason reason, CancellationToken token)
    {
        // A track of an album is told with the album.
        if (_ofAlbum.TryRemove(job.Id, out _) || NotReplaced is not { } told || job.Replacement is not { } target || await ReadAsync(job.Id, token).ConfigureAwait(false) is { Album: not null })
        {
            return;
        }

        if (await _writer.Database.ReadAsync(c => BetterCopySearch.ReadTrack(c, target.TrackId), token).ConfigureAwait(false) is { } track)
        {
            told(new CopyNotReplaced(track.Title, reason));
        }
    }

    /// <summary>
    /// The quality of a downloaded file: its codec and the effective bitrate the decoder measures on its audio, as the copy check does;
    /// without a decoder (a host that has none), the bitrate of the container or its size over its duration.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="namedV0">
    /// Whether the source named the copy V0.
    /// </param>
    /// <param name="chosen">
    /// Whether the owner chose the copy, when its copy check follows at once and takes over the decoded sound; <see langword="null"/> when
    /// nothing is kept for it.
    /// </param>
    /// <returns>
    /// The quality, or <see langword="null"/> when it cannot be measured.
    /// </returns>
    internal QualityFacts? Measure(string path, CancellationToken token = default, bool namedV0 = false, bool? chosen = null)
    {
        try
        {
            var sniff = _tags.Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                return null;
            }

            if (_audio is not null)
            {
                // The header of the encoder tells V0; a variable MP3 its source named V0 is one too, as the analysis of the library takes it.
                var audio = (chosen is { } wanted ? _swaps.MeasureForCheck(path, wanted, token) : null) ?? _audio.Analyze(path, token);
                return audio.Profile is { EffectiveBitrateKbps: { } effective } profile
                    ? new QualityFacts(sniff.Codec, effective)
                    {
                        Evidence = QualityEvidence.Measured, V0 = profile.Nominal.WithSourceV0(namedV0).Mode == Analysis.AudioBitrateMode.LameV0,
                    }
                    : null;
            }

            var read = _tags.Read(path, sniff, withArtwork: false);
            double? kbps = read.Bitrate is > 0 and var bitrate ? bitrate
                : read.DurationMs is > 0 and var duration ? new FileInfo(path).Length * 8.0 / duration : null;
            return kbps is null ? null : new QualityFacts(sniff.Codec, kbps) { Evidence = QualityEvidence.Measured };
        }
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException
            or InvalidOperationException) && !DecodeInterruptedException.Is(exception))
        {
            _logger.LogWarning(exception, "Could not read the quality of a downloaded copy.");
            return null;
        }
    }

    private async Task SettledAsync(long job)
    {
        if (await ReadAsync(job, CancellationToken.None).ConfigureAwait(false) is not { } row)
        {
            return;
        }

        var swap = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT id, state, kind, (SELECT auto_replace FROM download_job WHERE id = @job) FROM file_swap
            WHERE download_job_id = @job AND parent_id IS NULL ORDER BY id DESC LIMIT 1
            """,
            r => (Id: r.GetInt64(0), State: r.GetString(1), Kind: r.GetString(2), Automatic: r.GetInt64OrNull(3) == 1),
            ("@job", job)).FirstOrDefault()).ConfigureAwait(false);
        // An upgrade without a press is shown in the report of the upgrades, and an automatic replacement in «Заменено автоматически», not told
        // in a snackbar.
        if (swap.Kind != "upgrade" && !swap.Automatic && swap.State is "switched" or "retired" or "done")
        {
            // A copy the owner replaced in «Нужна проверка» was told there.
            var checks = await _swaps.GetDecisionsAsync(swap.Id).ConfigureAwait(false);
            if (checks.All(check => check.Decision == CopyDecision.SameVersion))
            {
                Replaced?.Invoke(new CopyReplaced(swap.Id, false));
            }
        }
    }

    // «Оставить как есть»: the owner refused the copy for the version of the file it was meant for, in the transaction that keeps the file.
    // A copy of an album is refused by the album replacement.
    private void RecordKept(SqliteConnection c, long group)
    {
        var members = c.Query(
            """
            SELECT download_job_id, expected_file_id, expected_sha256 FROM file_swap
            WHERE (id = @g OR parent_id = @g) AND download_job_id IS NOT NULL AND expected_file_id IS NOT NULL AND expected_sha256 IS NOT NULL
            """,
            r => (Job: r.GetInt64(0), Expected: new FileSwapVersion(r.GetInt64(1), r.GetString(2))), ("@g", group));
        foreach (var member in members)
        {
            if (Read(c, member.Job) is { Album: null } row)
            {
                _rejections.Record(c, row.Candidate, row.TrackId, member.Expected, RejectionReason.Owner);
            }
        }
    }

    private Task<Row?> ReadAsync(long job, CancellationToken token) => _writer.Database.ReadAsync(c => Read(c, job), token);

    private static Row? Read(SqliteConnection c, long job) => c.Query(
        "SELECT track_id, candidate_key, source_size, source_format, codec, kbps, linked_album, album_id, v0, nominal FROM better_copy_job WHERE job_id = @j",
        r => new Row(r.GetInt64(0), new CandidateRef(r.GetString(1), r.GetInt64OrNull(2), r.GetStringOrNull(3)),
            new QualityFacts(r.GetString(4), r.GetDoubleOrNull(5))
            {
                Evidence = QualityEvidence.Declared, LinkedAlbumTrack = r.GetBoolean(6), V0 = r.GetBoolean(8), Nominal = r.GetBoolean(9),
            },
            r.GetInt64OrNull(7)),
        ("@j", job)).FirstOrDefault();

    private sealed record Row(long TrackId, CandidateRef Candidate, QualityFacts Declared, long? Album);
}
