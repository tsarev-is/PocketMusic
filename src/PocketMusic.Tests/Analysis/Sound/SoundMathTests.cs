using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The arithmetic around the models: the windows of a track, its vector, the packed form and the tempo.
/// </summary>
public sealed class SoundMathTests
{
    [Test]
    public void AShortTrackIsHeardWholeAndALongOneInThirtyWindowsFromTheFirstToTheLast()
    {
        Assert.That(SoundMath.Windows(127, 128, 62, 30), Is.Empty, "shorter than one window");
        Assert.That(SoundMath.Windows(128, 128, 62, 30), Is.EqualTo(new[] { 0 }));
        Assert.That(SoundMath.Windows(128 + 62 * 2 + 61, 128, 62, 30), Is.EqualTo(new[] { 0, 62, 124 }));

        var hour = SoundMath.Windows(56250, 128, 62, 30);
        Assert.That(hour, Has.Length.EqualTo(30).And.Unique.And.Ordered);
        Assert.That(hour[0], Is.Zero);
        Assert.That(hour[^1], Is.EqualTo((56250 - 128) / 62 * 62));
        var steps = hour.Zip(hour.Skip(1), (a, b) => b - a).ToList();
        Assert.That(steps.Max() - steps.Min(), Is.LessThanOrEqualTo(62), "evenly");
    }

    [Test]
    public void TheTempoIsTakenFromTheMiddleMinute()
    {
        Assert.That(SoundMath.Middle(12000, 1500, 2), Is.EqualTo(new[] { (4500, 1500), (6000, 1500) }));
        Assert.That(SoundMath.Middle(2000, 1500, 2), Is.EqualTo(new[] { (0, 1500), (1500, 500) }));
        Assert.That(SoundMath.Middle(0, 1500, 2), Is.Empty);
    }

    [Test]
    public void AVectorIsTheMeanOfTheWindowsWithTheirSpread()
    {
        var (mean, spread) = SoundMath.Summarize([1, 2, 3, 6], 2);

        Assert.That(mean, Is.EqualTo(new[] { 2f, 4f }));
        Assert.That(spread, Is.EqualTo(Math.Sqrt(5)).Within(1e-9), "one away in the first number and two in the second, in both windows");
    }

    [Test]
    public void HalfFloatsKeepTheDirectionOfAVector()
    {
        var random = new Random(1);
        float[] vector = [.. Enumerable.Range(0, 1280).Select(_ => random.NextSingle() * 4 - 1)];

        var packed = SoundMath.Pack(vector);

        Assert.That(packed, Has.Length.EqualTo(2560));
        Assert.That(SoundMath.Cosine(vector, SoundMath.Unpack(packed)), Is.EqualTo(1).Within(1e-6));
    }

    [Test]
    public void TheBasisKeepsWhoIsSimilarToWhom()
    {
        // A library of 40 kinds of music: every vector is a mix of the kinds and a little of its own.
        var random = new Random(5);
        float[] Noise(double scale) => [.. Enumerable.Range(0, 1280).Select(_ => (float)((random.NextDouble() + random.NextDouble() - 1) * scale))];
        var kinds = Enumerable.Range(0, 40).Select(_ => Noise(1)).ToArray();
        float[] Track()
        {
            var track = Noise(0.05);
            for (var i = 0; i < 3; i++)
            {
                var (kind, share) = (kinds[random.Next(kinds.Length)], random.NextSingle());
                for (var j = 0; j < track.Length; j++) track[j] += kind[j] * share;
            }
            return track;
        }
        var library = Enumerable.Range(0, 300).Select(_ => Track()).ToList();

        var fitted = SoundBasis.Fit(library, 128);
        var basis = SoundBasis.Unpack(fitted.Pack(), fitted.Dims);

        Assert.That(basis.Dims, Is.EqualTo(128));
        var later = Enumerable.Range(0, 50).Select(_ => Track()).ToList();
        for (var i = 0; i < later.Count; i++)
        {
            var packed = basis.Project(later[i]);
            Assert.That(packed, Has.Length.EqualTo(128));
            for (var j = 0; j < i; j++)
                Assert.That(SoundMath.Cosine(packed, basis.Project(later[j])), Is.EqualTo(SoundMath.Cosine(later[i], later[j])).Within(0.03));
        }
        Assert.That(SoundBasis.Fit(library, 128).Pack(), Is.EqualTo(fitted.Pack()), "the same library gives the same basis");
    }

    [Test]
    public void ABasisOfFewerDirectionsThanAskedForStaysUsable()
    {
        float[][] library = [[1, 0, 0, 0], [0, 2, 0, 0], [1, 2, 0, 0], [2, 2, 0, 0]];

        var basis = SoundBasis.Fit(library, 3);

        Assert.That(SoundMath.Cosine(basis.Project(library[0]), basis.Project(library[3])), Is.EqualTo(SoundMath.Cosine(library[0], library[3])).Within(1e-4));
    }

    [Test]
    public void ABeatIsTheHighestAnswerNearbyAndOnlyWhenItIsLikely()
    {
        float[] logits = [-5, 1, 3, 1, -5, -5, -5, -1, -5, -5, 2, 2, -5, -5];

        Assert.That(BeatTempo.Beats(logits), Is.EqualTo(new[] { 2, 10 }), "a quiet peak is no beat, and two equal answers are one");
    }

    [TestCase(60)]
    [TestCase(92.5)]
    [TestCase(124)]
    [TestCase(174)]
    public void ASteadyBeatGivesItsTempo(double bpm)
    {
        int[] Window(double start) => [.. Enumerable.Range(0, (int)(30 * bpm / 60)).Select(i => (int)Math.Round(start + i * 3000 / bpm))];

        // One beat is missed, as the model does in a break.
        var first = Window(7).ToList();
        first.RemoveAt(9);

        Assert.That(BeatTempo.Bpm([first, Window(3.3)]), Is.EqualTo(bpm).Within(0.5));
    }

    [Test]
    public void FewOrRandomBeatsGiveNoTempo()
    {
        var random = new Random(3);
        var at = 0;
        var speech = Enumerable.Range(0, 60).Select(_ => at += random.Next(5, 90)).ToArray();

        Assert.That(BeatTempo.Bpm([[10, 35, 60, 85]]), Is.Null);
        Assert.That(BeatTempo.Bpm([]), Is.Null);
        Assert.That(BeatTempo.Bpm([speech]), Is.Null);
    }

    [Test]
    public void AShortTrackIsRepeatedUntilItFillsAWindow()
    {
        var sound = new Spectrogram(SpectrogramRecipe.MusiCnn, 2, [1, 2, 3, 4, 5, 6]);

        Assert.That(SoundMath.Fill(sound, 5).Data, Is.EqualTo(new float[] { 1, 2, 3, 4, 5, 6, 1, 2, 3, 4 }));
        Assert.That(SoundMath.Fill(sound, 3), Is.SameAs(sound));
    }
}
