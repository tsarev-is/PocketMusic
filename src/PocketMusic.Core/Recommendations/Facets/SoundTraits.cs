using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// How a recording sounds, as the recommendations use it.
/// </summary>
/// <param name="Vector">
/// The vector of length 1: a product of two of them is their cosine. Empty when only the description was read.
/// </param>
internal sealed record SoundTraits(float[] Vector)
{
    /// <summary>
    /// The probability of a voice.
    /// </summary>
    internal double? Voice { get; init; }

    /// <summary>
    /// How danceable it is, 0 to 1.
    /// </summary>
    internal double? Dance { get; init; }

    /// <summary>
    /// From 1 (calm) to 9 (excited).
    /// </summary>
    internal double? Arousal { get; init; }

    /// <summary>
    /// From 1 (dark) to 9 (bright).
    /// </summary>
    internal double? Valence { get; init; }

    /// <summary>
    /// The tempo, if there is a steady beat.
    /// </summary>
    internal double? Bpm { get; init; }

    /// <summary>
    /// The probability of the mood «Спокойное».
    /// </summary>
    internal double? Relaxed { get; init; }

    /// <summary>
    /// The probability of the mood «Грустное».
    /// </summary>
    internal double? Sad { get; init; }

    /// <summary>
    /// The styles the model heard in a track outside the collection, when they were kept.
    /// </summary>
    internal IReadOnlyList<SoundStyle>? Styles { get; init; }
}

/// <summary>
/// The sounds of the library in one space: the vectors of one version of the models, all of one length.
/// </summary>
internal sealed class SoundSpace
{
    private const string Description = "v.voice, v.dance, v.arousal, v.valence, v.bpm, json_extract(v.moods, '$.relaxed'), json_extract(v.moods, '$.sad')";

    private readonly SoundBasis? _basis;

    private SoundSpace(string? model, IReadOnlyDictionary<long, SoundTraits> tracks, SoundBasis? basis)
    {
        (Model, Tracks, _basis) = (model, tracks, basis);
        Dims = tracks.Values.FirstOrDefault()?.Vector.Length ?? 0;
    }

    /// <summary>
    /// A library that was not heard.
    /// </summary>
    internal static SoundSpace Empty { get; } = new(null, new Dictionary<long, SoundTraits>(), null);

    /// <summary>
    /// The version of the models, or <see langword="null"/> without any vector.
    /// </summary>
    internal string? Model { get; }

    /// <summary>
    /// The sounds by recording.
    /// </summary>
    internal IReadOnlyDictionary<long, SoundTraits> Tracks { get; }

    /// <summary>
    /// The length of the vectors.
    /// </summary>
    internal int Dims { get; }

    internal static SoundSpace Read(SqliteConnection connection)
    {
        if (connection.Scalar<string?>("SELECT " + SoundStore.ActiveModel) is not { } model)
        {
            return Empty;
        }

        var tracks = new Dictionary<long, SoundTraits>();
        var dims = 0;
        foreach (var (recording, vector, traits) in connection.Query(
            $"SELECT v.recording_id, v.emb_f16, {Description} FROM track_vec v WHERE v.model = @model AND v.state = 'done' AND v.emb_f16 IS NOT NULL ORDER BY v.recording_id",
            r => (r.GetInt64(0), SoundMath.Unpack((byte[])r[1]), Describe(r, 2)), ("@model", model)))
        {
            dims = dims == 0 ? vector.Length : dims;
            if (vector.Length == dims && Normalize(vector))
            {
                tracks[recording] = traits with { Vector = vector };
            }
        }

        return new SoundSpace(model, tracks, SoundStore.ReadBasis(connection, model));
    }

    /// <summary>
    /// Reads the descriptions of the tracks that can play, without their vectors.
    /// </summary>
    internal static List<SoundTraits> ReadDescriptions(SqliteConnection connection) => connection.Query(
        $"""
        SELECT {Description} FROM track_vec v WHERE v.state = 'done' AND v.model = {SoundStore.ActiveModel} AND v.recording_id IN
            (SELECT t.recording_id FROM v_track_visible t JOIN v_track_playable_file p ON p.track_id = t.id)
        """, r => Describe(r, 0));

    /// <summary>
    /// Brings the middle of a facet from an earlier day into this space. The vectors of a library are packed once, when there are enough of
    /// them; a middle from before that goes through the same basis.
    /// </summary>
    /// <returns>
    /// A vector of length 1, or <see langword="null"/> when it cannot be compared with these vectors.
    /// </returns>
    internal float[]? Adopt(string? model, float[] center)
    {
        if (model is null || model != Model)
        {
            return null;
        }

        var own = center.Length == Dims ? center : _basis is { } basis && basis.Dims == Dims && basis.Size == center.Length ? basis.Project(center) : null;
        return own is not null && Normalize(own) ? own : null;
    }

    /// <summary>
    /// Brings a vector to the length 1.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> for a vector without a direction.
    /// </returns>
    internal static bool Normalize(float[] vector)
    {
        var norm = Math.Sqrt(SoundMath.Dot(vector, vector));
        if (!double.IsFinite(norm) || norm < 1e-9)
        {
            return false;
        }

        var scale = (float)(1 / norm);
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] *= scale;
        }

        return true;
    }

    /// <summary>
    /// The middle of vectors of length 1.
    /// </summary>
    /// <returns>
    /// A vector of length 1, or <see langword="null"/> without any direction.
    /// </returns>
    internal static float[]? Middle(IEnumerable<float[]> vectors)
    {
        float[]? sum = null;
        foreach (var vector in vectors)
        {
            sum ??= new float[vector.Length];
            Add(sum, vector, 1);
        }

        return sum is not null && Normalize(sum) ? sum : null;
    }

    internal static void Add(float[] target, float[] source, double scale)
    {
        for (var i = 0; i < target.Length; i++)
        {
            target[i] += (float)(scale * source[i]);
        }
    }

    private static SoundTraits Describe(SqliteDataReader r, int at) => new([])
    {
        Voice = r.GetDoubleOrNull(at),
        Dance = r.GetDoubleOrNull(at + 1),
        Arousal = r.GetDoubleOrNull(at + 2),
        Valence = r.GetDoubleOrNull(at + 3),
        Bpm = r.GetDoubleOrNull(at + 4),
        Relaxed = r.GetDoubleOrNull(at + 5),
        Sad = r.GetDoubleOrNull(at + 6),
    };
}
