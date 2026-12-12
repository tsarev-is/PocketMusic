using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// A part of the taste: liked recordings that sound alike.
/// </summary>
/// <param name="Center">
/// Their middle, of length 1.
/// </param>
/// <param name="Weight">
/// The share of the taste; those of all facets add up to 1.
/// </param>
/// <param name="Label">
/// One or two styles: «Shoegaze · Dream Pop»; those of the tags when the models named none, and «Разные стили» without any.
/// </param>
/// <param name="Examples">
/// The three recordings that stand for it.
/// </param>
/// <param name="Contexts">
/// The listens of its recordings by <see cref="RankingData.MomentKey"/>.
/// </param>
internal sealed record TasteFacet(float[] Center, double Weight, string Label, IReadOnlyList<long> Examples, IReadOnlyDictionary<string, int> Contexts);

/// <summary>
/// Finds the facets of the taste at night and keeps them. Reads only the phone; the taste and the vectors never leave it.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class FacetStore(LibraryDbWriter writer, TimeProvider clock, ILogger<FacetStore> logger)
{
    /// <summary>
    /// The key of the last calculation in <c>taste_state</c>, also of one that found too little.
    /// </summary>
    internal const string ComputedKey = "facets_at";

    private const int ContextDays = 180;
    private const int ExampleCount = 3;
    private const double SureStyle = 0.1;
    private static string NoStyle => CoreStrings.Facets_MixedStyles;

    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Runs between the calculation and the writing.
    /// </summary>
    internal Func<Task>? BeforePublish { get; set; }

    /// <summary>
    /// Finds the facets again when the last calculation is older than the last night or of another version of the models. The night job asks for
    /// them before the mixes; after a missed night whoever makes the mixes does.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the calculation; the facets stay as they were.
    /// </param>
    /// <returns>
    /// A task that completes with the facets in place.
    /// </returns>
    public async Task EnsureFreshAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var night = EditionSchedule.LastNight(now, clock.LocalTimeZone).ToUnixTimeMilliseconds();
        var fresh = await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT value FROM taste_state WHERE key = @key", ("@key", ComputedKey)) is { } at &&
            at >= night && at <= now.ToUnixTimeMilliseconds() &&
            !c.Scalar<bool>($"SELECT EXISTS (SELECT 1 FROM taste_facet WHERE model IS NOT {SoundStore.ActiveModel})"), cancellationToken).ConfigureAwait(false);
        if (!fresh)
        {
            await RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Finds the facets.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the calculation; the facets stay as they were.
    /// </param>
    /// <returns>
    /// How many there are: none while fewer recordings are liked and analysed than four facets need.
    /// </returns>
    public async Task<int> RebuildAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var (now, started) = (Now, clock.GetTimestamp());
                var (reset, model, facets) = await EditionService.QuietlyAsync(() =>
                {
                    var material = writer.Database.Read(c => Read(c, now));
                    return (material.Reset, material.Space.Model, Compute(material, cancellationToken));
                }).ConfigureAwait(false);
                if (BeforePublish is { } wait)
                {
                    await wait().ConfigureAwait(false);
                }

                // The owner reset the taste meanwhile: these facets are of the old one, and nothing of it may come back.
                var written = await writer.ExecuteAsync(c =>
                {
                    if (AffinityStore.ResetAt(c) != reset)
                    {
                        return false;
                    }

                    Write(c, model, facets, now);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
                if (written)
                {
                    logger.LogInformation("The taste has {Facets} facets, found in {Milliseconds:F0} ms.", facets.Count, clock.GetElapsedTime(started).TotalMilliseconds);
                    return facets.Count;
                }
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// Forgets the facets together with the taste they were found in.
    /// </summary>
    internal static void Forget(SqliteConnection connection)
    {
        connection.Execute("DELETE FROM taste_facet");
        connection.Execute("DELETE FROM taste_state WHERE key = @key", ("@key", ComputedKey));
    }

    /// <summary>
    /// Reads the facets, the heaviest first, in the space of the vectors in use.
    /// </summary>
    /// <returns>
    /// The facets; none when they cannot be compared with the vectors, until they are found again at night.
    /// </returns>
    internal static IReadOnlyList<TasteFacet> Load(SqliteConnection connection, SoundSpace space)
    {
        if (space.Model is null)
        {
            return [];
        }

        var facets = connection.Query("SELECT model, center_f16, weight, label, examples_json, contexts_json FROM taste_facet ORDER BY id", r =>
            space.Adopt(r.GetString(0), SoundMath.Unpack((byte[])r[1])) is { } center
                ? new TasteFacet(center, r.GetDouble(2), r.GetString(3), JsonSerializer.Deserialize(r.GetString(4), RecommendationJson.Default.Int64Array) ?? [],
                    JsonSerializer.Deserialize(r.GetString(5), RecommendationJson.Default.DictionaryStringInt32) ?? [])
                : null);
        return facets.Contains(null) ? [] : facets.OfType<TasteFacet>().ToArray();
    }

    /// <summary>
    /// The share of each facet in a moment: what was listened to then, and the usual shares in place of what is not known yet.
    /// </summary>
    internal static double[] Shares(IReadOnlyList<TasteFacet> facets, string moment)
    {
        var heard = facets.Select(f => f.Contexts.GetValueOrDefault(moment)).ToArray();
        var all = heard.Sum() + FacetTuning.ContextSmoothing;
        return facets.Select((f, i) => (heard[i] + FacetTuning.ContextSmoothing * f.Weight) / all).ToArray();
    }

    private static void Write(SqliteConnection connection, string? model, IReadOnlyList<TasteFacet> facets, long now)
    {
        connection.Execute("DELETE FROM taste_facet");
        for (var i = 0; i < facets.Count; i++)
        {
            var facet = facets[i];
            connection.Execute("INSERT INTO taste_facet VALUES (@id, @model, @center, @weight, @label, @examples, @contexts)",
                ("@id", i + 1), ("@model", model), ("@center", SoundMath.Pack(facet.Center)), ("@weight", facet.Weight), ("@label", facet.Label),
                ("@examples", JsonSerializer.Serialize(facet.Examples.ToArray(), RecommendationJson.Default.Int64Array)),
                ("@contexts", JsonSerializer.Serialize(new Dictionary<string, int>(facet.Contexts), RecommendationJson.Default.DictionaryStringInt32)));
        }

        connection.Execute("INSERT OR REPLACE INTO taste_state VALUES (@key, @now)", ("@key", ComputedKey), ("@now", now));
    }

    // What the owner finished, loves or keeps in a playlist, with how much of it is left after the decay and the skips; the styles the models
    // heard and the ones of the tags; what else can stand for a facet.
    private sealed record Material(long Reset, SoundSpace Space)
    {
        internal IReadOnlyList<(long Recording, double Reward, double Affinity)> Liked { get; init; } = [];

        internal IReadOnlyList<float[]> Previous { get; init; } = [];

        internal IReadOnlyDictionary<long, IReadOnlyList<SoundStyle>> Styles { get; init; } = new Dictionary<long, IReadOnlyList<SoundStyle>>();

        internal IReadOnlyDictionary<long, string[]> Tags { get; init; } = new Dictionary<long, string[]>();

        internal IReadOnlyList<(long Recording, string Moment)> Listens { get; init; } = [];

        internal IReadOnlyList<long> Playable { get; init; } = [];
    }

    private static bool IsLiking(TasteSignalKind kind) => kind is TasteSignalKind.Finished or TasteSignalKind.Repeat or TasteSignalKind.Like or TasteSignalKind.PlaylistAdd;

    private static Material Read(SqliteConnection connection, long now)
    {
        var reset = AffinityStore.ResetAt(connection);
        var space = SoundSpace.Read(connection);
        if (space.Tracks.Count < FacetTuning.Fewest * FacetTuning.Fewest * 2)
        {
            return new Material(reset, space);
        }

        var events = TasteEvents.Read(connection, reset);
        var links = AffinityStore.ReadLinks(connection);
        var never = RankingData.ReadNever(connection);
        var sums = TasteProfile.Sum(events, now);
        var profile = new TasteProfile(now, sums, links, []);
        var liked = events.Where(e => IsLiking(e.Kind) && e.AtUtc <= now).Select(e => e.RecordingId).Distinct().Order()
            .Where(IsWelcome).Select(id => (Recording: id, profile.Evidence(id).Reward, Affinity: profile.Track(id, AffinityStore.MainArtists(links, id)).Value))
            .Where(t => t.Reward > 0).ToArray();
        var among = liked.Select(t => t.Recording).ToHashSet();
        return new Material(reset, space)
        {
            Liked = liked,
            Previous = Load(connection, space).Select(f => f.Center).ToArray(),
            Styles = connection.Query("SELECT recording_id, styles_topk FROM track_vec WHERE model = @model AND state = 'done'",
                r => (Recording: r.GetInt64(0), Styles: r.GetStringOrNull(1)), ("@model", space.Model)).Where(r => among.Contains(r.Recording))
                .ToDictionary(r => r.Recording, r => (IReadOnlyList<SoundStyle>)SoundStore.ReadStyles(r.Styles)),
            Tags = connection.Query("SELECT DISTINCT t.recording_id, g.genre FROM track_genre g JOIN track t ON t.id = g.track_id ORDER BY t.recording_id, g.genre",
                r => (Recording: r.GetInt64(0), Style: r.GetString(1))).Where(r => among.Contains(r.Recording)).GroupBy(r => r.Recording, r => r.Style).ToDictionary(g => g.Key, g => g.ToArray()),
            Listens = connection.Query(
                $"""
                SELECT e.recording_id, e.started_at_utc, e.tz_offset_min, e.route FROM play_event e
                WHERE e.outcome IN ('finished', 'late_skip', 'repeat') AND {TasteEvents.CountedListen} AND e.surface_type <> 'import' AND e.started_at_utc BETWEEN @from AND @now
                """,
                r => (r.GetInt64(0), RankingData.MomentKey(r.GetInt64(1), r.GetInt64(2), r.GetString(3))),
                ("@from", Math.Max(reset, now - (long)TimeSpan.FromDays(ContextDays).TotalMilliseconds)), ("@now", now)),
            Playable = connection.Query("SELECT DISTINCT t.recording_id FROM v_track_visible t JOIN v_track_playable_file p ON p.track_id = t.id ORDER BY t.recording_id", r => r.GetInt64(0))
                .Where(IsWelcome).ToArray(),
        };

        bool IsWelcome(long id) => space.Tracks.ContainsKey(id) && !never.Recordings.Contains(id) && links.GetValueOrDefault(id, RecordingLinks.None) is var link &&
            !link.Artists.Any(a => never.Artists.Contains(a.Artist)) && !link.Styles.Any(never.Styles.Contains);
    }

    private static IReadOnlyList<TasteFacet> Compute(Material material, CancellationToken token)
    {
        var count = FacetClusters.Count(material.Liked.Count);
        if (count == 0 || material.Playable.Count < ExampleCount)
        {
            return [];
        }

        var vectors = material.Liked.Select(t => material.Space.Tracks[t.Recording].Vector).ToArray();
        var (centers, groups) = FacetClusters.Find(vectors, count, material.Previous, token);
        var contexts = centers.Select(_ => new Dictionary<string, int>(StringComparer.Ordinal)).ToArray();
        foreach (var (recording, moment) in material.Listens)
        {
            if (material.Space.Tracks.TryGetValue(recording, out var sound))
            {
                var context = contexts[FacetClusters.Nearest(sound.Vector, centers).Group];
                context[moment] = context.GetValueOrDefault(moment) + 1;
            }
        }

        var total = material.Liked.Sum(t => t.Reward);
        var playable = material.Playable.ToHashSet();
        var loved = material.Liked.ToDictionary(t => t.Recording, t => t.Affinity);
        return centers.Select((center, group) =>
            {
                var members = material.Liked.Where((_, i) => groups[i] == group).ToArray();
                return new TasteFacet(center, members.Sum(t => t.Reward) / total, LabelOf(members.Select(t => t.Recording).ToArray()), Examples(center, members.Select(t => t.Recording)), contexts[group]);
            })
            .OrderByDescending(f => f.Weight).ToArray();

        // Of what is nearest to the middle the most loved. A small facet takes what it lacks from the nearest liked tracks of the others, and at
        // last from any near track that plays.
        long[] Examples(float[] center, IEnumerable<long> members) => Near(center, members.Where(playable.Contains)).Take(ExampleCount * 4)
            .OrderByDescending(id => loved[id]).ThenBy(id => id).Take(ExampleCount)
            .Concat(Near(center, loved.Keys.Where(playable.Contains))).Concat(Near(center, material.Playable)).Distinct().Take(ExampleCount).ToArray();

        IEnumerable<long> Near(float[] center, IEnumerable<long> recordings) =>
            recordings.OrderByDescending(id => SoundMath.Dot(material.Space.Tracks[id].Vector, center)).ThenBy(id => id);

        // The tags speak when the models named no style.
        string LabelOf(long[] members) => Label(members.Select(id => material.Styles.GetValueOrDefault(id) ?? [])) is { Length: > 0 } heard ? heard
            : Common(members.Select(id => (IEnumerable<string>)(material.Tags.GetValueOrDefault(id) ?? []))) is { Length: > 0 } tagged ? tagged : NoStyle;
    }

    // The style most tracks have, and the next one when it is nearly as common. A track counts for what the models are sure of, at least for
    // its first style.
    internal static string Label(IEnumerable<IReadOnlyList<SoundStyle>> tracks) =>
        Common(tracks.Select(styles => styles.Where((style, i) => i == 0 || i < 3 && style.Score >= SureStyle).Select(style => style.Name.Split("---")[^1])));

    private static string Common(IEnumerable<IEnumerable<string>> tracks)
    {
        var common = tracks.SelectMany(styles => styles.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct())
            .GroupBy(name => name, StringComparer.Ordinal).Select(g => (Name: g.Key, Count: g.Count())).OrderByDescending(s => s.Count).ThenBy(s => s.Name, StringComparer.Ordinal).Take(2).ToArray();
        return common is [var first, var second] && second.Count * 2 < first.Count ? first.Name : string.Join(" · ", common.Select(s => s.Name));
    }
}
