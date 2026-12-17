using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis;

public sealed class GeneratedAudioTests
{
    [Test]
    public async Task EffectiveBitrateIgnoresCoverAndHeadersAndV0RequiresAnEncoderPreset()
    {
        GeneratedAudio.Require("ffmpeg", "-version");
        GeneratedAudio.Require("ffprobe", "-version");
        GeneratedAudio.Require("lame", "--version");
        using var samples = new GeneratedAudio();
        var pcm = GeneratedAudio.Music(101, 12, rate: 48000);
        var noise = new Random(197);
        for (int i = 0; i < pcm.Length; i++) pcm[i] += (float)(noise.NextDouble() - 0.5) * 0.16f;
        var wav = samples.Write("master.wav", pcm, 48000, 2);
        var cbr = samples.PathFor("cbr.mp3");
        var v0 = samples.PathFor("v0.mp3");
        var noHeader = samples.PathFor("untagged-vbr.mp3");
        GeneratedAudio.Run("lame", "--silent", "-b", "320", wav, cbr);
        GeneratedAudio.Run("lame", "--silent", "-V0", wav, v0);
        Array.Clear(pcm, 0, 48000 * 2);
        var quietStart = samples.Write("quiet.wav", pcm, 48000, 2);
        GeneratedAudio.Run("lame", "--silent", "-t", "-V0", quietStart, noHeader);
        var plainCbr = samples.PathFor("plain-cbr.mp3");
        GeneratedAudio.Run("lame", "--silent", "-t", "-b", "320", wav, plainCbr);
        var reader = new TagReader(NullLogger<TagReader>.Instance, new LocalFileSystem());
        TagSnapshot Read(string path) => reader.Read(path, reader.Sniff(path));
        Assert.That(Read(cbr).Bitrate, Is.EqualTo(320));
        Assert.That(Read(plainCbr).Bitrate, Is.EqualTo(320));
        Assert.That(Read(v0).Bitrate, Is.EqualTo(new FileInfo(v0).Length * 8d / 12000).Within(3));
        var plain = Read(noHeader);
        var expected = new FileInfo(noHeader).Length * 8d / 12000;
        using (var stream = File.OpenRead(noHeader))
            Assert.That(Mp3Header.Read(stream).FrameKbps, Is.LessThan(expected / 2));
        Assert.That(plain.DurationMs, Is.EqualTo(12000).Within(60));
        Assert.That(plain.Bitrate, Is.EqualTo(expected).Within(2));

        await using var lib = await TempLibrary.CreateAsync();
        File.Copy(noHeader, lib.Lib("old.mp3"));
        await lib.ScanAsync();
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file SET bitrate=32,duration_ms=size/4,tech_recheck=1;
            UPDATE recording SET duration_ms=99999;
            """));
        var reads = lib.Tags.ReadCount;
        await lib.ScanAsync();
        Assert.That(lib.Tags.ReadCount, Is.EqualTo(reads));
        Assert.That(lib.Count("SELECT bitrate FROM file WHERE tech_recheck=0"), Is.EqualTo(expected).Within(2));
        Assert.That(lib.Count("SELECT duration_ms FROM file"), Is.EqualTo(12000).Within(60));
        Assert.That(lib.Count("SELECT duration_ms FROM recording"), Is.EqualTo(12000).Within(60));
        var aac = samples.Encode(wav, "aac.m4a", "-c:a", "aac", "-b:a", "128k");
        var opus = samples.Encode(wav, "opus.webm", "-c:a", "libopus", "-vbr", "off", "-b:a", "160k");

        // Insert an EBML attachment at the end of the Segment. Keep the WebM audio track and its packet sizes intact.
        var cover = samples.PathFor("cover.png");
        using (var image = File.Create(cover))
        {
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR42mP4DwABAQEAG7buVgAAAABJRU5ErkJggg==");
            image.Write(png);
            image.SetLength(2 * 1024 * 1024);
        }
        var webm = samples.PathFor("with-cover.webm");
        AttachCover(opus, webm, File.ReadAllBytes(cover));

        Assert.Multiple(() =>
        {
            var constant = Profile(cbr, "mp3", 320);
            Assert.That(constant.EffectiveBitrateKbps, Is.EqualTo(320).Within(1));
            Assert.That(constant.Nominal, Is.EqualTo(new NominalAudioProfile("mp3", 320, AudioBitrateMode.Constant)));
            Assert.That(Profile(v0, "mp3", null).Nominal.Mode, Is.EqualTo(AudioBitrateMode.LameV0));
            var variable = Profile(noHeader, "mp3", null);
            Assert.That(variable.Nominal.Mode, Is.Not.EqualTo(AudioBitrateMode.LameV0));
            Assert.That(variable.EffectiveBitrateKbps, Is.InRange(220, 320));
            Assert.That(Profile(aac, "aac", 128).EffectiveBitrateKbps, Is.EqualTo(128).Within(6));
            Assert.That(Profile(webm, "opus", 160).EffectiveBitrateKbps, Is.EqualTo(160).Within(1));
            Assert.That(new FileInfo(webm).Length - new FileInfo(opus).Length, Is.GreaterThanOrEqualTo(2 * 1024 * 1024));
        });
    }

    private static AudioFileProfile Profile(string path, string codec, int? bitrate)
    {
        var mode = AudioBitrateMode.Unknown;
        if (codec == "mp3")
        {
            using var source = File.OpenRead(path);
            mode = Mp3Header.Read(source).Mode;
        }
        var decoded = GeneratedAudio.Decode(path, packetCount: true);
        return AudioFileProfile.FromPackets(decoded.Bytes, decoded.Pcm.Length * 1000d / decoded.Channels / decoded.Rate,
            new(codec, bitrate, mode));
    }

    private static void AttachCover(string input, string output, byte[] cover)
    {
        var webm = File.ReadAllBytes(input);
        int segment = webm.AsSpan().IndexOf(new byte[] { 0x18, 0x53, 0x80, 0x67 });
        // FFmpeg uses an eight-byte Segment length. Switch to unknown length for the appended element.
        Assert.That(segment, Is.GreaterThan(0));
        Assert.That(webm[segment + 4], Is.EqualTo(1));
        webm.AsSpan(segment + 5, 7).Fill(255);
        using var stream = File.Create(output);
        stream.Write(webm);
        var file = Element([0x61, 0xA7], [
            .. Element([0x46, 0x6E], "cover.png"u8.ToArray()),
            .. Element([0x46, 0x60], "image/png"u8.ToArray()),
            .. Element([0x46, 0xAE], [1]),
            .. Element([0x46, 0x5C], cover),
        ]);
        stream.Write(Element([0x19, 0x41, 0xA4, 0x69], file));

        static byte[] Element(byte[] id, byte[] data) =>
            [.. id, (byte)(0x10 | data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, .. data];
    }

    [Test]
    public void NativeMeasurementAlignsAacAndOpusAndComparesARealLowPassTranscode()
    {
        if (!NativeLibrary.TryLoad("libpmaudio.so", out var handle))
        {
            if (Environment.GetEnvironmentVariable("POCKETMUSIC_NATIVE_TESTS") == "1") Assert.Fail("Missing host libpmaudio.so.");
            Assert.Ignore("The native sample check requires the host libpmaudio.so.");
        }
        NativeLibrary.Free(handle);
        GeneratedAudio.Require("ffmpeg", "-version");
        GeneratedAudio.Require("ffprobe", "-version");
        using var files = new GeneratedAudio();
        var audio = GeneratedAudio.Music(17, 66, 48000);
        // Add deterministic broad-band material so the original has content above the MP3 encoder's low pass.
        var noise = new Random(171);
        for (int i = 0; i < audio.Length; i++) audio[i] += (float)(noise.NextDouble() - 0.5) * 0.11f;
        var wav = files.Write("master.wav", audio, 48000, 2);
        var aac = files.Encode(wav, "master.m4a", "-c:a", "aac", "-b:a", "128k");
        var opus = files.Encode(wav, "master.opus", "-c:a", "libopus", "-b:a", "160k");
        var mp3 = files.Encode(wav, "lossy.mp3", "-c:a", "libmp3lame", "-b:a", "128k");
        var flac = files.Encode(mp3, "transcoded.flac", "-c:a", "flac");
        var encoded = Compare(aac, opus);
        Assert.That(encoded.WindowsAgree, Is.True);
        Assert.That(encoded.Coverage, Is.AtLeast(0.95));
        var band = Compare(flac, wav);
        Assert.That(band.CandidateBand.CutoffHz - band.CurrentBand.CutoffHz, Is.GreaterThanOrEqualTo(2000));
        Assert.That(band.CurrentBand.Confidence, Is.EqualTo(TranscodeConfidence.High));

        static CopyAlignment Compare(string current, string candidate)
        {
            var a = GeneratedAudio.Decode(current);
            var b = GeneratedAudio.Decode(candidate);
            using var first = GeneratedAudio.Analyze(a.Pcm, a.Rate, a.Channels).Analyzer;
            using var second = GeneratedAudio.Analyze(b.Pcm, b.Rate, b.Channels).Analyzer;
            return NativeAnalyzer.Compare(first, second);
        }
    }

    [Test]
    public void TheWholeTrackComparisonFindsAWordChangedAfterTheRecognitionWindow()
    {
        if (!NativeLibrary.TryLoad("libpmaudio.so", out var handle))
        {
            if (Environment.GetEnvironmentVariable("POCKETMUSIC_NATIVE_TESTS") == "1") Assert.Fail("Missing host libpmaudio.so.");
            Assert.Ignore("The native sample check requires the host libpmaudio.so.");
        }
        NativeLibrary.Free(handle);
        GeneratedAudio.Require("ffmpeg", "-version");
        GeneratedAudio.Require("ffprobe", "-version");
        const int rate = 44100;
        using var files = new GeneratedAudio();
        var audio = GeneratedAudio.Music(23, 150, rate);
        var noise = new Random(29);
        for (int i = 0; i < audio.Length; i++) audio[i] += (float)(noise.NextDouble() - 0.5) * 0.02f;
        // Four tenths of a second at 2:20, well after the two minutes the recognition fingerprint covers.
        var edited = (float[])audio.Clone();
        GeneratedAudio.Music(91, 1, rate).AsSpan(0, rate * 2 * 2 / 5).CopyTo(edited.AsSpan(140 * rate * 2));
        var master = files.Write("master.wav", audio, rate, 2);
        var current = files.Encode(master, "current.m4a", "-c:a", "aac", "-b:a", "128k");
        var same = files.Encode(master, "same.flac", "-c:a", "flac");
        var word = files.Encode(files.Write("edited.wav", edited, rate, 2), "edited.flac", "-c:a", "flac");

        var copy = Compare(current, same);
        var edit = Compare(current, word);
        Assert.Multiple(() =>
        {
            Assert.That(WholeTrackGate.Shipped.Check(copy), Is.Null, "the same master in another codec");
            Assert.That(edit.Alignment.WindowsAgree && edit.Alignment.Coverage >= 0.9, Is.True, "the windows of the fingerprint agree");
            Assert.That(edit.Alignment.Whole!.WorstWave, Is.LessThan(0.5));
            Assert.That(WholeTrackGate.Shipped.Check(edit), Is.EqualTo(CopyReason.Sound));
        });

        static ComparedCopies Compare(string current, string candidate)
        {
            var a = GeneratedAudio.Decode(current);
            var b = GeneratedAudio.Decode(candidate);
            var (first, firstAudio) = GeneratedAudio.Analyze(a.Pcm, a.Rate, a.Channels);
            using (first)
            {
                var (second, secondAudio) = GeneratedAudio.Analyze(b.Pcm, b.Rate, b.Channels);
                using (second)
                    return new(firstAudio, secondAudio, NativeAnalyzer.Compare(first, second));
            }
        }
    }

    [Test]
    public void ACheckpointStopsTheNativeComparison_AndAStreamOverTheBudgetIsNotCompared()
    {
        if (!NativeLibrary.TryLoad("libpmaudio.so", out var handle))
        {
            if (Environment.GetEnvironmentVariable("POCKETMUSIC_NATIVE_TESTS") == "1") Assert.Fail("Missing host libpmaudio.so.");
            Assert.Ignore("The comparison requires the host libpmaudio.so.");
        }
        NativeLibrary.Free(handle);
        const int rate = 16000;
        var audio = GeneratedAudio.Music(7, 72);
        var (first, measured) = GeneratedAudio.Analyze(audio, rate, 2);
        using var current = first;
        using var candidate = GeneratedAudio.Analyze(audio, rate, 2).Analyzer;
        var asked = 0;
        Assert.That(NativeAnalyzer.Compare(current, candidate, () => asked++).WindowsAgree, Is.True);
        Assert.That(asked, Is.GreaterThan(10));
        // Music begins in the middle of the comparison.
        var stopAt = asked / 2;
        asked = 0;
        Assert.Throws<OperationCanceledException>(() => NativeAnalyzer.Compare(current, candidate, () =>
        {
            if (++asked == stopAt) throw new OperationCanceledException();
        }));
        Assert.That(asked, Is.EqualTo(stopAt), "nothing more is measured");

        using var basic = new NativeAnalyzer(rate, 2, CopyComparison.Alignment);
        GeneratedAudio.Feed(basic, audio, 2);
        basic.Finish();
        Assert.That(NativeAnalyzer.Compare(basic, basic), Has.Property(nameof(CopyAlignment.WindowsAgree)).True
            .And.Property(nameof(CopyAlignment.Whole)).Null);

        using var longer = new NativeAnalyzer(rate, 2, CopyComparison.WholeTrack);
        for (var round = 0; round < 17; round++) GeneratedAudio.Feed(longer, audio, 2);
        Assert.That(longer.OverBudget, Is.True);
        Assert.That(longer.Finish().LoudnessLufs, Is.EqualTo(measured.LoudnessLufs).Within(0.2), "its quality is measured all the same");
        var pair = new ComparedCopies(measured, measured, NativeAnalyzer.Compare(current, longer));
        Assert.That(CopyVerdict.Verdict(pair, CopyVerdictTests.Edition, CopyVerdictTests.Edition, false, CopyVerdictTests.AllProofs),
            Is.EqualTo(new CopyVerification(CopyDecision.NeedsReview, CopyReason.Inconclusive)));
    }
}
