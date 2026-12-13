using System.IO.Compression;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Decodes one published file and measures the original-rate PCM in a single pass.
/// </summary>
public interface IAudioAnalyzer
{
    /// <summary>
    /// Reads the complete file and returns measurements from the decoded PCM stream.
    /// </summary>
    AudioMeasurements Analyze(string path, CancellationToken token);

    /// <summary>
    /// Measures only the key and envelope of an already analyzed file.
    /// </summary>
    AudioMeasurements AnalyzeTransitions(string path, CancellationToken token) => Analyze(path, token);
}

/// <summary>
/// Pitch class (C = 0), mode, confidence and timing measured for one audio file.
/// </summary>
public sealed record TransitionAnalysis(int Key, bool Minor, double Confidence, long AudibleStartMs, long AudibleEndMs, long OutroStartMs)
{
    /// <summary>
    /// Whether the key is reliable enough for display and matching.
    /// </summary>
    public bool HasKey => Confidence >= 0.5;

    internal static TransitionAnalysis? Read(Microsoft.Data.Sqlite.SqliteDataReader row, int i) =>
        row.IsDBNull(i) ? null : new(row.GetInt32(i), row.GetString(i + 1) == "minor", row.GetDouble(i + 2),
            row.GetInt64(i + 3), row.GetInt64(i + 4), row.GetInt64(i + 5));
}

/// <summary>
/// Measurements for one file. Peak is linear amplitude, duration is milliseconds and the histogram counts gated R128 blocks.
/// </summary>
public sealed record AudioMeasurements(double? LoudnessLufs, double TruePeak, int? BandLimitHz,
    string? Fingerprint, long DurationMs, uint[] Histogram)
{
    /// <summary>
    /// Version of the measurement format returned by the analyzer.
    /// </summary>
    public int AnalyzerVersion { get; init; } = AnalysisTuning.ResultVersion;

    /// <summary>
    /// Measurements used to overlap this file with another one.
    /// </summary>
    public TransitionAnalysis? Transition { get; init; }

    /// <summary>
    /// Effective bitrate and the nominal encoder profile.
    /// </summary>
    public AudioFileProfile? Profile { get; init; }
    /// <summary>
    /// Sample rate of the decoded PCM in hertz.
    /// </summary>
    public int? SampleRate { get; init; }
    /// <summary>
    /// Channel count of the decoded PCM.
    /// </summary>
    public int? Channels { get; init; }
    /// <summary>
    /// Track gain in dB relative to the playback target, or null for silence.
    /// </summary>
    public double? TrackGain => AnalysisTuning.TargetLufs - LoudnessLufs;
}

/// <summary>
/// Shared loudness, spectrum and decoder acceptance thresholds.
/// </summary>
public static class AnalysisTuning
{
    internal const int ResultVersion = 3;

    /// <summary>
    /// ReplayGain 2.0 playback target in LUFS.
    /// </summary>
    public const double TargetLufs = -18;
    /// <summary>
    /// Number of 0.1 LU histogram bins starting at -70 LUFS.
    /// </summary>
    public const int HistogramBins = 1000;
    /// <summary>
    /// Highest cutoff in Hz consistent with the lower lossy bitrate band.
    /// </summary>
    public const int LowCutoff = 16500;
    /// <summary>
    /// Highest cutoff in Hz consistent with the middle lossy bitrate band.
    /// </summary>
    public const int MediumCutoff = 19500;

    /// <summary>
    /// Pause analysis when forecast thermal headroom reaches this fraction of throttling.
    /// </summary>
    public const float ThermalLimit = 0.85f;

    /// <summary>
    /// Rejects clearly premature end of stream when the container declares a duration.
    /// </summary>
    public static void CheckDuration(ContainerKind? container, long expectedMs, long decodedMs)
    {
        // Allow coarse container estimates and codec delay, especially on short clips.
        if (container is ContainerKind.Mp4 or ContainerKind.Flac or ContainerKind.Ogg or ContainerKind.WebM &&
            expectedMs - decodedMs > Math.Max(2000, expectedMs / 20))
            throw new InvalidDataException("Audio ended before the declared duration.");
    }

    /// <summary>
    /// Flags an advisory cutoff inconsistent with the stated codec or bitrate.
    /// </summary>
    public static bool SuspectedUpscale(int? cutoff, string codec, int? bitrate, int? sampleRate) =>
        cutoff is > 0 and <= MediumCutoff && (codec == "flac" || bitrate >= 256)
        && (sampleRate is null || cutoff < sampleRate / 2 - 100);
}

internal static class AlbumHistogram
{
    internal static byte[] Pack(uint[] bins)
    {
        if (bins.Length != AnalysisTuning.HistogramBins) throw new InvalidDataException("Invalid histogram size.");
        using var buffer = new MemoryStream();
        using (var stream = new BrotliStream(buffer, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(stream))
            foreach (var count in bins) writer.Write(count);
        return buffer.ToArray();
    }

    internal static uint[] Unpack(byte[] blob)
    {
        using var buffer = new MemoryStream(blob);
        using var stream = new BrotliStream(buffer, CompressionMode.Decompress);
        using var reader = new BinaryReader(stream);
        var bins = new uint[AnalysisTuning.HistogramBins];
        for (int i = 0; i < bins.Length; i++) bins[i] = reader.ReadUInt32();
        if (stream.ReadByte() != -1) throw new InvalidDataException("Oversized R128 histogram.");
        return bins;
    }

    internal static double? Gain(long[] bins)
    {
        // Every bin passed the absolute gate. Apply the relative gate to the whole edition.
        double Mean(double threshold)
        {
            double sum = 0;
            long count = 0;
            for (var i = 0; i < bins.Length; i++)
            {
                if (bins[i] == 0) continue;
                var energy = Math.Pow(10, (-69.95 + i * 0.1) / 10);
                if (energy < threshold) continue;
                sum += bins[i] * energy;
                count += bins[i];
            }
            return count == 0 ? 0 : sum / count;
        }
        var gated = Mean(Mean(0) / 10);
        return gated > 0 ? AnalysisTuning.TargetLufs - 10 * Math.Log10(gated) : null;
    }
}
