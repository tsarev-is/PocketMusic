using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// How the music the owner took to in the last 28 days sounds, and how what they refused sounds.
/// </summary>
internal sealed class SoundTaste
{
    /// <summary>
    /// The days the taste is of.
    /// </summary>
    internal const int Days = 28;

    private const int RefusedDays = 365;

    // So many of the nearest refused tracks say how close something is to what the owner does not want.
    private const int Nearest = 3;

    private readonly (long Recording, float[] Vector)[] _accepted;
    private readonly float[][] _refused;
    private readonly float[] _centre;
    private readonly Dictionary<long, Explanation> _examples = [];

    private SoundTaste((long Recording, float[] Vector)[] accepted, float[][] refused, float[] centre) => (_accepted, _refused, _centre) = (accepted, refused, centre);

    /// <summary>
    /// Reads the taste.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound.
    /// </param>
    /// <param name="now">
    /// The moment, Unix milliseconds.
    /// </param>
    /// <returns>
    /// The taste, or <see langword="null"/> when nothing the owner took to has a description.
    /// </returns>
    internal static SoundTaste? Read(SqliteConnection connection, IReadOnlyDictionary<long, SoundTraits> sound, long now)
    {
        if (sound.Count == 0)
        {
            return null;
        }

        var events = TasteEvents.Read(connection, AffinityStore.ResetAt(connection), since: now - (long)(RefusedDays * EditionData.DayMs));
        var never = connection.Query("SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'never'", r => r.GetInt64(0)).ToHashSet();
        var rewards = new Dictionary<long, (double Lately, double Year)>();
        foreach (var signal in events)
        {
            var weight = TasteTuning.Of(signal.Kind);
            if (weight.ShortTermOnly)
            {
                continue;
            }

            var age = Math.Max(0, (now - signal.AtUtc) / EditionData.DayMs);
            var value = weight.Reward * weight.Weight * signal.Factor * Math.Pow(2, -age / weight.HalfLifeDays);
            var sum = rewards.GetValueOrDefault(signal.RecordingId);
            rewards[signal.RecordingId] = (sum.Lately + (age <= Days ? value : 0), sum.Year + value);
        }

        var accepted = new List<(long Recording, float[] Vector, double Weight)>();
        var refused = never.Where(sound.ContainsKey).Select(id => sound[id].Vector).ToList();
        foreach (var (recording, (lately, year)) in rewards.OrderBy(r => r.Key))
        {
            if (never.Contains(recording) || !sound.TryGetValue(recording, out var traits))
            {
                continue;
            }

            if (year < 0)
            {
                refused.Add(traits.Vector);
            }
            else if (lately > 0)
            {
                accepted.Add((recording, traits.Vector, lately));
            }
        }

        if (accepted.Count == 0)
        {
            return null;
        }

        return new SoundTaste(accepted.Select(a => (a.Recording, a.Vector)).ToArray(), refused.ToArray(), Centre(accepted.Select(a => (a.Vector, a.Weight))));
    }

    /// <summary>
    /// The weighted mean of vectors, with the length 1.
    /// </summary>
    internal static float[] Centre(IEnumerable<(float[] Vector, double Weight)> vectors)
    {
        double[]? sum = null;
        foreach (var (vector, weight) in vectors)
        {
            sum ??= new double[vector.Length];
            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] += vector[i] * weight;
            }
        }

        return SoundMath.Normalize([.. (sum ?? []).Select(v => (float)v)]);
    }

    /// <summary>
    /// How close a sound is to the taste.
    /// </summary>
    /// <param name="vector">
    /// A vector with the length 1.
    /// </param>
    /// <returns>
    /// The cosine, never below 0.
    /// </returns>
    internal double Closeness(float[] vector) => Math.Max(0, SoundMath.Dot(vector, _centre));

    /// <summary>
    /// How close a sound is to what the owner refused.
    /// </summary>
    /// <param name="vector">
    /// A vector with the length 1.
    /// </param>
    /// <returns>
    /// The mean cosine with the nearest refused tracks, never below 0.
    /// </returns>
    internal double Refusal(float[] vector) => Math.Max(0, _refused.Select(r => SoundMath.Dot(vector, r)).OrderDescending().Take(Nearest).DefaultIfEmpty().Average());

    /// <summary>
    /// The track the owner took to that sounds most like this.
    /// </summary>
    /// <param name="vector">
    /// A vector with the length 1.
    /// </param>
    /// <returns>
    /// The recording.
    /// </returns>
    internal long Example(float[] vector) => _accepted.MaxBy(a => SoundMath.Dot(vector, a.Vector)).Recording;

    /// <summary>
    /// «Похоже по звучанию на ...».
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="vector">
    /// A vector with the length 1.
    /// </param>
    /// <param name="artist">
    /// The artist of what is recommended.
    /// </param>
    /// <returns>
    /// The reason with the nearest track of the taste.
    /// </returns>
    internal Explanation Explain(SqliteConnection connection, float[] vector, string? artist)
    {
        var example = Example(vector);
        if (!_examples.TryGetValue(example, out var reason))
        {
            _examples[example] = reason = connection.Query(
                """
                SELECT coalesce((SELECT t.title_override FROM track t WHERE t.recording_id = c.id AND t.title_override IS NOT NULL LIMIT 1), c.title),
                    (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE ra.recording_id = c.id ORDER BY ra.position LIMIT 1)
                FROM recording c WHERE c.id = @id
                """,
                r => new Explanation(ExplanationKind.SimilarSound, r.GetString(0), Detail: r.GetStringOrNull(1)), ("@id", example)).FirstOrDefault()
                ?? new Explanation(ExplanationKind.SimilarSound);
        }

        return reason with { Artist = artist };
    }
}
