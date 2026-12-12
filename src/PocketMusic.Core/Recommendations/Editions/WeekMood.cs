using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The group of moods and energy that took most of the listening time of a week.
/// </summary>
internal sealed class WeekMood
{
    private const int Rounds = 30;
    private const double ArousalLow = 4.5;
    private const double ArousalHigh = 5.5;

    // A track stands for the mood when it is no farther than this, or than one and a half times the usual distance in the group.
    private const double Near = 0.35;
    private const double NearShare = 1.5;

    private readonly double[][] _centres;
    private readonly int _main;
    private readonly double _reach;

    private WeekMood(double[][] centres, int main, double reach) => (_centres, _main, _reach) = (centres, main, reach);

    /// <summary>
    /// The mood and the energy in words: «Медленные вечера».
    /// </summary>
    internal required string Name { get; init; }

    /// <summary>
    /// Finds the group.
    /// </summary>
    /// <param name="listened">
    /// The time each recording sounded in the week.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound.
    /// </param>
    /// <returns>
    /// The group, or <see langword="null"/> when nothing of the week has a description.
    /// </returns>
    internal static WeekMood? Find(IReadOnlyDictionary<long, double> listened, IReadOnlyDictionary<long, SoundTraits> sound)
    {
        var points = listened.Where(l => l.Value > 0 && sound.GetValueOrDefault(l.Key) is { Arousal: not null, Valence: not null }).OrderBy(l => l.Key)
            .Select(l => (Time: l.Value, At: Place(sound[l.Key]))).ToArray();
        if (points.Length == 0)
        {
            return null;
        }

        // A week of few tracks has no four moods.
        var count = points.Length < 16 ? Math.Max(1, points.Length / 4) : Math.Clamp(points.Length / 8, 4, 6);
        var centres = Centres(points.Select(p => (p.At, p.Time)).ToArray(), count);
        var groups = points.GroupBy(p => Nearest(centres, p.At)).ToArray();
        var main = groups.OrderByDescending(g => g.Sum(p => p.Time)).ThenBy(g => g.Key).First();
        var reach = Math.Max(Near, NearShare * main.Average(p => Distance(p.At, centres[main.Key])));
        return new WeekMood(centres, main.Key, reach) { Name = NameOf(centres[main.Key], sound.Values) };
    }

    /// <summary>
    /// How well a track fits the mood.
    /// </summary>
    /// <param name="traits">
    /// How it sounds.
    /// </param>
    /// <returns>
    /// From 0 to 1, or <see langword="null"/> for a track of another mood.
    /// </returns>
    internal double? Fit(SoundTraits traits)
    {
        if (traits is not { Arousal: not null, Valence: not null })
        {
            return null;
        }

        var place = Place(traits);
        var distance = Distance(place, _centres[_main]);
        return distance <= _reach && Nearest(_centres, place) == _main ? 1 - distance / _reach : null;
    }

    // The moods are judged against what this collection usually gives: a head that says «спокойное» to everything tells nothing.
    private static string NameOf(double[] centre, IEnumerable<SoundTraits> collection)
    {
        var all = collection.Select(Place).ToArray();
        var mood = Enumerable.Range(0, 5).MaxBy(i => 2 * centre[i] - all.Average(p => p[i]));
        var arousal = 1 + 8 * centre[5];
        return Words(mood, arousal < ArousalLow ? 0 : arousal > ArousalHigh ? 2 : 1);
    }

    /// <summary>
    /// The words for a mood (aggressive, happy, party, relaxed, sad) and an energy (low, middle, high).
    /// </summary>
    internal static string Words(int mood, int energy) => (mood, energy) switch
    {
        (0, 0) => "Тёмные вечера",
        (0, 1) => "Тяжёлый звук",
        (0, _) => "Полная мощность",
        (1, 0) => "Тёплые вечера",
        (1, 1) => "Хорошее настроение",
        (1, _) => "Бодрое утро",
        (2, 0) => "Перед вечеринкой",
        (2, 1) => "Вечер с друзьями",
        (2, _) => "Танцы до утра",
        (3, 0) => "Медленные вечера",
        (3, 1) => "Спокойные дни",
        (3, _) => "Лёгкий подъём",
        (_, 0) => "Тихая грусть",
        (_, 1) => "Задумчивые дни",
        _ => "Светлая грусть",
    };

    private static double[] Place(SoundTraits t) =>
        [t.Moods.Aggressive, t.Moods.Happy, t.Moods.Party, t.Moods.Relaxed, t.Moods.Sad, ((t.Arousal ?? 5) - 1) / 8, ((t.Valence ?? 5) - 1) / 8];

    // The first centre is the place of the longest listened one, each next the farthest from those before: the same week always gives the same groups.
    private static double[][] Centres((double[] At, double Time)[] points, int count)
    {
        var centres = new List<double[]> { points.MaxBy(p => p.Time).At };
        while (centres.Count < count)
        {
            var next = points.MaxBy(p => centres.Min(c => Distance(p.At, c)));
            if (centres.Min(c => Distance(next.At, c)) < 1e-9)
            {
                break;
            }

            centres.Add(next.At);
        }

        var result = centres.ToArray();
        for (var round = 0; round < Rounds; round++)
        {
            var moved = false;
            foreach (var group in points.GroupBy(p => Nearest(result, p.At)).ToArray())
            {
                var weight = group.Sum(p => p.Time);
                var mean = Enumerable.Range(0, points[0].At.Length).Select(i => group.Sum(p => p.At[i] * p.Time) / weight).ToArray();
                moved |= Distance(mean, result[group.Key]) > 1e-6;
                result[group.Key] = mean;
            }

            if (!moved)
            {
                break;
            }
        }

        return result;
    }

    private static int Nearest(double[][] centres, double[] point) => Enumerable.Range(0, centres.Length).MinBy(i => Distance(centres[i], point));

    private static double Distance(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());
}
