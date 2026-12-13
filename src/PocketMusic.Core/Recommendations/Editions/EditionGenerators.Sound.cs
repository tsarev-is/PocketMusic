using Microsoft.Data.Sqlite;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The lists that follow the sound: «Открытия недели» of M5, «Настроение недели» and «Сейчас подходит».
/// </summary>
internal static partial class EditionGenerators
{
    /// <summary>
    /// Fewer listens than this at some time of such days do not tell what the owner listens to then.
    /// </summary>
    internal const int SlotMinimum = 20;

    /// <summary>
    /// The share of «Настроение недели» that did not sound in the week.
    /// </summary>
    internal const double FreshMoodShare = 0.4;

    private const double SoundWeight = 0.5;
    private const double SoundGraphWeight = 0.3;
    private const double SoundStyleWeight = 0.2;

    // Tracks with a description are judged by the sound, the graph and the styles, the others by the rules of M4. Each is then measured by its place
    // among its own kind, so that half an analysis of the collection favours neither half.
    private static List<RankedTrack> BySound(SqliteConnection connection, EditionData data, SoundTaste taste, List<RankedTrack> ranked, List<RankedTrack> basic,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var heard = ranked.Where(r => data.Sound.ContainsKey(r.Track.RecordingId)).ToArray();
        var scores = heard.Select(r => (Sound: SoundWeight * taste.Closeness(data.Sound[r.Track.RecordingId].Vector), Graph: SoundGraphWeight * r.Parts.Graph,
            Style: SoundStyleWeight * r.Parts.Style)).ToArray();
        var places = Ranker.Percentiles(scores.Select(s => s.Sound + s.Graph + s.Style).ToArray());
        var known = heard.Select((r, i) => r with { Score = places[i], Reason = scores[i].Sound > Math.Max(scores[i].Graph, scores[i].Style)
            ? taste.Explain(connection, data.Sound[r.Track.RecordingId].Vector, r.Reason.Artist) : r.Reason });
        var usual = Ranker.Percentiles(basic.Select(r => r.Score).ToArray());
        var others = basic.Select((r, i) => r with { Score = usual[i] }).Where(r => !data.Sound.ContainsKey(r.Track.RecordingId));
        return known.Concat(others).OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
    }

    private static EditionDraft Mood(SqliteConnection connection, EditionData data, DateOnly day)
    {
        var list = EditionCatalog.WeeklyMood;
        if (WeekMood.Find(data.Week, data.Sound) is not { } mood)
        {
            return new EditionDraft(list, 0, day, []) { Hint = EditionHint.NoSoundOfWeek, ColdStart = data.ColdStart };
        }

        var ranked = data.Pool().Select(t => (Track: t, Fit: data.Sound.TryGetValue(t.RecordingId, out var traits) ? mood.Fit(traits) : null)).Where(t => t.Fit is not null)
            .Select(t =>
            {
                var affinity = data.Profile.Track(t.Track.RecordingId, t.Track.ArtistIds).Value;
                return new RankedTrack(t.Track, 0.8 * t.Fit!.Value + 0.2 * affinity, new ScoreParts(0, 0, affinity, t.Track.Heard ? 0 : 0.5, Math.Min(1, t.Track.Fatigue), 1),
                    new Explanation(ExplanationKind.MoodOfWeek));
            }).OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
        var rules = new EditionRules(list.Size) { PerArtist = FavoritesPerArtist, LessPlayedShare = FreshMoodShare };
        var (rows, hint) = Compose(connection, data, list, 0, EditionSchedule.VisibleFrom(list, day), ranked, rules, EditionHint.NoSoundOfWeek, r => !data.Week.ContainsKey(r.Track.RecordingId));
        return new EditionDraft(list, 0, day, rows) { Hint = hint, Subtitle = MoodName(data, mood, rows), ColdStart = data.ColdStart };
    }

    // «Медленные вечера · пост-рок»: the style most of the edition has, by the tags or else by the models.
    private static string MoodName(EditionData data, WeekMood mood, List<DraftRow> rows)
    {
        var recordings = rows.Select(r => r.RecordingId).ToHashSet();
        var style = data.Ranking.Pool.Where(t => recordings.Contains(t.RecordingId)).DistinctBy(t => t.RecordingId).SelectMany(t => t.Styles.Distinct(StringComparer.Ordinal))
            .GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => data.Ranking.StyleNames.GetValueOrDefault(g.Key, g.Key)).FirstOrDefault()
            ?? recordings.Select(id => data.Sound[id].Style).OfType<string>().GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key[(g.Key.LastIndexOf("---", StringComparison.Ordinal) is >= 0 and var at ? at + 3 : 0)..]).FirstOrDefault();
        return string.IsNullOrEmpty(style) ? mood.Name : mood.Name + " · " + style.ToLowerInvariant();
    }

    private static (List<DraftRow>, EditionHint) Now(SqliteConnection connection, EditionData data, DateTime at, CancellationToken token)
    {
        var list = EditionCatalog.RightNow;
        var step = list.Every!.Value;
        var weekend = TimedListen.IsWeekend(at.DayOfWeek);
        var listens = data.Timed.Where(IsHere).ToArray();
        if (listens.Length < SlotMinimum)
        {
            return ([], EditionHint.QuietSlot);
        }

        // What sounds then: the tracks themselves, and the share of every artist and style.
        var counts = listens.GroupBy(l => l.RecordingId).ToDictionary(g => g.Key, g => g.Count());
        var candidates = data.Ranking.Pool.DistinctBy(t => t.RecordingId).ToDictionary(t => t.RecordingId);
        var artists = new Dictionary<long, double>();
        var styles = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (recording, count) in counts)
        {
            if (candidates.TryGetValue(recording, out var track))
            {
                foreach (var artist in track.ArtistIds)
                {
                    artists[artist] = artists.GetValueOrDefault(artist) + (double)count / listens.Length;
                }

                foreach (var style in track.Styles)
                {
                    styles[style] = styles.GetValueOrDefault(style) + (double)count / listens.Length;
                }
            }
        }

        var facets = HourFacets.Find(data.Timed.Select(l => (l.RecordingId, IsHere(l))), data.Sound, token);
        var pool = data.Pool(rested: true);
        var tracks = pool.Select(t =>
        {
            token.ThrowIfCancellationRequested();
            var artist = t.ArtistIds.Select(id => artists.GetValueOrDefault(id)).DefaultIfEmpty().Max();
            var style = t.Styles.Select(s => styles.GetValueOrDefault(s)).DefaultIfEmpty().Max();
            var sound = facets is not null && data.Sound.TryGetValue(t.RecordingId, out var traits) ? facets.Fit(traits.Vector) : (double?)null;
            return (Track: t, Artist: artist, Style: style, Sound: sound);
        }).Where(t => t.Artist > 0 || t.Style > 0 || t.Sound > 0).ToArray();
        var ranked = Place(tracks.Where(t => t.Sound is not null).ToArray(), t => 0.6 * t.Sound!.Value + 0.25 * Math.Min(1, t.Artist * 3) + 0.15 * t.Style)
            .Concat(Place(tracks.Where(t => t.Sound is null).ToArray(), t => 0.6 * Math.Min(1, t.Artist * 3) + 0.4 * t.Style))
            .OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
        return Compose(connection, data, list, 0, at, ranked, new EditionRules(list.Size) { PerArtist = FavoritesPerArtist }, EditionHint.QuietSlot);

        bool IsHere(TimedListen listen) => listen.Local.Hour / step == at.Hour / step && listen.Weekend == weekend;

        IEnumerable<RankedTrack> Place((TrackCandidate Track, double Artist, double Style, double? Sound)[] group,
            Func<(TrackCandidate Track, double Artist, double Style, double? Sound), double> fit)
        {
            var places = Ranker.Percentiles(group.Select(fit).ToArray());
            return group.Select((t, i) =>
            {
                var affinity = data.Profile.Track(t.Track.RecordingId, t.Track.ArtistIds).Value;
                var fatigue = Math.Min(1, t.Track.Fatigue);
                var subject = t.Artist > 0 ? data.Ranking.Names[data.Ranking.Nodes[t.Track.ArtistIds.MaxBy(id => artists.GetValueOrDefault(id))]] : null;
                return new RankedTrack(t.Track, 0.8 * places[i] + 0.2 * affinity - Ranker.FatigueWeight * fatigue, new ScoreParts(0, t.Style, affinity, t.Track.Heard ? 0 : 0.5, fatigue, places[i]),
                    new Explanation(ExplanationKind.UsualNow, subject));
            });
        }
    }
}
