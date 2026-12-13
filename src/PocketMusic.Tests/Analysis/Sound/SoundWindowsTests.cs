using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// Which parts of a track are decoded for the models, and that their rows are those of the whole track.
/// </summary>
public sealed class SoundWindowsTests
{
    private const int Rate = 8000;

    private static SoundWindows? Plan(double seconds) => SoundWindows.Plan(DiscogsEffNet.Spec, (long)(seconds * 1000));

    [Test]
    public void AnOrdinaryTrackIsHeardInAtMostThirtyPartsThatHoldEveryRowTheModelsRead()
    {
        for (var seconds = 40.0; seconds < 1500; seconds += 7.3)
        {
            if (Plan(seconds) is not { } plan)
            {
                Assert.That(seconds, Is.LessThan(65), "thirty windows of 2 s leave gaps in a longer track");
                continue;
            }
            Assert.That(plan.Intervals, Has.Count.InRange(1, 30), $"{seconds} s");
            Assert.That(plan.Intervals[0].StartMs, Is.Zero, "the decoder starts with the stream");
            Assert.That(plan.Intervals[^1].EndMs, Is.LessThanOrEqualTo(plan.DurationMs));
            for (var i = 1; i < plan.Intervals.Count; i++)
                Assert.That(plan.Intervals[i].StartMs - plan.Intervals[i - 1].EndMs, Is.GreaterThan(SoundWindows.PrerollMs), "apart from each other");
            foreach (var input in plan.Inputs)
                foreach (var (start, length) in input.Parts)
                {
                    var step = SoundWindows.StepMs(input.Recipe);
                    var (from, to) = ((long)start * step, (long)(start + length - 1) * step);
                    Assert.That(start + length, Is.LessThanOrEqualTo(input.Frames));
                    Assert.That(plan.Intervals.Any(i => i.StartMs <= Math.Max(0, from - SoundWindows.MarginMs) && i.EndMs >= Math.Min(plan.DurationMs, to + SoundWindows.MarginMs)),
                        Is.True, $"{input.Recipe} row {start} of {seconds} s with the margin of the resampler and the transform");
                }
        }
    }

    [Test]
    public void AFourMinuteTrackIsDecodedByHalf()
    {
        var plan = Plan(240)!;

        Assert.That(plan.Intervals.Sum(i => i.EndMs - i.StartMs), Is.LessThan(110_000));
        Assert.That(plan.Inputs.Single(i => i.Recipe == SpectrogramRecipe.MusiCnn).Parts.Count(p => p.Length == DiscogsEffNet.PatchFrames), Is.EqualTo(30));
        Assert.That(plan.Intervals.Select(i => i.StartMs % SoundWindows.GridMs), Is.All.Zero);
    }

    [Test]
    public void EvenSmallGapsAreNotDecoded()
    {
        var plan = Plan(70)!;

        Assert.That(plan.Intervals, Has.Count.GreaterThan(1));
        Assert.That(plan.Intervals.Sum(i => i.EndMs - i.StartMs), Is.InRange(60_000, 69_000));
    }

    // Every rate and length gives the same windows to the pass over the whole file, which has the samples, and to the one over windows, which has only
    // the saved length. 11 525 364 samples at 48 kHz are 15 007 rows, and 240,112 s are 15 008: one window more to choose from.
    [TestCase(48000, 11_525_364)]
    [TestCase(48000, 11_520_000)]
    [TestCase(44100, 10_588_000)]
    [TestCase(22050, 1_377_000)]
    [TestCase(44100, 90_000)]
    public void ARoundedLengthDoesNotMoveTheWindows(int rate, long samples)
    {
        var moved = 0;
        for (var count = samples - 40; count <= samples + 40; count++)
        {
            var ms = (long)Math.Round(count * 1000d / rate);
            foreach (var (recipe, to, hop) in new[] { (SpectrogramRecipe.MusiCnn, 16000L, 256), (SpectrogramRecipe.BeatThis, 22050L, 441) })
            {
                var rows = (int)((count * to + rate - 1) / rate / hop) + 1;
                var whole = SoundWindows.Align(new(recipe, 1, [.. Enumerable.Repeat(1f, rows)]), ms);
                if (whole.Frames != rows) moved++;
                Assert.That(whole.Frames, Is.EqualTo(SoundWindows.Frames(recipe, ms)), $"{count} samples");
                Assert.That(whole.Data[..Math.Min(rows, whole.Frames)], Is.All.EqualTo(1f));
            }
        }
        if (samples == 11_525_364) Assert.That(moved, Is.Positive, "the case is at a boundary");
    }

    [Test]
    public void OnlyARoundingIsCorrected()
    {
        var sound = new Spectrogram(SpectrogramRecipe.MusiCnn, 1, new float[100]);

        Assert.That(SoundWindows.Align(sound, 99 * 16), Is.SameAs(sound));
        Assert.That(SoundWindows.Align(sound, 60_000), Is.SameAs(sound));
        Assert.That(SoundWindows.Align(new(SpectrogramRecipe.MusiCnn, 1, []), 1), Is.Not.Null.And.Property("Frames").Zero);
    }

    [TestCase(1.5, TestName = "ATrackShorterThanAWindowIsDecodedWhole")]
    [TestCase(2.1, TestName = "ATrackOfOneWindowIsDecodedWhole")]
    [TestCase(30, TestName = "AShortTrackIsDecodedWhole")]
    public void NothingIsSavedOnAShortTrack(double seconds) => Assert.That(Plan(seconds), Is.Null);

    [Test]
    public void WithoutALengthOrWithoutTheWindowsOfTheModelAFileIsDecodedWhole()
    {
        Assert.That(SoundWindows.Plan(DiscogsEffNet.Spec, null), Is.Null);
        Assert.That(SoundWindows.Plan(DiscogsEffNet.Spec, 0), Is.Null);
        Assert.That(SoundWindows.Plan(DiscogsEffNet.Spec with { Rows = null }, 240_000), Is.Null);
    }

    [Test]
    public void ALongTrackIsHeardUpToTheLimit()
    {
        var plan = Plan(3600)!;

        Assert.That(plan.Intervals[^1].EndMs, Is.LessThanOrEqualTo(SoundTuning.LongestSeconds * 1000L + SoundWindows.MarginMs));
        Assert.That(plan.Inputs.Select(i => i.Frames), Is.EqualTo(new[] { 56250, 45000 }));
    }

    [Test]
    public void TheMoodsAreHeardWhereTheVectorIs()
    {
        var patches = DiscogsEffNet.Patches(15001);
        var moods = DiscogsEffNet.MoodPatches(15001);

        Assert.That(moods, Has.Length.EqualTo(DiscogsEffNet.MostMoodPatches));
        Assert.That(moods[..^1], Is.SubsetOf(patches));
        Assert.That(moods[^1] + DiscogsEffNet.MoodPatchFrames, Is.LessThanOrEqualTo(15001));
        Assert.That(DiscogsEffNet.MoodPatches(1001), Is.EqualTo(SoundMath.Windows(1001, 187, 93, 10)), "a short track is heard everywhere");
        Assert.That(DiscogsEffNet.MoodPatches(186), Is.Empty);
    }

    [TestCase(1, 0)]
    [TestCase(2, 0)]
    [TestCase(2, 3)]
    public void OnlyTheWindowsAreDecodedAndTheirRowsAreThoseOfTheWholeTrack(int channels, int earlySeconds)
    {
        var plan = Plan(240)!;
        var source = new Source(240, channels) { EarlySeconds = earlySeconds };
        var makers = new List<Maker>();

        var inputs = Run(source, plan, makers)!;

        foreach (var (input, sound) in plan.Inputs.Zip(inputs))
        {
            Assert.That((sound.Recipe, sound.Frames, sound.Bands), Is.EqualTo((input.Recipe, input.Frames, 2)));
            var read = new bool[input.Frames];
            foreach (var (start, length) in input.Parts) Array.Fill(read, true, start, length);
            var hop = SoundWindows.StepMs(input.Recipe) * Rate / 1000;
            for (var row = 0; row < input.Frames; row++)
                Assert.That(sound.Data[row * 2], Is.EqualTo(read[row] ? row * hop : 0).Within(read[row] ? 1 : 0), $"{input.Recipe} row {row}");
        }
        Assert.That(source.Selected, Is.EqualTo(plan.Intervals));
        if (earlySeconds == 0) Assert.That(source.DecodedSeconds, Is.LessThan(125), "the file is not decoded whole");
        Assert.That(makers, Is.All.Property(nameof(Maker.Disposed)).True);
    }

    [Test]
    public void AStreamWhoseTimesDoNotBeginAtZeroIsCountedFromItsFirstSample()
    {
        var plan = Plan(240)!;

        var inputs = Run(new Source(240, 1) { OriginUs = 1_000_000 }, plan)!;

        var (start, _) = plan.Inputs[0].Parts[15];
        Assert.That(inputs[0].Data[start * 2], Is.EqualTo(start * 128).Within(1));
    }

    [Test]
    public void ADecoderThatCannotReachAWindowOrEndsBeforeItGivesNothing()
    {
        var plan = Plan(240)!;

        Assert.That(Run(new Source(240, 1) { LateMs = 500 }, plan), Is.Null, "the place it jumps to is after the window");
        Assert.That(Run(new Source(100, 1), plan), Is.Null, "the stream is shorter than the analysis said");
        Assert.That(Run(new Source(239.8, 1), plan), Is.Null);
        Assert.That(Run(new Source(239.92, 1), plan), Is.Not.Null, "codecs differ in the last samples");
    }

    [Test]
    public void APartInsideTheTrackThatBreaksOffGivesNothing()
    {
        var plan = Plan(240)!;

        Assert.That(Run(new Source(240, 1) { BreaksOffMs = 90 }, plan), Is.Null, "rows of the model would be silent");
        Assert.That(Run(new Source(240, 1) { BreaksOffMs = 30 }, plan), Is.Null);
        Assert.That(Run(new Source(240, 1), plan), Is.Not.Null);
    }

    [Test]
    public void AStopEndsThePassAndFreesWhatItHeld()
    {
        using var stop = new CancellationTokenSource();
        var makers = new List<Maker>();
        var source = new Source(240, 1) { BeforeRead = seconds => { if (seconds > 20) stop.Cancel(); } };

        Assert.Throws<OperationCanceledException>(() => Run(source, Plan(240)!, makers, stop.Token));

        Assert.That(makers, Is.Not.Empty.And.All.Property(nameof(Maker.Disposed)).True);
    }

    private static IReadOnlyList<Spectrogram>? Run(Source source, SoundWindows plan, List<Maker>? makers = null, CancellationToken token = default) =>
        WindowedDecode.Run(source, plan, token, (recipe, rate, channels) =>
        {
            var maker = new Maker(recipe, rate, channels);
            makers?.Add(maker);
            return maker;
        })?.Inputs;

    /// <summary>
    /// A track whose every sample is its own number, in packets of 20 ms.
    /// </summary>
    private sealed class Source(double seconds, int channels) : IPcmSource
    {
        private const int Packet = SoundWindowsTests.Rate / 50;
        private readonly long _length = (long)(seconds * SoundWindowsTests.Rate);
        private long _at, _end;

        internal long OriginUs { get; init; }
        internal int EarlySeconds { get; init; }
        internal int LateMs { get; init; }

        /// <summary>
        /// The fifth part ends this much too early.
        /// </summary>
        internal int BreaksOffMs { get; init; }

        internal Action<double>? BeforeRead { get; init; }
        internal List<SoundInterval> Selected { get; } = [];
        internal double DecodedSeconds { get; private set; }

        public int Rate => SoundWindowsTests.Rate;

        public int Channels => channels;

        public void Select(SoundInterval interval)
        {
            Selected.Add(interval);
            _end = (interval.EndMs - (Selected.Count == 5 ? BreaksOffMs : 0)) * Rate / 1000;
            if (interval.StartMs == 0) return;
            var start = interval.StartMs - SoundWindows.PrerollMs - EarlySeconds * 1000 + LateMs;
            _at = Math.Max(0, start * Rate / 1000 / Packet * Packet);
        }

        public bool Read(PcmSink sink)
        {
            BeforeRead?.Invoke((double)_at / Rate);
            var count = (int)Math.Min(Math.Min(Packet, _length - _at), Math.Max(0, BreaksOffMs > 0 ? _end - _at : Packet));
            if (count <= 0 || _at >= _end) return false;
            var pcm = new float[count * channels];
            for (var i = 0; i < pcm.Length; i++) pcm[i] = _at + i / channels;
            sink(OriginUs + _at * 1_000_000 / Rate, pcm);
            _at += count;
            DecodedSeconds += (double)count / Rate;
            return true;
        }
    }

    /// <summary>
    /// A row is the sample at its middle, as the rows of the native library are centred.
    /// </summary>
    private sealed class Maker(SpectrogramRecipe recipe, int rate, int channels) : ISpectrogramMaker
    {
        private readonly List<float> _samples = [];

        internal bool Disposed { get; private set; }

        public void Feed(ReadOnlySpan<float> pcm)
        {
            for (var i = 0; i < pcm.Length; i += channels) _samples.Add(pcm[i]);
        }

        public Spectrogram Finish()
        {
            var hop = SoundWindows.StepMs(recipe) * rate / 1000;
            return new(recipe, 2, [.. Enumerable.Range(0, _samples.Count / hop + 1).Select(row => _samples[Math.Min(row * hop, _samples.Count - 1)]).SelectMany(v => new[] { v, v })]);
        }

        public void Dispose() => Disposed = true;
    }
}
