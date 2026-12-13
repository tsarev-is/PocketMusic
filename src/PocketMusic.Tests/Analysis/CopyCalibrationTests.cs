using System.Runtime.InteropServices;
using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

public sealed class CopyCalibrationTests
{
    private const int Rate = 16000;
    private const int Channels = 2;
    private const int FramesPerSecond = Rate * Channels;

    [Test, Explicit("Generated public calibration corpus. Requires ffmpeg and the host libpmaudio.")]
    public void PublicGeneratedCorpus()
    {
        Assert.That(NativeLibrary.TryLoad("libpmaudio.so", out var handle), Is.True, "Missing host libpmaudio.so");
        NativeLibrary.Free(handle);
        GeneratedAudio.Require("ffmpeg", "-version");
        GeneratedAudio.Require("ffprobe", "-version");

        var evidenceClasses = Enum.GetValues<CopyEvidence>();
        var positives = evidenceClasses.ToDictionary(e => e, _ => 0);
        var falseAccepts = evidenceClasses.ToDictionary(e => e, _ => 0);
        var byEdit = new SortedDictionary<string, int>(StringComparer.Ordinal);
        const int tracks = 10;
        int negatives = 0, acceptedPairs = 0, shippedFalseAccepts = 0;
        using var files = new GeneratedAudio();
        for (int seed = 1; seed <= tracks; seed++)
        {
            var original = GeneratedAudio.Music(seed, 72);
            var other = GeneratedAudio.Music(seed + 500, 7);
            var path = files.Write("original.wav", original, Rate, Channels);
            var aac = files.Encode(path, "current.m4a", "-c:a", "aac", "-b:a", "128k");
            var opus = files.Encode(path, "candidate.opus", "-c:a", "libopus", "-b:a", "160k");
            var mp3 = files.Encode(path, "candidate.mp3", "-c:a", "libmp3lame", "-b:a", "192k");

            var (reference, referenceAudio) = AnalyzeFile(aac);
            using (reference)
            {
                var (alternate, alternateAudio) = AnalyzeFile(seed % 2 == 0 ? opus : mp3);
                using (alternate)
                {
                    var pair = new ComparedCopies(referenceAudio, alternateAudio, NativeAnalyzer.Compare(reference, alternate));
                    foreach (var proof in evidenceClasses.Where(e => e != CopyEvidence.YouTubeCounterpart))
                        if (Accepts(proof, pair)) positives[proof]++;
                }

                var clip = other[..(4 * FramesPerSecond)].Concat(original).ToArray();
                var clipFile = files.Write("clip.wav", clip, Rate, Channels);
                var (clipAudio, clipMetrics) = AnalyzeFile(files.Encode(clipFile, "clip.opus", "-c:a", "libopus", "-b:a", "160k"));
                using (clipAudio)
                    if (Accepts(CopyEvidence.YouTubeCounterpart, new(referenceAudio, clipMetrics, NativeAnalyzer.Compare(reference, clipAudio))))
                        positives[CopyEvidence.YouTubeCounterpart]++;

                foreach (var (name, pcm, channels, labels, rating) in Edits(original, other))
                {
                    var (candidate, measurements) = GeneratedAudio.Analyze(pcm, Rate, channels);
                    using (candidate)
                    {
                        negatives++;
                        var pair = new ComparedCopies(referenceAudio, measurements, NativeAnalyzer.Compare(reference, candidate));
                        bool accepted = false;
                        foreach (var proof in evidenceClasses)
                        {
                            if (Accepts(proof, pair, labels, rating, shipped: true)) shippedFalseAccepts++;
                            if (!Accepts(proof, pair, labels, rating)) continue;
                            accepted = true;
                            falseAccepts[proof]++;
                        }
                        if (accepted)
                        {
                            acceptedPairs++;
                            byEdit[name] = byEdit.GetValueOrDefault(name) + 1;
                        }
                    }
                }
            }
        }

        Assert.That(negatives, Is.GreaterThanOrEqualTo(100));
        var measured = CopyCalibration.FromRun(acceptedPairs,
            positives[CopyEvidence.SameEdition] / (double)tracks,
            positives[CopyEvidence.YouTubeCounterpart] / (double)tracks,
            positives[CopyEvidence.SameMaster] / (double)tracks);
        TestContext.Out.WriteLine($"Verifier {CopyVerdict.VerifierVersion}: {acceptedPairs}/{negatives} distinct negatives accepted before the calibration gate.");
        foreach (var proof in evidenceClasses)
            TestContext.Out.WriteLine($"{proof}: positives {positives[proof]}/{tracks}, false accepts {falseAccepts[proof]}/{negatives}.");
        foreach (var (edit, count) in byEdit)
            TestContext.Out.WriteLine($"{edit}: {count}/{tracks} false accepts across one or more classes.");
        Assert.That(shippedFalseAccepts, Is.Zero);
        Assert.That(CopyVerdict.CalibrationPassed, Is.EqualTo(measured.Passed));
        if (acceptedPairs > 0) Assert.That(CopyVerdict.CalibrationPassed, Is.False);
    }

    private static bool Accepts(CopyEvidence proof, ComparedCopies pair,
        CopyVersionLabels labels = CopyVersionLabels.None, LyricsContentRating rating = LyricsContentRating.Clean, bool shipped = false)
    {
        var current = proof switch
        {
            CopyEvidence.SameEdition => CopyVerdictTests.Edition,
            CopyEvidence.SameMaster => CopyVerdictTests.Master,
            _ => CopyVerdictTests.Track,
        };
        var candidate = current with { Labels = labels, ContentRating = rating };
        var calibrated = new CopyCalibration(true, proof == CopyEvidence.SameEdition,
            proof == CopyEvidence.YouTubeCounterpart, proof == CopyEvidence.SameMaster);
        return CopyVerdict.Verdict(pair, current, candidate, proof == CopyEvidence.YouTubeCounterpart,
            shipped ? CopyCalibration.Shipped : calibrated).Decision == CopyDecision.SameVersion;
    }

    private static (NativeAnalyzer, AudioMeasurements) AnalyzeFile(string file)
    {
        var audio = GeneratedAudio.Decode(file);
        return GeneratedAudio.Analyze(audio.Pcm, audio.Rate, audio.Channels);
    }

    private static IEnumerable<(string, float[], int, CopyVersionLabels, LyricsContentRating)> Edits(float[] original, float[] other)
    {
        const LyricsContentRating clean = LyricsContentRating.Clean;
        const CopyVersionLabels unmarked = CopyVersionLabels.None;

        var live = (float[])original.Clone();
        for (int i = 3200; i < live.Length; i++) live[i] = original[i] * 0.79f + original[i - 3200] * 0.28f;
        yield return ("Live room", live, 2, CopyVersionLabels.Live, clean);
        yield return ("Radio edit", original[..(30 * FramesPerSecond)].Concat(original[(34 * FramesPerSecond)..]).ToArray(),
            2, CopyVersionLabels.RadioEdit, clean);

        // A short voiced replacement with two moving formants substitutes one synthetic word.
        var word = (float[])original.Clone();
        const int wordFrames = Rate * 3 / 10;
        for (int frame = 0; frame < wordFrames; frame++)
        {
            double t = (double)frame / Rate;
            var voiced = (float)(0.24 * Math.Sin(Math.PI * frame / wordFrames)
                * (Math.Sin(Math.Tau * (390 + 900 * t) * t) + 0.25 * Math.Sin(Math.Tau * (1400 - 750 * t) * t)));
            for (int channel = 0; channel < 2; channel++)
                word[35 * FramesPerSecond + frame * 2 + channel] = voiced;
        }
        yield return ("Rated one-word edit", word, 2, unmarked, LyricsContentRating.Explicit);
        yield return ("Undeclared one-word edit", word, 2, unmarked, clean);

        // Equal source power after EQ, checked again with the analyzer and corrected to within the 1 LU rule.
        var remaster = (float[])original.Clone();
        for (int i = 2; i < remaster.Length; i++) remaster[i] = original[i] + 0.74f * (original[i] - original[i - 2]);
        var (oldMeter, oldAudio) = GeneratedAudio.Analyze(original, Rate, Channels);
        using (oldMeter)
        {
            var (newMeter, newAudio) = GeneratedAudio.Analyze(remaster, Rate, Channels);
            using (newMeter)
            {
                var gain = (float)Math.Pow(10, (oldAudio.LoudnessLufs!.Value - newAudio.LoudnessLufs!.Value) / 20);
                for (int i = 0; i < remaster.Length; i++) remaster[i] *= gain;
            }
        }
        yield return ("Unmarked loudness-matched remaster", remaster, 2, unmarked, clean);
        yield return ("Changed intro", WithExcerpt(original, other, 0, 4), 2, unmarked, clean);
        yield return ("Changed ending", WithExcerpt(original, other, 68, 4), 2, unmarked, clean);

        var mono = new float[original.Length / 2];
        for (int i = 0; i < mono.Length; i++) mono[i] = (original[2 * i] + original[2 * i + 1]) / 2;
        yield return ("Mono fold-down", mono, 1, unmarked, clean);
        yield return ("Clipped", original.Select(x => Math.Clamp(x, -0.13f, 0.13f) * 1.65f).ToArray(), 2, unmarked, clean);
        yield return ("Four-second internal edit", WithExcerpt(original, other, 34, 4), 2, unmarked, clean);
        yield return ("Six-second alternative mix", WithExcerpt(original, other, 30, 6), 2, unmarked, clean);

        var mix = (float[])original.Clone();
        for (int i = 0; i < mix.Length; i += 2)
        {
            mix[i] = original[i] * 0.4f + original[i + 1] * 0.6f;
            mix[i + 1] = original[i + 1] * 0.4f + original[i] * 0.6f;
        }
        yield return ("Different stereo mix", mix, 2, unmarked, clean);
    }

    private static float[] WithExcerpt(float[] original, float[] other, int start, int seconds)
    {
        var result = (float[])original.Clone();
        other.AsSpan(0, seconds * FramesPerSecond).CopyTo(result.AsSpan(start * FramesPerSecond));
        return result;
    }
}
