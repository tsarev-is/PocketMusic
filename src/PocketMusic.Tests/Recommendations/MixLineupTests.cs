using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The choice of the mixes of a day: which themes come, how long they are and where they stand.
/// </summary>
public sealed class MixLineupTests
{
    private static readonly DateOnly Monday = new(2026, 3, 2);
    private static readonly double[] Shares = [0.3, 0.5];

    // Five artists; the numbers of the tracks start at a thousand for every theme.
    private static MixTheme Theme(int number, int tracks, GenreFamily family = GenreFamily.Rock, bool loved = true, int artists = 5) =>
        new(family, [.. Enumerable.Range(number * 1000, tracks).Select(i => new TrackCandidate(i, i, [(number * 100) + (i % artists)]))], null, []) { IsLoved = loved };

    // Runs the days one after another. Every mix takes the first tracks the run before did not hold, the longest rested first.
    private static List<List<(MixTheme Theme, long[] Tracks)>> Run(IReadOnlyList<MixTheme> themes, int days, Func<TrackCandidate, double>? taste = null)
    {
        var shown = new Dictionary<long, int>();
        var before = new List<ShownMix>();
        var result = new List<List<(MixTheme, long[])>>();
        for (var day = 0; day < days; day++)
        {
            double Score(TrackCandidate t) => (taste?.Invoke(t) ?? 0.5) - (shown.TryGetValue(t.RecordingId, out var last) ? Math.Exp((last + 1 - day) / 4.0) : 0);
            var held = before.Where(m => m.Day == before[0].Day).SelectMany(m => m.Recordings).ToHashSet();
            var mixes = MixLineup.Choose(themes, Score, before, Shares)
                .Select(p => (p.Theme, p.Theme.Tracks.OrderBy(t => held.Contains(t.RecordingId)).ThenByDescending(Score).Take(p.Size).Select(t => t.RecordingId).ToArray())).ToList();
            foreach (var id in mixes.SelectMany(m => m.Item2))
            {
                shown[id] = day;
            }

            before.InsertRange(0, mixes.Select((m, i) => new ShownMix(Monday.AddDays(day), i + 1, m.Theme.Family, m.Item2.ToHashSet())));
            result.Add(mixes);
        }

        return result;
    }

    [Test]
    public void NoMixHasATrackOfTheDayBeforeAndNoThemeStandsWhereItStood()
    {
        var days = Run([Theme(1, 48), Theme(2, 51, GenreFamily.Electronic), Theme(3, 60, GenreFamily.Pop), Theme(4, 120, GenreFamily.HipHop, artists: 12)], 10);

        Assert.That(days.Select(d => d.Count), Is.All.EqualTo(4));
        for (var day = 1; day < days.Count; day++)
        {
            Assert.That(days[day].SelectMany(m => m.Tracks).Intersect(days[day - 1].SelectMany(m => m.Tracks)), Is.Empty, $"day {day}");
            Assert.That(days[day].Zip(days[day - 1]).Count(p => p.First.Theme == p.Second.Theme), Is.Zero, $"places of day {day}");
        }
    }

    [Test]
    public void ASmallThemeGoesRoundInThreeDaysAndNotInTwoHalves()
    {
        var days = Run([Theme(1, 48)], 6);

        Assert.That(days.Take(3).SelectMany(d => d[0].Tracks).Distinct().Count(), Is.EqualTo(48), "the whole theme in three days");
        Assert.That(days[2][0].Tracks.Intersect(days[0][0].Tracks), Is.Empty);
    }

    [Test]
    public void WithMoreThemesThanPlacesEveryOneHasItsTurn()
    {
        var themes = Enumerable.Range(1, 9).Select(i => Theme(i, 90)).ToArray();
        var days = Run(themes, 6);

        Assert.That(days.Select(d => d.Count), Is.All.EqualTo(EditionCatalog.MaxMixes));
        Assert.That(days.Take(3).SelectMany(d => d.Select(m => m.Theme)).Distinct().Count(), Is.EqualTo(9));
    }

    [Test]
    public void ALovedThemeGoesFirstAndTheOthersTakeTheFreePlaces()
    {
        var loved = Enumerable.Range(1, 5).Select(i => Theme(i, 90)).ToArray();
        MixTheme[] others = [Theme(6, 90, GenreFamily.HipHop, loved: false), Theme(7, 90, GenreFamily.Pop, loved: false)];

        // The skipped ones score more here: that does not put them before the loved ones.
        var chosen = MixLineup.Choose([.. loved, .. others], t => t.TrackId >= 6000 ? 1 : 0, [], Shares).Select(p => p.Theme).ToArray();

        Assert.That(chosen, Has.Length.EqualTo(EditionCatalog.MaxMixes).And.SupersetOf(loved));
        Assert.That(chosen.Count(others.Contains), Is.EqualTo(1));
    }

    [Test]
    public void EveryFamilyHasAMixBeforeAnyHasTwo()
    {
        var rock = Enumerable.Range(1, 8).Select(i => Theme(i, 90)).ToArray();
        var jazz = Theme(9, 45, GenreFamily.Pop);

        Assert.That(MixLineup.Choose([.. rock, jazz], t => t.TrackId >= 9000 ? 0 : 1, [], Shares).Select(p => p.Theme), Does.Contain(jazz));
    }

    [TestCase(150, 0, 50, 0, TestName = "A large theme makes a whole mix")]
    [TestCase(48, 0, 16, 0, TestName = "A small one a third of itself")]
    [TestCase(30, 15, 15, 0, TestName = "Fifteen that rested are enough")]
    [TestCase(26, 15, 15, 4, TestName = "A few of the day before fill the rest")]
    [TestCase(20, 15, null, 0, TestName = "A theme with too little else waits")]
    public void TheSizeFollowsTheTheme(int tracks, int held, int? size, int repeats)
    {
        var theme = Theme(1, tracks, artists: 15);
        var plan = MixLineup.Plan(theme, theme.Tracks.Take(held).Select(t => t.RecordingId).ToHashSet(), 0.3);

        Assert.That(plan?.Size, Is.EqualTo(size));
        Assert.That(plan?.Repeats ?? 0, Is.EqualTo(repeats));
    }

    [Test]
    public void MusicFromOutsideMakesAMixLongerButNotMoreThanTwice()
    {
        var place = MixLineup.Plan(Theme(1, 48), new HashSet<long>(), 0.3)!;

        Assert.That(MixLineup.Size(place, 0), Is.EqualTo(16));
        Assert.That(MixLineup.Size(place, 15), Is.EqualTo(21));
        Assert.That(MixLineup.Size(place, 500), Is.EqualTo(32));
    }
}
