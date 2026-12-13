using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

public sealed class NativeMeasurementsTests
{
    [SetUp]
    public void RequireHostLibrary()
    {
        if (NativeLibrary.TryLoad("libpmaudio.so", out var handle)) NativeLibrary.Free(handle);
        else if (Environment.GetEnvironmentVariable("POCKETMUSIC_NATIVE_TESTS") == "1") Assert.Fail("Missing host libpmaudio.so.");
        else Assert.Ignore("The optional native reference checks require the Rust host library.");
    }

    [TestCase("reference", 11025, 1)]
    [TestCase("stereo", 48000, 2)]
    public void SamePcmMatchesFfmpegAndFpcalc(string fixture, int rate, int channels)
    {
        var folder = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "analysis");
        using var pcm = new BinaryReader(File.OpenRead(Path.Combine(folder, fixture + ".wav")));
        pcm.BaseStream.Position = 12;
        while (new string(pcm.ReadChars(4)) != "data")
        {
            var length = pcm.ReadUInt32();
            pcm.BaseStream.Seek(length + length % 2, SeekOrigin.Current);
        }
        var samples = pcm.ReadInt32() / 2;
        using var analyzer = new NativeAnalyzer(rate, channels);
        var buffer = new float[511 * channels];
        for (int offset = 0; offset < samples; offset += buffer.Length)
        {
            int length = Math.Min(samples - offset, buffer.Length);
            for (int i = 0; i < length; i++) buffer[i] = pcm.ReadInt16() / 32768f;
            analyzer.Feed(buffer.AsSpan(0, length));
        }

        var result = analyzer.Finish();
        string reference = File.ReadAllText(Path.Combine(folder, fixture + ".ebu.txt"));
        double Reference(string field) => double.Parse(Regex.Match(reference, field + @":\s+([-\d.]+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, fixture + ".fp.json")));
        var expected = json.RootElement.GetProperty("fingerprint").EnumerateArray().Select(e => e.GetUInt32()).ToArray();
        var actual = DecodeFingerprint(result.Fingerprint!);
        var errors = Math.Abs(expected.Length - actual.Length) * 32 + expected.Zip(actual, (a, b) => BitOperations.PopCount(a ^ b)).Sum();
        Assert.Multiple(() =>
        {
            Assert.That(result.LoudnessLufs, Is.EqualTo(Reference("I")).Within(0.1));
            Assert.That(20 * Math.Log10(result.TruePeak), Is.EqualTo(Reference("Peak")).Within(0.2));
            Assert.That(1 - errors / (32d * Math.Max(expected.Length, actual.Length)), Is.AtLeast(0.95));
            Assert.That(result.DurationMs, Is.EqualTo(16000));
            Assert.That(result.Histogram.Sum(x => (long)x), Is.GreaterThan(100));
        });
    }

    // Chromaprint encodes the XOR between successive words as distances between set bits.
    private static uint[] DecodeFingerprint(string fingerprint)
    {
        var data = System.Buffers.Text.Base64Url.DecodeFromChars(fingerprint);
        var words = new uint[(data[1] << 16) | (data[2] << 8) | data[3]];
        int offset = 32;
        int ReadBits(int width)
        {
            int value = 0;
            for (int i = 0; i < width; i++, offset++)
                value |= ((data[offset / 8] >> (offset % 8)) & 1) << i;
            return value;
        }
        var distances = new List<int>();
        for (int n = 0; n < words.Length;)
        {
            int distance = ReadBits(3);
            distances.Add(distance);
            if (distance == 0) n++;
        }
        offset = (offset + 7) / 8 * 8;
        int bit = 0, index = 0;
        uint word = 0;
        foreach (var distance in distances)
        {
            if (distance == 0) { words[index++] = word; bit = 0; }
            else { bit += distance == 7 ? 7 + ReadBits(5) : distance; word ^= 1u << (bit - 1); }
        }
        return words;
    }

    [TestCase(16000)]
    [TestCase(19000)]
    public void MeasuresBandLimitedNoise(int cutoff)
    {
        const int length = 4096, rate = 48000;
        var random = new Random(281);
        var signal = new float[length];
        for (int bin = 1; bin * rate / length <= cutoff; bin++)
        {
            double phase = random.NextDouble() * Math.Tau;
            for (var i = 0; i < length; i++)
                signal[i] += (float)(Math.Cos(Math.Tau * bin * i / length + phase) / 256);
        }
        using var analyzer = new NativeAnalyzer(rate, 1);
        for (int i = 0; i < 10; i++) analyzer.Feed(signal);
        Assert.That(analyzer.Finish().BandLimitHz, Is.EqualTo(cutoff).Within(30));
    }

    [TestCase(30, true, false)]
    [TestCase(4, false, false)]
    [TestCase(5, false, true)]
    public void OnlyAudibleStreamsOfAtLeastFiveSecondsProduceFingerprints(int seconds, bool silent, bool fingerprint)
    {
        const int rate = 11025;
        using var analyzer = new NativeAnalyzer(rate, 1);
        var pcm = new float[rate];
        if (!silent)
            for (int i = 0; i < rate; i++) pcm[i] = (float)Math.Sin(2 * Math.PI * 440 * i / rate);
        for (int i = 0; i < seconds; i++) analyzer.Feed(pcm);
        var result = analyzer.Finish();
        Assert.That(result.Fingerprint != null, Is.EqualTo(fingerprint));
        Assert.That(result.DurationMs, Is.EqualTo(seconds * 1000));
        Assert.That(result.LoudnessLufs == null, Is.EqualTo(silent));
    }

    [Test]
    public void ShortSilenceHasNoGainBandOrFingerprint()
    {
        using var analyzer = new NativeAnalyzer(44100, 2);
        analyzer.Feed(new float[2048]);
        var result = analyzer.Finish();
        Assert.That((result.TrackGain, result.BandLimitHz, result.Fingerprint), Is.EqualTo(((double?)null, (int?)null, (string?)null)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void V3ReadsTheSameKeyAndEnvelopeWithAndWithoutTheOtherMeasurements(bool transitionsOnly)
    {
        const int rate = 11025;
        using var analyzer = new NativeAnalyzer(rate, 1, transitionsOnly: transitionsOnly);
        var silence = new float[rate];
        analyzer.Feed(silence);
        var chord = Enumerable.Range(0, rate).Select(i =>
        {
            double phase = Math.Tau * i / rate;
            return (float)(0.2 * (Math.Sin(220 * phase) + Math.Sin(261.63 * phase) + Math.Sin(329.63 * phase)));
        }).ToArray();
        for (int i = 0; i < 10; i++) analyzer.Feed(chord);
        analyzer.Feed(silence);
        var result = analyzer.Finish();
        Assert.That(result.AnalyzerVersion, Is.EqualTo(3));
        var facts = result.Transition!;
        Assert.That((facts.Key, facts.Minor, facts.HasKey), Is.EqualTo((9, true, true)));
        Assert.That((facts.AudibleStartMs, facts.AudibleEndMs, facts.OutroStartMs), Is.EqualTo((1000, 11000, 11000)));
        Assert.That(result.LoudnessLufs.HasValue, Is.EqualTo(!transitionsOnly));
    }
}
