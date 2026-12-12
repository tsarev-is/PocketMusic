using System.Runtime.InteropServices;
using System.Text.Json;
using PocketMusic.Android.Analysis;
using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The front end and the models against the reference: Essentia with the recipe of the model page, on the PC.
/// </summary>
/// <remarks>
/// The spectrogram needs the host build of <c>native/pmaudio</c>. The models are not in the repository: <c>POCKETMUSIC_SOUND_MODELS</c> names a folder
/// with the files of <see cref="DiscogsEffNet"/>, <c>POCKETMUSIC_SOUND_REFERENCE</c> a folder with <c>corpus-reference.json</c> and the tracks in
/// <c>corpus</c>. A test without its files is skipped. README.md, «Audio analysis», tells how to run them.
/// </remarks>
public sealed class SoundModelReferenceTests
{
    private static JsonElement ReadReference(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.Clone();
    }

    private static JsonElement Fixture() => ReadReference(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis", "stereo.sound.json"));

    private static float[] Floats(JsonElement values) => [.. values.EnumerateArray().Select(v => v.GetSingle())];

    private static void RequireHostLibrary()
    {
        if (NativeLibrary.TryLoad("libpmaudio.so", out var handle)) NativeLibrary.Free(handle);
        else if (Environment.GetEnvironmentVariable("POCKETMUSIC_NATIVE_TESTS") == "1") Assert.Fail("Missing host libpmaudio.so.");
        else Assert.Ignore("The sound reference checks require the Rust host library.");
    }

    private static string Folder(string variable)
    {
        var folder = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(folder)) Assert.Ignore($"{variable} is not set.");
        return folder!;
    }

    private static (float[] Pcm, int Rate, int Channels) ReadWav(string name)
    {
        // The fixtures have a 78-byte header: look for the data instead of assuming one.
        var bytes = File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis", name));
        var data = bytes.AsSpan().IndexOf("data"u8) + 8;
        var samples = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(data));
        var pcm = new float[samples.Length];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = samples[i] / 32768f;
        return (pcm, BitConverter.ToInt32(bytes, 24), BitConverter.ToInt16(bytes, 22));
    }

    private static Spectrogram Hear(SpectrogramRecipe recipe, float[] pcm, int rate, int channels, int block = 4096, int seconds = SoundTuning.LongestSeconds)
    {
        using var spectrogram = new NativeSpectrogram(recipe, rate, channels, seconds);
        for (var i = 0; i < pcm.Length; i += block * channels) spectrogram.Feed(pcm.AsSpan(i, Math.Min(block * channels, pcm.Length - i)));
        return spectrogram.Finish();
    }

    // As SoundAnalysis hands a whole track to the models.
    private static SoundDescription? Describe(IEmbeddingSession session, float[] pcm, int rate, int channels) =>
        session.Describe([.. DiscogsEffNet.Spec.Inputs.Select(recipe => SoundWindows.Align(Hear(recipe, pcm, rate, channels), Milliseconds(pcm, rate, channels)))], default);

    private static long Milliseconds(float[] pcm, int rate, int channels) => (long)Math.Round(pcm.Length / channels * 1000d / rate);

    [Test]
    public void TheSpectrogramIsTheOneOfTheModelPage()
    {
        // 48 kHz: another resampler, window, filter bank or logarithm misses the reference by a hundred times the tolerance.
        RequireHostLibrary();
        var (pcm, rate, channels) = ReadWav("stereo.wav");

        var spectrogram = Hear(SpectrogramRecipe.MusiCnn, pcm, rate, channels);

        Assert.That((rate, channels, spectrogram.Bands), Is.EqualTo((48000, 2, 96)));
        Assert.That(spectrogram.Frames, Is.EqualTo(1001));
        foreach (var row in Fixture().GetProperty("melRows").EnumerateObject())
            Assert.That(spectrogram.Data.AsSpan(int.Parse(row.Name) * 96, 96).ToArray(), Is.EqualTo(Floats(row.Value)).Within(0.002), "row " + row.Name);
    }

    [Test]
    public void ALongTrackIsHeardUpToTheLimitAndAShortOneGivesFewRows()
    {
        RequireHostLibrary();
        var (pcm, rate, channels) = ReadWav("stereo.wav");
        using var limited = new NativeSpectrogram(SpectrogramRecipe.BeatThis, rate, channels, seconds: 10);
        limited.Feed(pcm.AsSpan(0, rate * channels * 9));
        Assert.That(limited.IsFull, Is.False);
        limited.Feed(pcm.AsSpan(rate * channels * 9));
        Assert.That(limited.IsFull, Is.True);
        Assert.That(limited.Finish().Frames, Is.EqualTo(500));

        Assert.That(Hear(SpectrogramRecipe.MusiCnn, pcm[..(rate * channels * 3 / 2)], rate, channels).Frames, Is.LessThan(DiscogsEffNet.PatchFrames), "1,5 s");
        Assert.Throws<NotSupportedException>(() => _ = new NativeSpectrogram(SpectrogramRecipe.MusiCnn, 1000, 2));
    }

    /// <summary>
    /// Decoded samples that can be read in parts. After a jump their times may be off by some frames, as those of the codecs are.
    /// </summary>
    private sealed class PcmSource(float[] pcm, int rate, int channels, int shift = 0) : IPcmSource
    {
        private long _at, _end;
        private int _shift;

        public int Rate => rate;

        public int Channels => channels;

        public void Select(SoundInterval interval)
        {
            _end = interval.EndMs * rate / 1000;
            if (interval.StartMs == 0) return;
            _at = (interval.StartMs - SoundWindows.PrerollMs) * rate / 1000;
            _shift = shift;
        }

        public bool Read(PcmSink sink)
        {
            var count = (int)Math.Min(1152, pcm.Length / channels - _at);
            if (count <= 0 || _at >= _end + Math.Abs(shift)) return false;
            sink((long)Math.Round((_at + _shift) * 1e6 / rate), pcm.AsSpan((int)_at * channels, count * channels));
            _at += count;
            return true;
        }
    }

    private static SoundWindows PlanFor(float[] pcm, int rate, int channels) => SoundWindows.Plan(DiscogsEffNet.Spec, Milliseconds(pcm, rate, channels))!;

    [TestCase(44100, 2)]
    [TestCase(48000, 1)]
    [TestCase(22050, 1)]
    public void TheRowsOfTheWindowsAreThoseOfTheWholeTrack(int rate, int channels)
    {
        RequireHostLibrary();
        var pcm = GeneratedAudio.Music(7, 130, rate, channels);
        var plan = PlanFor(pcm, rate, channels);

        var inputs = WindowedDecode.Run(new PcmSource(pcm, rate, channels), plan, default)!.Value.Inputs;

        Assert.That(plan.Intervals, Has.Count.GreaterThan(10));
        foreach (var (input, windowed) in plan.Inputs.Zip(inputs))
        {
            var whole = SoundWindows.Align(Hear(input.Recipe, pcm, rate, channels), plan.DurationMs);
            Assert.That((windowed.Frames, windowed.Bands), Is.EqualTo((whole.Frames, whole.Bands)));
            var (worst, sum, count) = (0d, 0d, 0);
            foreach (var (start, length) in input.Parts)
                for (var i = start * whole.Bands; i < (start + length) * whole.Bands; i++, count++)
                {
                    var difference = Math.Abs(whole.Data[i] - windowed.Data[i]);
                    worst = Math.Max(worst, difference);
                    sum += difference;
                }
            TestContext.Out.WriteLine(FormattableString.Invariant($"{input.Recipe}: worst {worst:0.0000}, mean {sum / count:0.000000}"));
            // The linear resampler keeps its step in single precision, so the two passes drift apart by a fraction of a sample.
            Assert.That(sum / count, Is.LessThan(0.001), input.Recipe.ToString());
            Assert.That(worst, Is.LessThan(0.1), input.Recipe.ToString());
        }
    }

    [Test]
    public void ATrackWhoseRoundedLengthHasARowMoreKeepsItsVector()
    {
        RequireHostLibrary();
        using var session = new OnnxEmbeddingModel().Open(Folder("POCKETMUSIC_SOUND_MODELS"));
        // The whole track has 15 007 rows, its length in milliseconds means 15 008: without Align half of the windows lie elsewhere.
        var pcm = GeneratedAudio.Music(11, 241, 48000, 1)[..11_525_364];
        Assert.That(Hear(SpectrogramRecipe.MusiCnn, pcm, 48000, 1).Frames, Is.EqualTo(15007));
        var plan = PlanFor(pcm, 48000, 1);
        Assert.That(plan.Inputs[0].Frames, Is.EqualTo(15008));

        var windowed = session.Describe(WindowedDecode.Run(new PcmSource(pcm, 48000, 1), plan, default)!.Value.Inputs, default)!;

        var cosine = SoundMath.Cosine(windowed.Vector, Describe(session, pcm, 48000, 1)!.Vector);
        TestContext.Out.WriteLine(FormattableString.Invariant($"cosine {cosine:0.000000}"));
        Assert.That(cosine, Is.GreaterThan(0.999));
    }

    [Test]
    public void TheModelsAnswerAsTheReferenceWithoutTelemetry()
    {
        RequireHostLibrary();
        var models = Folder("POCKETMUSIC_SOUND_MODELS");
        var (pcm, rate, channels) = ReadWav("stereo.wav");
        using var session = new OnnxEmbeddingModel().Open(models);

        Assert.That(OnnxRuntimeHost.ReadSwitch(), Is.EqualTo("1"), "set before the runtime was loaded");
        var sound = Describe(session, pcm, rate, channels)!;

        var reference = Fixture();
        Assert.That(sound.Vector, Has.Length.EqualTo(DiscogsEffNet.Spec.VectorSize));
        Assert.That(SoundMath.Cosine(sound.Vector, Floats(reference.GetProperty("vector"))), Is.GreaterThan(0.9999));
        Assert.That(sound.Spread, Is.GreaterThan(0));
        AssertDescription(sound, reference, 0.002);
        Assert.That(Describe(session, pcm[..(rate * channels * 3 / 2)], rate, channels), Is.Null, "1,5 s is shorter than a window");
    }

    // A window of the vector is 128 rows (2,0 s), one of the arousal 187 rows (3,0 s).
    [TestCase(127, false)]
    [TestCase(128, true)]
    [TestCase(186, true)]
    [TestCase(187, true)]
    public void AShortTrackHasAllItsDescriptionsFromTheFirstWindowOn(int rows, bool described)
    {
        RequireHostLibrary();
        using var session = new OnnxEmbeddingModel().Open(Folder("POCKETMUSIC_SOUND_MODELS"));
        var (pcm, rate, channels) = ReadWav("stereo.wav");
        var inputs = DiscogsEffNet.Spec.Inputs.Select(recipe => Hear(recipe, pcm[..(rate * channels * 3)], rate, channels))
            .Select(input => input.Recipe == SpectrogramRecipe.MusiCnn ? input with { Data = input.Data[..(rows * input.Bands)] } : input).ToList();

        var sound = session.Describe(inputs, default);

        Assert.That(sound is not null, Is.EqualTo(described));
        if (sound is null) return;
        Assert.That(sound.Arousal, Is.InRange(1, 9));
        Assert.That(sound.Valence, Is.InRange(1, 9));
        Assert.That(sound.Styles, Has.Count.EqualTo(SoundTuning.Styles));
    }

    [Test]
    public void ATrackWithoutABeatHasEveryDescriptionButTheTempo()
    {
        RequireHostLibrary();
        using var session = new OnnxEmbeddingModel().Open(Folder("POCKETMUSIC_SOUND_MODELS"));
        // A chord that swells slowly for forty seconds.
        var pcm = new float[40 * 44100];
        for (var i = 0; i < pcm.Length; i++)
        {
            var t = i / 44100.0;
            pcm[i] = (float)(0.1 * (1 + Math.Sin(Math.Tau * 0.03 * t)) * (Math.Sin(Math.Tau * 220 * t) + Math.Sin(Math.Tau * 277.2 * t) + Math.Sin(Math.Tau * 329.6 * t)));
        }

        var sound = Describe(session, pcm, 44100, 1)!;

        Assert.That(sound.Bpm, Is.Null);
        Assert.That((sound.Arousal, sound.Valence), Is.Not.EqualTo(((double?)null, (double?)null)));
    }

    private static void AssertDescription(SoundDescription sound, JsonElement reference, double tolerance)
    {
        var styles = DiscogsEffNet.ReadStyles();
        var expected = reference.GetProperty("styles").EnumerateArray().Select(s => (Name: styles[s[0].GetInt32()], Score: s[1].GetDouble())).ToList();
        double Of(string name) => reference.GetProperty(name).GetDouble();
        Assert.Multiple(() =>
        {
            Assert.That(sound.Moods.Aggressive, Is.EqualTo(Of("mood_aggressive")).Within(tolerance), "aggressive");
            Assert.That(sound.Moods.Happy, Is.EqualTo(Of("mood_happy")).Within(tolerance), "happy");
            Assert.That(sound.Moods.Party, Is.EqualTo(Of("mood_party")).Within(tolerance), "party");
            Assert.That(sound.Moods.Relaxed, Is.EqualTo(Of("mood_relaxed")).Within(tolerance), "relaxed");
            Assert.That(sound.Moods.Sad, Is.EqualTo(Of("mood_sad")).Within(tolerance), "sad");
            Assert.That(sound.Dance, Is.EqualTo(Of("danceability")).Within(tolerance), "dance");
            Assert.That(sound.Voice, Is.EqualTo(Of("voice_instrumental")).Within(tolerance), "voice");
            // On a scale from 1 to 9.
            Assert.That(sound.Arousal, Is.EqualTo(Of("arousal")).Within(tolerance * 10), "arousal");
            Assert.That(sound.Valence, Is.EqualTo(Of("valence")).Within(tolerance * 10), "valence");
            // Two styles may be equally likely: the surest one of the reference is among the five, with its score.
            Assert.That(sound.Styles.SingleOrDefault(s => s.Name == expected[0].Name)?.Score, Is.EqualTo(expected[0].Score).Within(tolerance), expected[0].Name);
        });
    }

    [TestCase(90)]
    [TestCase(124)]
    [TestCase(150)]
    public void TheTempoOfADrumPatternIsFound(int bpm)
    {
        RequireHostLibrary();
        using var session = new OnnxEmbeddingModel().Open(Folder("POCKETMUSIC_SOUND_MODELS"));

        var sound = Describe(session, Drums(bpm, 70), 44100, 1)!;

        Assert.That(sound.Bpm, Is.EqualTo(bpm).Within(1));
    }

    // A kick on every beat, a snare on every second one and a hat between them.
    private static float[] Drums(int bpm, int seconds)
    {
        const int rate = 44100;
        var pcm = new float[seconds * rate];
        var random = new Random(bpm);
        void Hit(double at, double length, Func<double, double> wave)
        {
            var start = (int)(at * rate);
            for (var i = 0; i < length * rate && start + i < pcm.Length; i++) pcm[start + i] += (float)(wave((double)i / rate) * Math.Exp(-6 * i / (length * rate)));
        }
        for (var beat = 0; beat * 60.0 / bpm < seconds; beat++)
        {
            var at = beat * 60.0 / bpm;
            Hit(at, 0.25, t => 0.7 * Math.Sin(Math.Tau * (50 + 60 * Math.Exp(-30 * t)) * t));
            if (beat % 2 == 1) Hit(at, 0.15, _ => 0.3 * (random.NextDouble() * 2 - 1));
            Hit(at + 30.0 / bpm, 0.04, _ => 0.12 * (random.NextDouble() * 2 - 1));
        }
        return pcm;
    }

    [Test]
    public void EveryTrackOfTheCorpusReachesCosine099()
    {
        RequireHostLibrary();
        var models = Folder("POCKETMUSIC_SOUND_MODELS");
        var corpus = Folder("POCKETMUSIC_SOUND_REFERENCE");
        GeneratedAudio.Require("ffmpeg", "-version");
        using var session = new OnnxEmbeddingModel().Open(models);
        var missed = new List<string>();
        var reference = ReadReference(Path.Combine(corpus, "corpus-reference.json")).EnumerateObject().ToList();
        Assert.That(reference.Select(track => track.Name).ToList(), Is.Unique.And.Count.EqualTo(20), "the reference corpus");
        foreach (var track in reference)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (pcm, rate, channels, _) = GeneratedAudio.Decode(Path.Combine(corpus, "corpus", track.Name));
            var decoded = clock.Elapsed;
            var inputs = DiscogsEffNet.Spec.Inputs.Select(recipe => Hear(recipe, pcm, rate, channels)).ToList();
            var heard = clock.Elapsed;
            var sound = session.Describe(inputs, default)!;
            var cosine = SoundMath.Cosine(sound.Vector, Floats(track.Value.GetProperty("vector")));
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"{track.Name}\t{cosine:0.000000}\t{sound.Bpm}\tdecode {decoded.TotalSeconds:0.00}\tmel {(heard - decoded).TotalSeconds:0.00}\tmodels {(clock.Elapsed - heard).TotalSeconds:0.00}"));
            if (!(double.IsFinite(cosine) && cosine >= 0.99)) missed.Add(track.Name);
            // The reference hears every window of the track, the app thirty: the answers of the heads may differ by that much.
            AssertDescription(sound, track.Value, 0.15);
        }
        Assert.That(missed, Is.Empty);
    }

    // After a jump the times of a codec may be off by its delay and that of the encoder: 1105 samples of MP3, 2112 of AAC. Every fourth track is enough
    // for that: three runs over the corpus are longer than a test may take.
    [TestCase(0, 1)]
    [TestCase(1105, 4)]
    [TestCase(-2112, 4)]
    public void TheCorpusSoundsTheSameByItsWindows(int shift, int every)
    {
        RequireHostLibrary();
        var models = Folder("POCKETMUSIC_SOUND_MODELS");
        var corpus = Folder("POCKETMUSIC_SOUND_REFERENCE");
        GeneratedAudio.Require("ffmpeg", "-version");
        using var session = new OnnxEmbeddingModel().Open(models);
        var missed = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(corpus, "corpus")).Order().Where((_, i) => i % every == 0))
        {
            var (pcm, rate, channels, _) = GeneratedAudio.Decode(path);
            var plan = PlanFor(pcm, rate, channels);
            var windowed = session.Describe(WindowedDecode.Run(new PcmSource(pcm, rate, channels, shift), plan, default)!.Value.Inputs, default)!;
            var whole = Describe(session, pcm, rate, channels)!;
            var cosine = SoundMath.Cosine(windowed.Vector, whole.Vector);
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"{Path.GetFileName(path)}\t{cosine:0.000000}\t{whole.Bpm} {windowed.Bpm}\t{whole.Arousal:0.00} {windowed.Arousal:0.00}\t{plan.Intervals.Count} windows\t{plan.Intervals.Sum(i => i.EndMs - i.StartMs) / 1000d:0} of {plan.DurationMs / 1000d:0} s"));
            if (!(cosine >= 0.99)) missed.Add(Path.GetFileName(path));
            Assert.That(plan.Intervals, Has.Count.LessThanOrEqualTo(30));
            // On a scale from 1 to 9.
            Assert.That(windowed.Arousal, Is.EqualTo(whole.Arousal).Within(shift == 0 ? 0.05 : 0.5));
        }
        Assert.That(missed, Is.Empty);
    }
}
