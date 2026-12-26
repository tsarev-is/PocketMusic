using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// Stable outcomes of the sound analysis of a recording.
/// </summary>
public static class SoundState
{
    /// <summary>
    /// Waits for an attempt.
    /// </summary>
    public const string Pending = "pending";

    /// <summary>
    /// Described.
    /// </summary>
    public const string Done = "done";

    /// <summary>
    /// Shorter than one window of the model; never queued again.
    /// </summary>
    public const string TooShort = "too_short";

    /// <summary>
    /// The stream is broken, or the work on it ended the app repeatedly.
    /// </summary>
    public const string Failed = AnalysisState.Failed;

    /// <summary>
    /// The format cannot be decoded on this phone.
    /// </summary>
    public const string Unsupported = AnalysisState.Unsupported;
}

/// <summary>
/// A recording to describe and the file to hear it from.
/// </summary>
/// <param name="Recording">
/// The recording.
/// </param>
/// <param name="File">
/// The file that plays for its first track.
/// </param>
/// <param name="Path">
/// The path of the file.
/// </param>
/// <param name="Generation">
/// The content of the file: a result for another one is dropped.
/// </param>
/// <param name="DurationMs">
/// The decoded length of this content, once the audio analysis has measured it.
/// </param>
internal sealed record SoundJob(long Recording, long File, string Path, long Generation, long? DurationMs = null);

/// <summary>
/// The stored description of a track, for the sheet «О треке».
/// </summary>
/// <param name="State">
/// One of <see cref="SoundState"/>, or <see langword="null"/> when the recording was not reached yet.
/// </param>
/// <param name="Bpm">
/// The tempo.
/// </param>
/// <param name="Moods">
/// The moods.
/// </param>
/// <param name="Voice">
/// The probability of a voice.
/// </param>
/// <param name="Arousal">
/// From 1 to 9.
/// </param>
/// <param name="Styles">
/// The styles, the surest first.
/// </param>
public sealed record TrackSound(string? State, double? Bpm = null, SoundMoods? Moods = null, double? Voice = null, double? Arousal = null,
    IReadOnlyList<SoundStyle>? Styles = null)
{
    /// <summary>
    /// Independent of the optional sound model.
    /// </summary>
    public TransitionAnalysis? Transition { get; init; }
}

/// <summary>
/// How a recording sounds, as the generated lists compare it.
/// </summary>
/// <param name="Vector">
/// The vector with the length 1.
/// </param>
/// <param name="Moods">
/// The moods.
/// </param>
/// <param name="Voice">
/// The probability of a voice.
/// </param>
/// <param name="Arousal">
/// From 1 to 9.
/// </param>
/// <param name="Valence">
/// From 1 to 9.
/// </param>
/// <param name="Bpm">
/// The tempo.
/// </param>
/// <param name="Style">
/// The surest style as Discogs names it.
/// </param>
internal sealed record SoundTraits(float[] Vector, SoundMoods Moods, double Voice, double? Arousal, double? Valence, double? Bpm, string? Style = null);

/// <summary>
/// Vectors that can be compared with each other: one version of the models, one basis.
/// </summary>
/// <param name="Model">
/// The version.
/// </param>
/// <param name="Vectors">
/// The vector of each recording.
/// </param>
public sealed record SoundVectors(string Model, IReadOnlyDictionary<long, float[]> Vectors);

/// <summary>
/// Keeps how the recordings sound and the queue of those that were not heard yet. The rows of two versions of the models stand side by side
/// until the new version has seen the whole collection; no read ever mixes them.
/// </summary>
public sealed class SoundStore(LibraryDbWriter writer, TimeProvider time, Library.LibraryEvents events)
{
    private const int FailureLimit = 5;

    // One row for a recording: its first track that has a file to play.
    private const string Subjects = """
        WITH subject AS (
            SELECT t.recording_id, min(t.id) AS track_id, p.file_id, p.path
            FROM track t JOIN v_track_playable_file p ON p.track_id = t.id
            WHERE t.state = 'active' GROUP BY t.recording_id)
        """;

    // The collection job takes missing model inputs in the same pass as pending transition measurements.
    private const string Waiting = """
        a.state = 'done' AND a.transition_pending = 0 AND (v.recording_id IS NULL OR v.state = 'pending' OR v.stale = 1)
        """;

    /// <summary>
    /// SQL for the version of the models in use: the one that began to hear this library first. While a new version goes through the collection
    /// this is the previous one, whose rows go only with <see cref="SwitchAsync"/>; so every reader changes over in the same transaction.
    /// It is NULL before the first description.
    /// </summary>
    internal const string ActiveModel = "(SELECT model FROM track_vec WHERE state = 'done' GROUP BY model ORDER BY min(analyzed_at), model LIMIT 1)";

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    internal Task<List<SoundJob>> PendingAsync(string model, int limit) => writer.Database.ReadAsync(c => c.Query($"""
        {Subjects}
        SELECT s.recording_id, s.file_id, s.path, a.generation, a.fp_duration_ms FROM subject s JOIN file_analysis a ON a.file_id = s.file_id
        LEFT JOIN track_vec v ON v.recording_id = s.recording_id AND v.model = @model
        WHERE {Waiting} AND coalesce(v.retry_at, 0) <= @now ORDER BY s.recording_id LIMIT @limit
        """, ReadJob, ("@model", model), ("@now", Now), ("@limit", limit)));

    /// <summary>
    /// Any analyzed recordings, heard or not, for a measurement of the time: those of 3 to 5 minutes first, and the formats of the collection take turns.
    /// </summary>
    internal Task<List<(SoundJob Job, string Format)>> SampleAsync(int limit) => writer.Database.ReadAsync(c => c.Query($"""
        {Subjects}
        , sample AS (
            SELECT s.recording_id, s.file_id, s.path, a.generation, a.fp_duration_ms, f.container || '/' || f.codec AS format,
                a.fp_duration_ms BETWEEN 180000 AND 300000 AS usual
            FROM subject s JOIN file_analysis a ON a.file_id = s.file_id JOIN file f ON f.id = s.file_id
            WHERE a.state = 'done' AND a.fp_duration_ms > 0)
        SELECT recording_id, file_id, path, generation, fp_duration_ms, format FROM sample
        ORDER BY usual DESC, row_number() OVER (PARTITION BY usual, format ORDER BY random()), format LIMIT @limit
        """, r => (ReadJob(r), r.GetString(5)), ("@limit", limit)));

    internal Task<long?> NextDueAsync(string model) => writer.Database.ReadAsync(c => c.Scalar<long?>($"""
        {Subjects}
        SELECT min(coalesce(v.retry_at, 0)) FROM subject s JOIN file_analysis a ON a.file_id = s.file_id
        LEFT JOIN track_vec v ON v.recording_id = s.recording_id AND v.model = @model WHERE {Waiting}
        """, ("@model", model)));

    /// <summary>
    /// The recordings to describe in the same pass as the audio analysis of a file, whatever the state of that analysis is.
    /// </summary>
    internal Task<List<SoundJob>> ForFileAsync(string model, long file) => writer.Database.ReadAsync(c => c.Query("""
        SELECT DISTINCT t.recording_id, f.id, f.path, a.generation, a.fp_duration_ms FROM track t
        JOIN v_track_playable_file p ON p.track_id = t.id AND p.file_id = @file JOIN file f ON f.id = p.file_id JOIN file_analysis a ON a.file_id = f.id
        LEFT JOIN track_vec v ON v.recording_id = t.recording_id AND v.model = @model
        WHERE t.state = 'active' AND (v.recording_id IS NULL OR v.state = 'pending' OR v.stale = 1)
        """, ReadJob, ("@file", file), ("@model", model)));

    private static SoundJob ReadJob(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetInt64OrNull(4));

    /// <summary>
    /// Notes an attempt before it starts, so that a recording that ends the process is not taken for ever.
    /// </summary>
    /// <returns>
    /// The attempts since the last outcome, this one included.
    /// </returns>
    internal Task<int> BeginAsync(string model, SoundJob job) => writer.ExecuteAsync(c => c.Scalar<int>("""
        INSERT INTO track_vec (recording_id, model, attempts) VALUES (@r, @model, 1)
        ON CONFLICT (recording_id, model) DO UPDATE SET attempts = attempts + 1 RETURNING attempts
        """, ("@r", job.Recording), ("@model", model)));

    internal async Task SaveAsync(string model, SoundJob job, SoundDescription sound)
    {
        var tracks = await writer.ExecuteAsync(c =>
        {
            var vector = ReadBasis(c, model) is { } basis ? basis.Project(sound.Vector) : sound.Vector;
            var saved = c.Execute($"""
                UPDATE track_vec SET state = 'done', stale = 0, attempts = 0, failures = 0, retry_at = 0, error_code = NULL, emb_f16 = @vector,
                    emb_spread = @spread, styles_topk = @styles, moods = @moods, voice = @voice, dance = @dance, arousal = @arousal, valence = @valence,
                    bpm = @bpm, analyzed_at = @now
                WHERE recording_id = @r AND model = @model AND {SameContent}
                """, ("@vector", SoundMath.Pack(vector)), ("@spread", sound.Spread),
                ("@styles", WriteStyles(sound.Styles)),
                ("@moods", new JsonObject
                {
                    ["aggressive"] = Math.Round(sound.Moods.Aggressive, 4), ["happy"] = Math.Round(sound.Moods.Happy, 4),
                    ["party"] = Math.Round(sound.Moods.Party, 4), ["relaxed"] = Math.Round(sound.Moods.Relaxed, 4), ["sad"] = Math.Round(sound.Moods.Sad, 4),
                }.ToJsonString()),
                ("@voice", sound.Voice), ("@dance", sound.Dance), ("@arousal", sound.Arousal), ("@valence", sound.Valence), ("@bpm", sound.Bpm),
                ("@now", Now), ("@r", job.Recording), ("@model", model), ("@file", job.File), ("@generation", job.Generation));
            return saved == 0 ? [] : Tracks(c, job.Recording);
        }).ConfigureAwait(false);
        events.RaiseSound(tracks);
    }

    // The content may have changed while the models worked: the row stays stale, and the recording is taken again.
    private const string SameContent = "EXISTS (SELECT 1 FROM file_analysis WHERE file_id = @file AND generation = @generation)";

    /// <summary>
    /// Closes a recording without a description: it is too short, or its file cannot be read.
    /// </summary>
    internal async Task CloseAsync(string model, SoundJob job, string state, string? error = null)
    {
        var tracks = await writer.ExecuteAsync(c => Close(c, model, job, state, error) == 0 ? [] : Tracks(c, job.Recording)).ConfigureAwait(false);
        events.RaiseSound(tracks);
    }

    private int Close(SqliteConnection c, string model, SoundJob job, string state, string? error) => c.Execute($"""
        UPDATE track_vec SET state = @state, stale = 0, attempts = 0, failures = 0, retry_at = 0, error_code = @error, emb_f16 = NULL, emb_spread = NULL,
            styles_topk = NULL, moods = NULL, voice = NULL, dance = NULL, arousal = NULL, valence = NULL, bpm = NULL, analyzed_at = @now
        WHERE recording_id = @r AND model = @model AND {SameContent}
        """, ("@state", state), ("@error", error), ("@now", Now), ("@r", job.Recording), ("@model", model), ("@file", job.File), ("@generation", job.Generation));

    /// <summary>
    /// Puts a recording back into the queue after an attempt that says nothing about its file.
    /// </summary>
    /// <param name="model">
    /// The version of the models.
    /// </param>
    /// <param name="job">
    /// The recording.
    /// </param>
    /// <param name="countFailure">
    /// Whether the attempt counts towards the five after which the file is called unreadable.
    /// </param>
    /// <param name="delay">
    /// Whether the next attempt waits, twice as long after each failure.
    /// </param>
    internal async Task RetryAsync(string model, SoundJob job, bool countFailure, bool delay)
    {
        var tracks = await writer.ExecuteAsync(c =>
        {
            var failures = c.Scalar<int>("""
                UPDATE track_vec SET attempts = 0, failures = failures + @failed,
                    retry_at = CASE WHEN @delay = 0 THEN 0 ELSE @now + 60000 * min(360, 1 << min(failures, 9)) END
                WHERE recording_id = @r AND model = @model RETURNING failures
                """, ("@failed", countFailure), ("@delay", delay), ("@now", Now), ("@r", job.Recording), ("@model", model));
            return countFailure && failures >= FailureLimit && Close(c, model, job, SoundState.Failed, "decoder_error") != 0 ? Tracks(c, job.Recording) : [];
        }).ConfigureAwait(false);
        events.RaiseSound(tracks);
    }

    private static List<long> Tracks(SqliteConnection c, long recording) =>
        c.Query("SELECT id FROM track WHERE recording_id = @r", r => r.GetInt64(0), ("@r", recording));

    /// <summary>
    /// Counts the recordings this version of the models is done with, for «Анализ звучания: N из M». A file the audio analysis could not read is done with
    /// too.
    /// </summary>
    /// <param name="model">
    /// The version of the models.
    /// </param>
    /// <returns>
    /// The finished and all recordings with a file.
    /// </returns>
    public Task<(long Done, long Total)> ProgressAsync(string model) => writer.Database.ReadAsync(c => c.Query($"""
        {Subjects}
        SELECT count(CASE WHEN v.stale = 0 AND v.state <> 'pending' OR a.state IN ('failed', 'unsupported') THEN 1 END), count(*)
        FROM subject s JOIN file_analysis a ON a.file_id = s.file_id LEFT JOIN track_vec v ON v.recording_id = s.recording_id AND v.model = @model
        """, r => (r.GetInt64(0), r.GetInt64(1)), ("@model", model)).Single());

    /// <summary>
    /// Whether <see cref="SwitchAsync"/> or <see cref="PackAsync"/> has something to do. The last recording may have been heard at the end of a full
    /// portion or together with its import, so this does not follow from the queue.
    /// </summary>
    internal Task<bool> CanFinishAsync(string model) => writer.Database.ReadAsync(c => CanSwitch(c, model) || CanPack(c, model));

    private static bool CanSwitch(SqliteConnection c, string model)
    {
        if (!c.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM track_vec WHERE model <> @model)", ("@model", model))) return false;

        // A collection that is away looks like one with nothing left to hear, so there must be files, and something heard by the new version.
        var (all, waiting) = c.Query($"""
            {Subjects}
            SELECT count(*), count(CASE WHEN a.state NOT IN ('failed', 'unsupported') AND (v.recording_id IS NULL OR v.state = 'pending') THEN 1 END)
            FROM subject s JOIN file_analysis a ON a.file_id = s.file_id LEFT JOIN track_vec v ON v.recording_id = s.recording_id AND v.model = @model
            """, r => (r.GetInt64(0), r.GetInt64(1)), ("@model", model)).Single();
        return all != 0 && waiting == 0 && c.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM track_vec WHERE model = @model AND state = 'done')", ("@model", model));
    }

    // Vectors of two lengths have no common basis; that cannot come from this class, and it must not bring the work back for ever.
    private static bool CanPack(SqliteConnection c, string model) =>
        !c.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM sound_basis WHERE model = @model)", ("@model", model)) && c.Scalar<bool>("""
            SELECT count(*) >= @enough AND min(length(emb_f16)) = max(length(emb_f16)) FROM track_vec WHERE model = @model AND state = 'done'
            """, ("@model", model), ("@enough", SoundTuning.BasisRecordings));

    /// <summary>
    /// Ends the life of the previous version once the new one has nothing left to hear: from here on the reads give the new vectors.
    /// </summary>
    /// <returns>
    /// Whether the previous rows are gone.
    /// </returns>
    internal async Task<bool> SwitchAsync(string model)
    {
        var tracks = await writer.ExecuteAsync(c =>
        {
            if (!CanSwitch(c, model)) return null;
            c.Execute("DELETE FROM track_vec WHERE model <> @model; DELETE FROM sound_basis WHERE model <> @model", ("@model", model));
            // A track only the new version had heard enters the lists now, too.
            return c.Query("SELECT id FROM track WHERE recording_id IN (SELECT recording_id FROM track_vec)", r => r.GetInt64(0));
        }).ConfigureAwait(false);
        if (tracks is null) return false;
        events.RaiseSound(tracks);
        return true;
    }

    private static string Active(SqliteConnection c, string current) => c.Scalar<string?>("SELECT " + ActiveModel) ?? current;

    /// <summary>
    /// Reads the vectors in use. While a new version of the models hears the collection, these are the vectors of the previous one.
    /// </summary>
    /// <param name="current">
    /// The version this app pins.
    /// </param>
    /// <returns>
    /// Vectors of one version.
    /// </returns>
    public Task<SoundVectors> ReadVectorsAsync(string current) => writer.Database.ReadAsync(c =>
    {
        var model = Active(c, current);
        return new SoundVectors(model, c.Query("SELECT recording_id, emb_f16 FROM track_vec WHERE model = @model AND state = 'done'",
            r => (Recording: r.GetInt64(0), Vector: SoundMath.Unpack((byte[])r[1])), ("@model", model)).ToDictionary(v => v.Recording, v => v.Vector));
    });

    /// <summary>
    /// Reads how every recording sounds by the version of the models in use. Nothing is there before the first description.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The version and the descriptions by recording, the vectors with the length 1.
    /// </returns>
    internal static (string? Model, IReadOnlyDictionary<long, SoundTraits> Traits) ReadTraits(SqliteConnection connection)
    {
        if (connection.Scalar<string?>("SELECT " + ActiveModel) is not { } model) return (null, new Dictionary<long, SoundTraits>());
        return (model, connection.Query("SELECT recording_id, emb_f16, moods, voice, arousal, valence, bpm, styles_topk FROM track_vec WHERE model = @model AND state = 'done'",
            r => (Recording: r.GetInt64(0), Traits: new SoundTraits(SoundMath.Normalize(SoundMath.Unpack((byte[])r[1])), ReadMoods(r.GetStringOrNull(2)) ?? new(0, 0, 0, 0, 0),
                r.GetDoubleOrNull(3) ?? 0.5, r.GetDoubleOrNull(4), r.GetDoubleOrNull(5), r.GetDoubleOrNull(6), ReadStyles(r.GetStringOrNull(7)).FirstOrDefault()?.Name)),
            ("@model", model)).ToDictionary(v => v.Recording, v => v.Traits));
    }

    /// <summary>
    /// Brings whole vectors of a version, which did not come from this table, into the form its rows are kept in.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="model">
    /// The version.
    /// </param>
    /// <returns>
    /// Makes a vector of the length 1 that can be compared with <see cref="ReadTraits"/>.
    /// </returns>
    internal static Func<float[], float[]> ReadProjection(SqliteConnection connection, string model)
    {
        var basis = ReadBasis(connection, model);
        return vector => SoundMath.Normalize(basis is null ? vector : basis.Project(vector));
    }

    /// <summary>
    /// Reads what is known of the sound of a track. A track only the new version has heard is described by the new version.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="current">
    /// The version this app pins.
    /// </param>
    /// <returns>
    /// The description; its state is <see langword="null"/> for a track that was not heard.
    /// </returns>
    public Task<TrackSound> ReadAsync(long track, string current) => writer.Database.ReadAsync(c => c.Query("""
        SELECT v.state, v.bpm, v.moods, v.voice, v.arousal, v.styles_topk,
            x.key,x.mode,x.key_confidence,x.audible_start_ms,x.audible_end_ms,x.outro_start_ms
        FROM track t LEFT JOIN track_vec v ON v.recording_id = t.recording_id
        LEFT JOIN track_transition x ON x.file_id=(SELECT file_id FROM v_track_playable_file WHERE track_id=t.id)
        WHERE t.id = @track ORDER BY v.state = 'done' DESC, v.model = @active DESC, v.state = 'pending' LIMIT 1
        """, r =>
        {
            var state = r.GetStringOrNull(0);
            var sound = state == SoundState.Done
                ? new TrackSound(state, r.GetDoubleOrNull(1), ReadMoods(r.GetStringOrNull(2)), r.GetDoubleOrNull(3), r.GetDoubleOrNull(4), ReadStyles(r.GetStringOrNull(5)))
                : new TrackSound(state == SoundState.Pending ? null : state);
            return sound with { Transition = TransitionAnalysis.Read(r, 6) };
        },
        ("@track", track), ("@active", Active(c, current))).FirstOrDefault() ?? new TrackSound((string?)null));

    private static SoundMoods? ReadMoods(string? json)
    {
        if (json is null) return null;
        using var moods = JsonDocument.Parse(json);
        double Of(string name) => moods.RootElement.TryGetProperty(name, out var value) ? value.GetDouble() : 0;
        return new(Of("aggressive"), Of("happy"), Of("party"), Of("relaxed"), Of("sad"));
    }

    internal static string WriteStyles(IEnumerable<SoundStyle> styles) => new JsonArray([.. styles.Select(s => (JsonNode)new JsonArray(s.Name, Math.Round(s.Score, 4)))]).ToJsonString();

    internal static List<SoundStyle> ReadStyles(string? json)
    {
        if (json is null) return [];
        using var styles = JsonDocument.Parse(json);
        return [.. styles.RootElement.EnumerateArray().Select(s => new SoundStyle(s[0].GetString()!, s[1].GetDouble()))];
    }

    internal static SoundBasis? ReadBasis(SqliteConnection c, string model) =>
        c.Query("SELECT basis_f16, dims FROM sound_basis WHERE model = @model", r => SoundBasis.Unpack((byte[])r[0], r.GetInt32(1)), ("@model", model))
            .SingleOrDefault();

    /// <summary>
    /// Packs the vectors once the library has enough of them to tell their directions: from then on every vector is kept in 128 numbers.
    /// </summary>
    /// <param name="model">
    /// The version of the models.
    /// </param>
    /// <param name="token">
    /// Stops the search for the basis.
    /// </param>
    /// <returns>
    /// Whether the vectors were packed now.
    /// </returns>
    internal async Task<bool> PackAsync(string model, CancellationToken token) =>
        await PrepareAsync(model, token).ConfigureAwait(false) is { } packed && await PublishAsync(packed).ConfigureAwait(false);

    /// <summary>
    /// The packed form of every vector of a version, and which descriptions it was made from.
    /// </summary>
    internal sealed record PackedVectors(string Model, int Dims, byte[] Basis, IReadOnlyList<(long Recording, long AnalyzedAt, int Source, byte[] Vector)> Rows);

    /// <summary>
    /// Finds the basis and packs the vectors beside the stored ones. It only reads: the player and the library write meanwhile.
    /// </summary>
    /// <returns>
    /// The packed vectors, or <see langword="null"/> when there are too few or they are packed already.
    /// </returns>
    internal async Task<PackedVectors?> PrepareAsync(string model, CancellationToken token)
    {
        var sample = await writer.Database.ReadAsync(c => CanPack(c, model)
            ? c.Query("SELECT emb_f16 FROM track_vec WHERE model = @model AND state = 'done' ORDER BY analyzed_at, recording_id LIMIT @limit",
                r => SoundMath.Unpack((byte[])r[0]), ("@model", model), ("@limit", SoundTuning.BasisRecordings))
            : null, token).ConfigureAwait(false);
        if (sample is null) return null;

        // Read back from the stored form, so that the rows packed now and the rows saved later go through the same numbers.
        var fitted = await QuietThreads.RunAsync(() => SoundBasis.Fit(sample, SoundTuning.BasisSize, token), token).ConfigureAwait(false);
        var stored = fitted.Pack();
        var basis = SoundBasis.Unpack(stored, fitted.Dims);
        var rows = await writer.Database.ReadAsync(c => c.Query(
            "SELECT recording_id, analyzed_at, emb_f16 FROM track_vec WHERE model = @model AND state = 'done' AND length(emb_f16) = @size", r =>
            {
                token.ThrowIfCancellationRequested();
                var source = (byte[])r[2];
                return (r.GetInt64(0), r.GetInt64(1), source.Length, SoundMath.Pack(basis.Project(SoundMath.Unpack(source))));
            }, ("@model", model), ("@size", sample[0].Length * 2)), token).ConfigureAwait(false);
        return new(model, fitted.Dims, stored, rows);
    }

    /// <summary>
    /// Puts the basis and the packed vectors in place in one transaction, or nothing when a description appeared or changed since they were made.
    /// </summary>
    /// <returns>
    /// Whether the vectors are packed now. Otherwise the work is still due (<see cref="CanFinishAsync"/>).
    /// </returns>
    internal Task<bool> PublishAsync(PackedVectors packed) => writer.ExecuteAsync(c =>
    {
        if (!CanPack(c, packed.Model)) return false;
        var sources = packed.Rows.ToDictionary(row => row.Recording, row => (row.AnalyzedAt, row.Source));
        var present = c.Query("SELECT recording_id, analyzed_at, length(emb_f16) FROM track_vec WHERE model = @model AND state = 'done'",
            r => (Recording: r.GetInt64(0), Source: (r.GetInt64(1), r.GetInt32(2))), ("@model", packed.Model));
        // A recording that is gone does not matter: its row is not there to update.
        if (present.Any(row => !sources.TryGetValue(row.Recording, out var source) || source != row.Source)) return false;
        c.Execute("INSERT INTO sound_basis (model, dims, basis_f16, fitted_at) VALUES (@model, @dims, @basis, @now)",
            ("@model", packed.Model), ("@dims", packed.Dims), ("@basis", packed.Basis), ("@now", Now));
        foreach (var row in packed.Rows)
            c.Execute("UPDATE track_vec SET emb_f16 = @vector WHERE recording_id = @r AND model = @model AND state = 'done'",
                ("@vector", row.Vector), ("@r", row.Recording), ("@model", packed.Model));
        return true;
    });
}
