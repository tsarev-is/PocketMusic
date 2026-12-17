using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

/// <summary>
/// Calibration of the automatic acceptance on licensed public recordings: positives are transcodes of one master, negatives are
/// versions made from it (edits, fades, remasters, mixes, speed, words) and different takes of the same piece. The recordings and
/// their manifest stay outside the repository; the folder is given by PM_CALIBRATION_DIR.
/// </summary>
public sealed partial class CopyCalibrationTests
{
    private const int MasterRate = 44100;
    private const int MostMasterSeconds = 240;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static readonly (string Name, string Extension, string[] Codec)[] Encodings =
    [
        ("opus128", ".opus", ["-c:a", "libopus", "-b:a", "128k"]),
        ("opus160", ".opus", ["-c:a", "libopus", "-b:a", "160k"]),
        ("aac128", ".m4a", ["-c:a", "aac", "-b:a", "128k"]),
        ("aac256", ".m4a", ["-c:a", "aac", "-b:a", "256k"]),
        // Without the encoder header the decoder keeps the encoder's delay, as some players do.
        ("mp3-192-raw", ".mp3", ["-c:a", "libmp3lame", "-b:a", "192k", "-write_xing", "0"]),
        ("mp3-128", ".mp3", ["-c:a", "libmp3lame", "-b:a", "128k"]),
        ("mp3-320", ".mp3", ["-c:a", "libmp3lame", "-b:a", "320k"]),
        ("mp3-v0", ".mp3", ["-c:a", "libmp3lame", "-q:a", "0"]),
        ("flac", ".flac", ["-c:a", "flac", "-sample_fmt", "s16"]),
        ("flac-48k", ".flac", ["-ar", "48000", "-c:a", "flac", "-sample_fmt", "s16"]),
        // Another pressing starts a little later.
        ("flac-late", ".flac", ["-af", "adelay=350:all=1", "-c:a", "flac", "-sample_fmt", "s16"]),
    ];

    // The installed (lower) copy and the better copy that would replace it, both made from the same master.
    private static readonly (string Current, string Candidate)[] PositivePairs =
    [
        ("opus128", "flac"), ("aac128", "mp3-320"), ("mp3-192-raw", "flac"), ("opus128", "mp3-v0"), ("mp3-128", "aac256"),
        ("opus160", "flac-48k"), ("aac128", "flac-late"),
    ];

    private const string Swapped = "/swapped";

    private static readonly string[] Currents = ["opus128", "aac128", "mp3-192-raw"];

    [Test, Explicit("Licensed public recordings. Requires ffmpeg, the host libpmaudio and PM_CALIBRATION_DIR with sources/manifest.tsv.")]
    public void PublicRecordingCorpus()
    {
        var root = Environment.GetEnvironmentVariable("PM_CALIBRATION_DIR");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "sources", "manifest.tsv")))
            Assert.Ignore("Set PM_CALIBRATION_DIR to a folder with sources/manifest.tsv.");
        Assert.That(NativeLibrary.TryLoad("libpmaudio.so", out var handle), Is.True, "Missing host libpmaudio.so");
        NativeLibrary.Free(handle);
        GeneratedAudio.Require("ffmpeg", "-version");
        GeneratedAudio.Require("ffprobe", "-version");

        var split = Environment.GetEnvironmentVariable("PM_CALIBRATION_SPLIT") ?? "dev";
        var workers = int.TryParse(Environment.GetEnvironmentVariable("PM_CALIBRATION_WORKERS"), out var count) ? count : 4;
        var all = Recording.Read(root);
        var recordings = all.Where(r => split == "all" || r.Split == split).ToList();
        if (int.TryParse(Environment.GetEnvironmentVariable("PM_CALIBRATION_LIMIT"), out var limit))
            recordings = recordings.Take(limit).ToList();
        var only = Environment.GetEnvironmentVariable("PM_CALIBRATION_ONLY");
        if (!string.IsNullOrEmpty(only))
            recordings = recordings.Where(r => only.Split(',').Contains(r.Id)).ToList();

        var output = Environment.GetEnvironmentVariable("PM_CALIBRATION_OUT")
            ?? Path.Combine(root, "runs", $"{split}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        // Rows are kept as each recording ends, so that a long run that stops keeps what it measured.
        File.WriteAllText(output, CalibrationRow.Csv([]));
        var rows = new ConcurrentBag<CalibrationRow>();
        var failures = new ConcurrentBag<string>();
        var clock = Stopwatch.StartNew();
        var gate = new object();
        Parallel.ForEach(recordings, new ParallelOptions { MaxDegreeOfParallelism = workers }, recording =>
        {
            try
            {
                var donor = recordings.Count > 1 ? recordings[(recordings.IndexOf(recording) + 7) % recordings.Count] : recording;
                if (donor == recording) donor = recordings[(recordings.IndexOf(recording) + 1) % recordings.Count];
                var measured = Measure(root, recording, donor, all);
                foreach (var row in measured) rows.Add(row);
                lock (gate)
                    File.AppendAllText(output, CalibrationRow.Csv(measured, header: false));
                TestContext.Progress.WriteLine($"{recording.Id}: done at {clock.Elapsed:mm\\:ss}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add($"{recording.Id}: {exception.GetType().Name} {exception.Message}");
            }
        });

        var ordered = rows.OrderBy(r => r.Recording, StringComparer.Ordinal).ThenBy(r => r.Category, StringComparer.Ordinal)
            .ThenBy(r => r.Current, StringComparer.Ordinal).ToList();
        File.WriteAllText(output, CalibrationRow.Csv(ordered));

        TestContext.Out.WriteLine($"Verifier {CopyVerdict.VerifierVersion}, split {split}: {recordings.Count} recordings, " +
            $"{ordered.Count(r => r.Positive)} positives, {ordered.Count(r => !r.Positive && !r.Category.EndsWith(Swapped, StringComparison.Ordinal))} negatives " +
            $"({ordered.Count(r => r.Category.EndsWith(Swapped, StringComparison.Ordinal))} more with the sides swapped), {clock.Elapsed:hh\\:mm\\:ss}.");
        foreach (var failure in failures) TestContext.Out.WriteLine("Failed: " + failure);
        foreach (var proof in new[] { CopyEvidence.SameEdition, CopyEvidence.SameMaster })
        {
            var positives = ordered.Where(r => r.Positive).ToList();
            var negatives = ordered.Where(r => !r.Positive).ToList();
            var accepted = positives.Count(r => r.Accepted(proof));
            var falseAccepts = negatives.Where(r => r.Accepted(proof)).ToList();
            TestContext.Out.WriteLine($"{proof}: positives {accepted}/{positives.Count}, false accepts {falseAccepts.Count}/{negatives.Count}.");
            foreach (var row in falseAccepts) TestContext.Out.WriteLine($"  false accept: {row.Recording} {row.Category} ({row.Current} -> {row.Candidate})");
            foreach (var group in positives.Where(r => !r.Accepted(proof)).GroupBy(r => r.Reason(proof)))
                TestContext.Out.WriteLine($"  positives to review, {group.Key}: {group.Count()}");
        }
        foreach (var group in ordered.Where(r => !r.Positive).GroupBy(r => r.Category).OrderBy(g => g.Key, StringComparer.Ordinal))
            TestContext.Out.WriteLine($"{group.Key}: {group.Count()} pairs, accepted {group.Count(r => r.Accepted(CopyEvidence.SameEdition))}.");
        var timing = ordered.Select(r => r.Seconds).Order().ToList();
        if (timing.Count > 0)
            TestContext.Out.WriteLine($"Analysis and comparison of a pair: median {timing[timing.Count / 2]:F2} s, " +
                $"95th percentile {timing[(int)(timing.Count * 0.95)]:F2} s (decoding excluded).");
        TestContext.Out.WriteLine("Rows: " + output);

        Assert.That(failures, Is.Empty);
        Assert.That(ordered, Is.Not.Empty, "nothing was measured");
        var run = new CalibrationRun(split, [.. all.Select(r => (r.Id, r.Artist, r.Family, r.Split))],
            [.. ordered.Select(r => r.Recording).Distinct(StringComparer.Ordinal)], ordered.Count(r => r.Positive),
            ordered.Count(r => !r.Positive && !r.Category.EndsWith(Swapped, StringComparison.Ordinal)));
        TestContext.Out.WriteLine("As proof for a class: " + (run.Problem() ?? "complete") + ".");
        // The shipped flags must hold on every run: an enabled class never accepts a negative and accepts at least 80 % of positives.
        foreach (var proof in new[] { CopyEvidence.SameEdition, CopyEvidence.SameMaster })
        {
            if (!(CopyCalibration.Shipped.Passed && CopyCalibration.Shipped.Accepts(proof))) continue;
            Assert.That(run.Problem(), Is.Null, "an enabled class is proved only by a complete holdout");
            Assert.That(ordered.Where(r => !r.Positive).Count(r => r.Accepted(proof)), Is.Zero, proof.ToString());
            var positives = ordered.Where(r => r.Positive).ToList();
            Assert.That(positives.Count(r => r.Accepted(proof)), Is.GreaterThanOrEqualTo(positives.Count * 0.8), proof.ToString());
        }
    }

    private static List<CalibrationRow> Measure(string root, Recording recording, Recording donor, IReadOnlyList<Recording> all)
    {
        var rows = new List<CalibrationRow>();
        using var files = new GeneratedAudio();
        var master = DecodeMaster(root, recording);
        var other = DecodeMaster(root, donor, from: 20, seconds: 12);
        var analyzed = new Dictionary<string, (NativeAnalyzer Analyzer, AudioMeasurements Audio, double Seconds)>(StringComparer.Ordinal);
        try
        {
            (NativeAnalyzer, AudioMeasurements, double) Copy(string name)
            {
                if (analyzed.TryGetValue(name, out var known)) return known;
                var encoding = Encodings.Single(e => e.Name == name);
                var made = Analyze(Encode(files, master, 2, name + encoding.Extension, null, encoding.Codec));
                analyzed[name] = made;
                return made;
            }

            foreach (var (currentName, candidateName) in PositivePairs)
            {
                var current = Copy(currentName);
                var candidate = Copy(candidateName);
                rows.Add(Row(recording, true, "transcode", currentName, candidateName, current, candidate));
            }

            var reference = Copy("flac").Item2.LoudnessLufs ?? -20;
            var currentName2 = Currents[Stable(recording.Id) % Currents.Length];
            var installed = Copy(currentName2);
            var index = 0;
            foreach (var variant in Variants(master, other))
            {
                var name = (index++ + Stable(recording.Id)) % 2 == 0 ? "flac" : "mp3-320";
                var encoding = Encodings.Single(e => e.Name == name);
                var (pcm, channels) = variant.Make();
                var path = Encode(files, pcm, channels, variant.Name + encoding.Extension, variant.Filter, encoding.Codec);
                var candidate = Analyze(path);
                if (variant.MatchLoudness && candidate.Audio.LoudnessLufs is { } lufs && Math.Abs(lufs - reference) > 0.05)
                {
                    candidate.Analyzer.Dispose();
                    var gain = (reference - lufs).ToString("F3", Invariant);
                    var filter = variant.Filter is null ? $"volume={gain}dB" : $"{variant.Filter},volume={gain}dB";
                    candidate = Analyze(Encode(files, pcm, channels, variant.Name + "-matched" + encoding.Extension, filter, encoding.Codec));
                }
                using (candidate.Analyzer)
                {
                    rows.Add(Row(recording, false, variant.Name, currentName2, name, installed, candidate));
                    // The same pair the other way round: the edit is installed and the original is offered. Not counted as another
                    // independent pair.
                    rows.Add(Row(recording, false, variant.Name + Swapped, name, currentName2, candidate, installed));
                }
                File.Delete(path);
            }

            // Other recordings of the same piece: a different take never replaces the file.
            foreach (var take in all.Where(r => r.Family.Length > 0 && r.Family == recording.Family && string.CompareOrdinal(r.Id, recording.Id) > 0))
            {
                var pcm = DecodeMaster(root, take);
                var candidate = Analyze(Encode(files, pcm, 2, "take-" + take.Id + ".flac", null, Encodings.Single(e => e.Name == "flac").Codec));
                using (candidate.Analyzer)
                    rows.Add(Row(recording, false, "different-take", currentName2, "flac:" + take.Id, installed, candidate));
            }
        }
        finally
        {
            foreach (var (analyzer, _, _) in analyzed.Values) analyzer.Dispose();
        }
        return rows;
    }

    private static CalibrationRow Row(Recording recording, bool positive, string category, string currentName, string candidateName,
        (NativeAnalyzer Analyzer, AudioMeasurements Audio, double Seconds) current,
        (NativeAnalyzer Analyzer, AudioMeasurements Audio, double Seconds) candidate)
    {
        var clock = Stopwatch.StartNew();
        var pair = new ComparedCopies(current.Audio, candidate.Audio, NativeAnalyzer.Compare(current.Analyzer, candidate.Analyzer));
        var seconds = clock.Elapsed.TotalSeconds + current.Seconds + candidate.Seconds;
        return new(recording.Id, recording.Family, recording.Split, positive, category, currentName, candidateName, pair,
            Route(CopyEvidence.SameEdition, pair), Route(CopyEvidence.SameMaster, pair), seconds)
        {
            Others = Route(CopyEvidence.SameEdition, pair, Open),
        };
    }

    // Lets every measured pair through: what the other rules decide, for tuning the limits away from the test.
    private static readonly WholeTrackGate Open = new()
    {
        DecodedMs = 0, AlignedSeconds = 0, DurationDeltaMs = long.MaxValue, OffsetMargin = double.NegativeInfinity, DriftMs = double.PositiveInfinity,
        Overlap = 0, MismatchSeconds = double.PositiveInfinity, MeanAgreement = 0, MinWindowAgreement = 0, WorstWave = double.NegativeInfinity,
        WorstLevelDb = double.PositiveInfinity, SideCorrelation = double.NegativeInfinity, SideLow = double.NegativeInfinity,
        LevelSpreadDb = double.PositiveInfinity, CrestDb = double.PositiveInfinity, TiltDb = double.PositiveInfinity,
        StereoDb = double.PositiveInfinity, BalanceDb = double.PositiveInfinity, LoudnessLu = double.PositiveInfinity,
        SideChangeDb = double.PositiveInfinity, SectionMidDb = double.PositiveInfinity, SectionSideDb = double.PositiveInfinity,
        PeakDb = double.PositiveInfinity, PeakShiftDb = double.PositiveInfinity,
    };

    private static CopyVerification Route(CopyEvidence proof, ComparedCopies pair, WholeTrackGate? gate = null)
    {
        // The automatic path knows no lyric rating of either file.
        var identity = (proof == CopyEvidence.SameEdition ? CopyVerdictTests.Edition : CopyVerdictTests.Master)
            with { ContentRating = LyricsContentRating.Unknown };
        var calibration = new CopyCalibration(true, proof == CopyEvidence.SameEdition, false, proof == CopyEvidence.SameMaster);
        return CopyVerdict.Verdict(pair, identity, identity, false, calibration, gate: gate);
    }

    private static (NativeAnalyzer Analyzer, AudioMeasurements Audio, double Seconds) Analyze(string path)
    {
        var audio = GeneratedAudio.Decode(path);
        var clock = Stopwatch.StartNew();
        var (analyzer, measurements) = GeneratedAudio.Analyze(audio.Pcm, audio.Rate, audio.Channels);
        return (analyzer, measurements, clock.Elapsed.TotalSeconds);
    }

    private static int Stable(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text))[0];

    // The master at 44.1 kHz stereo, at most four minutes; a longer recording ends with a three-second fade.
    private static float[] DecodeMaster(string root, Recording recording, int from = 0, int seconds = MostMasterSeconds)
    {
        var raw = GeneratedAudio.Run("ffmpeg", "-v", "error", "-ss", from.ToString(Invariant), "-t", seconds.ToString(Invariant),
            "-i", Path.Combine(root, "sources", recording.File), "-map", "0:a:0", "-ac", "2", "-ar", MasterRate.ToString(Invariant),
            "-f", "f32le", "pipe:1");
        var pcm = MemoryMarshal.Cast<byte, float>(raw).ToArray();
        if (from == 0 && pcm.Length >= (seconds - 1) * MasterRate * 2)
            Fade(pcm, pcm.Length / 2 - 3 * MasterRate, pcm.Length / 2);
        return pcm;
    }

    private static string Encode(GeneratedAudio files, float[] pcm, int channels, string name, string? filter, string[] codec)
    {
        var path = files.PathFor(name);
        var settings = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-v", "error", "-y", "-f", "f32le", "-ar", MasterRate.ToString(Invariant), "-ac",
            channels.ToString(Invariant), "-i", "pipe:0" }) settings.ArgumentList.Add(arg);
        if (filter is not null)
        {
            settings.ArgumentList.Add("-af");
            settings.ArgumentList.Add(filter);
        }
        foreach (var arg in codec) settings.ArgumentList.Add(arg);
        settings.ArgumentList.Add(path);
        using var process = Process.Start(settings)!;
        var errors = process.StandardError.ReadToEndAsync();
        using (var input = process.StandardInput.BaseStream)
            input.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, errors.GetAwaiter().GetResult());
        return path;
    }

    private sealed record Variant(string Name, Func<(float[] Pcm, int Channels)> Make, string? Filter = null, bool MatchLoudness = false);

    private static IEnumerable<Variant> Variants(float[] master, float[] other)
    {
        int frames = master.Length / 2;
        int At(double share) => (int)(frames * share);
        int Seconds(double value) => (int)(value * MasterRate);
        (float[], int) Stereo(float[] pcm) => (pcm, 2);
        var word = WordAt(master);

        yield return new("live-room", () => Stereo(Room(master)), MatchLoudness: true);
        yield return new("radio-edit", () => Stereo(Cut(master, At(0.5), At(0.5) + Seconds(8))));
        yield return new("cut-0.8s", () => Stereo(Cut(master, At(0.45), At(0.45) + Seconds(0.8))));
        yield return new("fade-early", () =>
        {
            var pcm = (float[])master.Clone();
            Fade(pcm, frames - Seconds(12), frames);
            return (pcm, 2);
        });
        yield return new("ending-cut", () =>
        {
            var pcm = master[..((frames - Seconds(6)) * 2)];
            Fade(pcm, pcm.Length / 2 - Seconds(2), pcm.Length / 2);
            return (pcm, 2);
        });
        yield return new("intro-replaced", () => Stereo(Overwrite(master, 0, other[..(Seconds(4) * 2)])));
        yield return new("intro-removed", () => Stereo(master[(Seconds(3) * 2)..]));
        yield return new("intro-added", () => Stereo([.. other[..(Seconds(5) * 2)], .. master]));
        yield return new("ending-replaced", () => Stereo(Overwrite(master, frames - Seconds(5), other[..(Seconds(5) * 2)])));
        yield return new("internal-replaced", () =>
            Stereo(Overwrite(master, At(0.5), master[(At(0.25) * 2)..((At(0.25) + Seconds(4)) * 2)])));
        yield return new("section-repeat", () =>
            Stereo([.. master[..(At(0.5) * 2)], .. master[(At(0.5) * 2)..((At(0.5) + Seconds(4)) * 2)], .. master[(At(0.5) * 2)..]]));
        yield return new("alt-mix-section", () => Stereo(Remix(master, At(0.4), Seconds(8))));
        yield return new("speed-0.3%", () => Stereo(master), "asetrate=44232.3,aresample=44100");
        yield return new("speed-2%", () => Stereo(master), "asetrate=44982,aresample=44100");
        yield return new("tempo-1%", () => Stereo(master), "atempo=1.01");
        yield return new("pitch-semitone", () => Stereo(master), "rubberband=pitch=1.059463");
        yield return new("pitch-20-cents", () => Stereo(master), "rubberband=pitch=1.011619");
        yield return new("mono-fold", () =>
        {
            var mono = new float[frames];
            for (int i = 0; i < frames; i++) mono[i] = (master[2 * i] + master[2 * i + 1]) / 2;
            return (mono, 1);
        });
        yield return new("mono-in-stereo", () => Stereo(Matrix(master, 0.5f, 0.5f, 0.5f, 0.5f)), MatchLoudness: true);
        // Clipping and limiting relative to the master's own peak, so that a quiet master is changed as much as a loud one.
        var peak = master.Max(Math.Abs);
        yield return new("clipped", () => Stereo(master.Select(x => Math.Clamp(x, -peak / 2, peak / 2)).ToArray()), MatchLoudness: true);
        yield return new("clipped-light", () => Stereo(master.Select(x => Math.Clamp(x, -peak * 0.7f, peak * 0.7f)).ToArray()),
            MatchLoudness: true);
        yield return new("eq-remaster", () => Stereo(master), "lowshelf=f=120:g=3,highshelf=f=6000:g=3", MatchLoudness: true);
        yield return new("eq-subtle", () => Stereo(master), "equalizer=f=3000:t=q:w=1:g=1.5", MatchLoudness: true);
        yield return new("compressed", () => Stereo(master), "acompressor=threshold=-20dB:ratio=4:attack=5:release=100", MatchLoudness: true);
        var limit = Math.Clamp(peak / 2, 0.0625f, 1).ToString("F4", Invariant);
        yield return new("limited-louder", () => Stereo(master), $"alimiter=limit={limit}:level=false,volume=2");
        yield return new("limited-matched", () => Stereo(master), $"alimiter=limit={limit}:level=false", MatchLoudness: true);
        yield return new("alt-stereo-mix", () => Stereo(Matrix(master, 0.4f, 0.6f, 0.6f, 0.4f)));
        yield return new("channel-swap", () => Stereo(Matrix(master, 0, 1, 1, 0)));
        yield return new("stereo-widened", () => Stereo(Widen(master, 1.5f)), MatchLoudness: true);
        yield return new("word-dropout", () => Stereo(Word(master, word, WordEdit.Dropout)));
        yield return new("word-vocal-mute", () => Stereo(Word(master, word, WordEdit.Mute)));
        yield return new("word-reversed", () => Stereo(Word(master, word, WordEdit.Reverse)));
        yield return new("word-replaced", () => Stereo(Word(master, word, WordEdit.Replace)));
        yield return new("word-bleep", () => Stereo(Word(master, word, WordEdit.Bleep)));
        yield return new("word-short-mute", () => Stereo(Word(master, word, WordEdit.Mute, MasterRate / 4)));
    }

    private static float[] Cut(float[] pcm, int from, int to) => [.. pcm[..(from * 2)], .. pcm[(to * 2)..]];

    // Puts a piece in place of the audio at a frame, with 20 ms crossfades at both of its ends.
    private static float[] Overwrite(float[] pcm, int at, float[] piece)
    {
        var result = (float[])pcm.Clone();
        int length = Math.Min(piece.Length / 2, result.Length / 2 - at), ramp = MasterRate / 50;
        for (int i = 0; i < length; i++)
        {
            var w = (float)Math.Min(1, Math.Min((i + 1) / (double)ramp, (length - i) / (double)ramp));
            if (at == 0 && i < ramp) w = 1;
            for (int c = 0; c < 2; c++)
                result[(at + i) * 2 + c] = result[(at + i) * 2 + c] * (1 - w) + piece[i * 2 + c] * w;
        }
        return result;
    }

    private static void Fade(float[] pcm, int from, int to)
    {
        for (int i = Math.Max(0, from); i < pcm.Length / 2; i++)
        {
            var gain = i >= to ? 0 : (float)(0.5 + 0.5 * Math.Cos(Math.PI * (i - from) / (to - from)));
            pcm[2 * i] *= gain;
            pcm[2 * i + 1] *= gain;
        }
    }

    private static float[] Matrix(float[] pcm, float ll, float lr, float rl, float rr)
    {
        var result = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i += 2)
        {
            result[i] = ll * pcm[i] + lr * pcm[i + 1];
            result[i + 1] = rl * pcm[i] + rr * pcm[i + 1];
        }
        return result;
    }

    private static float[] Widen(float[] pcm, float side)
    {
        var result = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i += 2)
        {
            float mid = (pcm[i] + pcm[i + 1]) / 2, s = (pcm[i] - pcm[i + 1]) / 2 * side;
            result[i] = mid + s;
            result[i + 1] = mid - s;
        }
        return result;
    }

    // A simple room: four combs and two all-pass filters per channel, mixed under the dry signal.
    private static float[] Room(float[] pcm)
    {
        var result = (float[])pcm.Clone();
        for (int c = 0; c < 2; c++)
        {
            int[] combs = [1557 + 23 * c, 1617 + 23 * c, 1491 + 23 * c, 1422 + 23 * c];
            int[] passes = [225 + 11 * c, 556 + 11 * c];
            var wet = new float[pcm.Length / 2];
            foreach (var delay in combs)
            {
                var line = new float[delay];
                float damp = 0;
                for (int i = 0, at = 0; i < wet.Length; i++, at = (at + 1) % delay)
                {
                    var output = line[at];
                    damp = output * 0.6f + damp * 0.4f;
                    line[at] = pcm[2 * i + c] + damp * 0.84f;
                    wet[i] += output;
                }
            }
            foreach (var delay in passes)
            {
                var line = new float[delay];
                for (int i = 0, at = 0; i < wet.Length; i++, at = (at + 1) % delay)
                {
                    var buffered = line[at];
                    line[at] = wet[i] + buffered * 0.5f;
                    wet[i] = buffered - wet[i] * 0.5f;
                }
            }
            for (int i = 0; i < wet.Length; i++) result[2 * i + c] = pcm[2 * i + c] * 0.8f + wet[i] * 0.06f;
        }
        return result;
    }

    // The centre of the voice band (250 Hz to 4 kHz of the mid signal), filtered forwards and backwards so that it adds back exactly.
    private static float[] VoiceBand(float[] pcm, int from, int to)
    {
        from = Math.Max(0, from);
        to = Math.Min(pcm.Length / 2, to);
        var band = new float[to - from];
        for (int i = 0; i < band.Length; i++) band[i] = (pcm[2 * (from + i)] + pcm[2 * (from + i) + 1]) / 2;
        foreach (var filter in new[] { Biquad.HighPass(250, MasterRate), Biquad.LowPass(4000, MasterRate) })
        {
            filter.Run(band);
            Array.Reverse(band);
            filter.Reset();
            filter.Run(band);
            Array.Reverse(band);
        }
        return band;
    }

    // The loudest stretch of the voice band in the middle of the track, relative to the whole signal.
    private static int WordAt(float[] pcm)
    {
        int frames = pcm.Length / 2, length = MasterRate * 2 / 5, step = MasterRate / 20;
        var band = VoiceBand(pcm, 0, frames);
        var energies = new List<(int At, double Band, double All)>();
        for (int at = frames / 5; at + length < frames * 4 / 5; at += step)
        {
            double voice = 0, all = 0;
            for (int i = at; i < at + length; i++)
            {
                voice += band[i] * band[i];
                all += (pcm[2 * i] * pcm[2 * i] + pcm[2 * i + 1] * pcm[2 * i + 1]) / 2;
            }
            energies.Add((at, voice, all));
        }
        var loud = energies.Select(e => e.All).Order().ToList();
        var floor = loud[(int)(loud.Count * 0.9)] * 0.03;
        return energies.Where(e => e.All >= floor).MaxBy(e => e.Band / (e.All + 1e-12)).At;
    }

    private enum WordEdit { Dropout, Mute, Reverse, Replace, Bleep }

    // Edits the voice band (0.4 s unless told) at a frame, as a clean version mutes, reverses, replaces or bleeps a word.
    private static float[] Word(float[] pcm, int at, WordEdit edit, int length = MasterRate * 2 / 5)
    {
        var result = (float[])pcm.Clone();
        int ramp = MasterRate / 50, margin = MasterRate / 5;
        var band = VoiceBand(pcm, at - margin, at + length + margin);
        var donor = VoiceBand(pcm, at - 10 * MasterRate - margin, at - 10 * MasterRate + length + margin);
        double rms = Math.Sqrt(band.Skip(margin).Take(length).Average(x => (double)x * x));
        for (int i = 0; i < length; i++)
        {
            var w = (float)Math.Min(1, Math.Min((i + 1) / (double)ramp, (length - i) / (double)ramp));
            int frame = at + i;
            float voice = band[margin + i], replacement = edit switch
            {
                WordEdit.Reverse => band[margin + length - 1 - i],
                WordEdit.Replace => donor[margin + i],
                WordEdit.Bleep => (float)(rms * Math.Sqrt(2) * Math.Sin(Math.Tau * 1000 * i / MasterRate)),
                _ => 0,
            };
            for (int c = 0; c < 2; c++)
            {
                var sample = pcm[frame * 2 + c];
                result[frame * 2 + c] = edit == WordEdit.Dropout ? sample * (1 - w) : sample + w * (replacement - voice);
            }
        }
        return result;
    }

    // A different mix of a section: the voice band 6 dB lower and the side 3 dB wider.
    private static float[] Remix(float[] pcm, int at, int length)
    {
        var result = (float[])pcm.Clone();
        int ramp = MasterRate / 20, margin = MasterRate / 5;
        var band = VoiceBand(pcm, at - margin, at + length + margin);
        for (int i = 0; i < length && at + i < pcm.Length / 2; i++)
        {
            var w = (float)Math.Min(1, Math.Min((i + 1) / (double)ramp, (length - i) / (double)ramp));
            int frame = at + i;
            float l = pcm[2 * frame], r = pcm[2 * frame + 1];
            float mid = (l + r) / 2 - w * 0.5f * band[margin + i], side = (l - r) / 2 * (1 + w * 0.41f);
            result[2 * frame] = mid + side;
            result[2 * frame + 1] = mid - side;
        }
        return result;
    }

    private sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double _x1, _x2, _y1, _y2;

        public static Biquad LowPass(double hz, int rate) => Make(hz, rate, low: true);

        public static Biquad HighPass(double hz, int rate) => Make(hz, rate, low: false);

        private static Biquad Make(double hz, int rate, bool low)
        {
            double w = Math.Tau * hz / rate, alpha = Math.Sin(w) / Math.Sqrt(2), cos = Math.Cos(w), a0 = 1 + alpha;
            double b1 = low ? 1 - cos : -(1 + cos), b0 = low ? (1 - cos) / 2 : (1 + cos) / 2;
            return new(b0 / a0, b1 / a0, b0 / a0, -2 * cos / a0, (1 - alpha) / a0);
        }

        public void Reset() => _x1 = _x2 = _y1 = _y2 = 0;

        public void Run(float[] samples)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                double x = samples[i], y = b0 * x + b1 * _x1 + b2 * _x2 - a1 * _y1 - a2 * _y2;
                (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
                samples[i] = (float)y;
            }
        }
    }

    /// <summary>
    /// What a run of the corpus covered: an enabled class may rest only on a complete holdout of enough independent recordings.
    /// </summary>
    private sealed record CalibrationRun(string Split, IReadOnlyList<(string Id, string Artist, string Family, string Split)> Manifest,
        IReadOnlyCollection<string> Measured, int Positives, int Negatives)
    {
        private const string Holdout = "holdout";

        // Zero false accepts in 1500 pairs still leaves about 0.2 % at 95 % confidence; fewer pairs say less.
        internal const int LeastGroups = 30;
        internal const int LeastPositives = 300;
        internal const int LeastNegatives = 1500;

        /// <summary>
        /// Why the run proves nothing about an enabled class, or <see langword="null"/> when it does.
        /// </summary>
        public string? Problem()
        {
            if (Split != Holdout) return $"the split is {Split}, not the holdout";
            var holdout = Manifest.Where(r => r.Split == Holdout).ToList();
            var missing = holdout.Count(r => !Measured.Contains(r.Id));
            if (missing > 0) return $"{missing} holdout recordings were not measured";
            if (Measured.Count != holdout.Count) return "recordings outside the holdout were measured";
            var tuned = Manifest.Where(r => r.Split != Holdout).ToList();
            if (holdout.Select(r => r.Family).Where(family => family.Length > 0).Intersect(tuned.Select(r => r.Family), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault() is { } family) return $"the family {family} was tuned on";
            if (holdout.Select(r => r.Artist).Where(artist => artist.Length > 0).Intersect(tuned.Select(r => r.Artist), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault() is { } artist) return $"the artist {artist} was tuned on";
            // Takes of one piece and recordings of one artist are not independent.
            var groups = holdout.Select(r => r.Artist.Length > 0 ? "artist:" + r.Artist : r.Family.Length > 0 ? "family:" + r.Family : "id:" + r.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            return groups < LeastGroups ? $"{groups} independent groups, at least {LeastGroups} are needed"
                : Positives < LeastPositives ? $"{Positives} positives, at least {LeastPositives} are needed"
                : Negatives < LeastNegatives ? $"{Negatives} negatives, at least {LeastNegatives} are needed" : null;
        }
    }

    [Test]
    public void OnlyACompleteIndependentHoldoutProvesAClass()
    {
        (string, string, string, string)[] manifest =
        [
            .. Enumerable.Range(0, 40).Select(i => ($"d{i}", $"Tuned {i}", "", "dev")), .. Enumerable.Range(0, 40).Select(i => ($"h{i}", $"Kept {i}", "", "holdout")),
        ];
        string[] measured = [.. Enumerable.Range(0, 40).Select(i => $"h{i}")];
        var complete = new CalibrationRun("holdout", manifest, measured, 300, 1500);
        Assert.Multiple(() =>
        {
            Assert.That(complete.Problem(), Is.Null);
            Assert.That((complete with { Split = "dev" }).Problem(), Does.Contain("split"));
            Assert.That((complete with { Split = "all" }).Problem(), Does.Contain("split"));
            Assert.That((complete with { Measured = [] }).Problem(), Does.Contain("40 holdout recordings"));
            Assert.That((complete with { Measured = measured[1..] }).Problem(), Does.Contain("1 holdout recordings"), "a limit or a filter");
            Assert.That((complete with { Measured = [.. measured, "d1"] }).Problem(), Does.Contain("outside"));
            Assert.That((complete with { Positives = 299 }).Problem(), Does.Contain("positives"));
            Assert.That((complete with { Negatives = 1499 }).Problem(), Does.Contain("negatives"));
            Assert.That((complete with { Manifest = [.. manifest, ("d40", "kept 3", "", "dev")] }).Problem(), Does.Contain("artist"));
            Assert.That((complete with { Manifest = [.. manifest.Select(r => r.Item4 == "holdout" ? (r.Item1, "One artist", "", "holdout") : r)] }).Problem(),
                Does.Contain("1 independent groups"));
            Assert.That(new CalibrationRun("holdout", [], [], 0, 0).Problem(), Does.Contain("0 independent groups"));
        });
    }

    private sealed record Recording(string Id, string File, string Artist, string Family, bool Vocals, string Split)
    {
        public static List<Recording> Read(string root)
        {
            var lines = System.IO.File.ReadAllLines(Path.Combine(root, "sources", "manifest.tsv"));
            var header = lines[0].Split('\t').Select((name, index) => (name, index)).ToDictionary(p => p.name.Trim(), p => p.index);
            return lines.Skip(1).Where(line => line.Trim().Length > 0).Select(line => line.Split('\t')).Select(cells =>
            {
                string Cell(string name) => header.TryGetValue(name, out var i) && i < cells.Length ? cells[i].Trim() : "";
                var family = Cell("family");
                // Split by recording family: every take of a piece lands on the same side.
                var group = family.Length > 0 ? "family:" + family : "id:" + Cell("id");
                // A manifest may fix the side of a recording (one looked at while the limits were tuned stays on the development side).
                var split = Cell("split") is { Length: > 0 } fixedSplit ? fixedSplit
                    : SHA256.HashData(Encoding.UTF8.GetBytes(group))[1] % 2 == 0 ? "dev" : "holdout";
                return new Recording(Cell("id"), Cell("file"), Cell("artist"), family, Cell("vocals") == "yes", split);
            }).ToList();
        }
    }

    private sealed record CalibrationRow(string Recording, string Family, string Split, bool Positive, string Category, string Current,
        string Candidate, ComparedCopies Pair, CopyVerification Edition, CopyVerification Master, double Seconds)
    {
        /// <summary>
        /// The verdict of the other rules, with the whole-track limits open.
        /// </summary>
        public CopyVerification? Others { get; init; }

        public bool Accepted(CopyEvidence proof) => (proof == CopyEvidence.SameEdition ? Edition : Master).Decision == CopyDecision.SameVersion;

        public string Reason(CopyEvidence proof) => (proof == CopyEvidence.SameEdition ? Edition : Master).Reason.ToString();

        public static string Csv(IReadOnlyList<CalibrationRow> rows, bool header = true)
        {
            var text = new StringBuilder();
            if (header) text.AppendLine(string.Join(',', Fields(null).Select(field => field.Name)));
            foreach (var row in rows) text.AppendLine(string.Join(',', Fields(row).Select(field => field.Value)));
            return text.ToString();
        }

        private static IEnumerable<(string Name, string Value)> Fields(CalibrationRow? row)
        {
            static string N(double? value) => value is { } v ? v.ToString("G6", Invariant) : "";
            var pair = row?.Pair;
            var a = pair?.Current;
            var b = pair?.Candidate;
            var old = pair?.Alignment;
            var whole = old?.Whole;
            yield return ("recording", row?.Recording ?? "");
            yield return ("family", row?.Family ?? "");
            yield return ("split", row?.Split ?? "");
            yield return ("positive", row is null ? "" : row.Positive ? "1" : "0");
            yield return ("category", row?.Category ?? "");
            yield return ("current", row?.Current ?? "");
            yield return ("candidate", row?.Candidate ?? "");
            yield return ("inapplicable", whole is null ? "" : ((int)whole.Inapplicable).ToString(Invariant));
            yield return ("current_ms", N(a?.DurationMs));
            yield return ("candidate_ms", N(b?.DurationMs));
            yield return ("current_lufs", N(a?.LoudnessLufs));
            yield return ("candidate_lufs", N(b?.LoudnessLufs));
            yield return ("current_channels", N(a?.Channels));
            yield return ("candidate_channels", N(b?.Channels));
            yield return ("windows_agree", old is null ? "" : old.WindowsAgree ? "1" : "0");
            yield return ("coverage", N(old?.Coverage));
            yield return ("gap_s", N(old?.LongestGapSeconds));
            yield return ("score", N(old?.Score));
            yield return ("start_covered", old is null ? "" : old.StartCovered ? "1" : "0");
            yield return ("end_covered", old is null ? "" : old.EndCovered ? "1" : "0");
            yield return ("offset_ms", N(whole?.OffsetMs));
            yield return ("offset_margin", N(whole?.OffsetMargin));
            yield return ("offset_corr", N(whole?.OffsetCorrelation));
            yield return ("drift_ms", N(whole?.DriftMs));
            yield return ("current_active_s", N(whole?.CurrentActiveSeconds));
            yield return ("candidate_active_s", N(whole?.CandidateActiveSeconds));
            yield return ("aligned_s", N(whole?.AlignedSeconds));
            yield return ("current_overlap", N(whole?.CurrentOverlap));
            yield return ("candidate_overlap", N(whole?.CandidateOverlap));
            yield return ("mismatch_s", N(whole?.MismatchSeconds));
            yield return ("mean_agreement", N(whole?.MeanAgreement));
            yield return ("min_window_agreement", N(whole?.MinWindowAgreement));
            yield return ("worst_wave", N(whole?.WorstWave));
            yield return ("worst_level_db", N(whole?.WorstLevelDb));
            yield return ("side_correlation", N(whole?.SideCorrelation));
            yield return ("side_low", N(whole?.SideLow));
            yield return ("level_spread_db", N(whole?.LevelSpreadDb));
            yield return ("crest_low_db", N(whole?.CrestLowDb));
            yield return ("crest_high_db", N(whole?.CrestHighDb));
            yield return ("tilt_db", N(whole?.TiltDb));
            yield return ("stereo_db", N(whole?.StereoDb));
            yield return ("balance_db", N(whole?.BalanceDb));
            yield return ("side_change_db", N(whole?.SideChangeDb));
            yield return ("section_mid_db", N(whole?.SectionMidDb));
            yield return ("section_side_db", N(whole?.SectionSideDb));
            yield return ("peak_low_db", N(whole?.PeakLowDb));
            yield return ("peak_high_db", N(whole?.PeakHighDb));
            yield return ("edition", row is null ? "" : row.Edition.Decision + ":" + row.Edition.Reason);
            yield return ("master", row is null ? "" : row.Master.Decision + ":" + row.Master.Reason);
            yield return ("pre", row?.Others is { } others ? others.Decision + ":" + others.Reason : "");
            yield return ("seconds", N(row?.Seconds));
        }
    }
}
