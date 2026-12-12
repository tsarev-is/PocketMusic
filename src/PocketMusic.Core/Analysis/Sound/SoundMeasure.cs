using System.Globalization;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// What the stages of the sound analysis took for one track.
/// </summary>
/// <param name="Decode">
/// Opening and decoding the file, and the loudness and the fingerprint of a whole pass.
/// </param>
/// <param name="FrontEnd">
/// The spectrograms.
/// </param>
/// <param name="Model">
/// The models.
/// </param>
/// <param name="Write">
/// The database, or <see langword="null"/> when the description was not saved.
/// </param>
internal readonly record struct SoundTimes(TimeSpan Decode, TimeSpan FrontEnd, TimeSpan Model, TimeSpan? Write)
{
    /// <summary>
    /// All stages.
    /// </summary>
    internal TimeSpan Total => Decode + FrontEnd + Model + (Write ?? TimeSpan.Zero);
}

/// <summary>
/// What is measured.
/// </summary>
internal enum SoundMeasureMode
{
    /// <summary>
    /// The analysis of a track whose loudness is known: only the windows of the models are decoded.
    /// </summary>
    Windows,

    /// <summary>
    /// The first analysis of a track: the whole file is decoded for the loudness and the fingerprint as well. They are not saved.
    /// </summary>
    Whole,

    /// <summary>
    /// The windows, and the likeness of their vector to the one of the whole file. The second decode is not timed. A vector that is not like enough
    /// is not saved.
    /// </summary>
    Compare,
}

/// <summary>
/// A measured track.
/// </summary>
/// <param name="Format">
/// The container and the codec.
/// </param>
/// <param name="Times">
/// The stages.
/// </param>
/// <param name="Cosine">
/// The likeness of the two vectors in <see cref="SoundMeasureMode.Compare"/>; <see langword="null"/> when the windows were not decoded.
/// </param>
/// <param name="FellBack">
/// Whether the file was decoded whole although its windows were to be measured.
/// </param>
internal readonly record struct MeasuredSound(string Format, SoundTimes Times, double? Cosine = null, bool FellBack = false);

/// <summary>
/// Times the sound analysis on tracks of the collection and writes a line to the log, followed by one for each format. Only a build for measurements starts it
/// (<c>SoundDebug</c> in the Android host).
/// </summary>
/// <remarks>
/// The tracks take the way of the background work, and their descriptions are saved like there, because saving is one of the stages. Nothing is
/// switched on, and the queue of the collection stays as it was.
/// </remarks>
internal sealed class SoundMeasure(SoundAnalysis sound, SoundStore store, AnalysisWork analysis, IAnalysisConditions device, TimeProvider time, ILogger<SoundMeasure> logger)
{
    /// <summary>
    /// The least likeness of the vector of the windows to the one of the whole file.
    /// </summary>
    internal const double LeastCosine = 0.99;

    /// <summary>
    /// Runs the measurement.
    /// </summary>
    /// <param name="tracks">
    /// The most tracks to take.
    /// </param>
    /// <param name="mode">
    /// What to measure.
    /// </param>
    /// <param name="token">
    /// Stops after the stage that runs.
    /// </param>
    /// <returns>
    /// The lines of the log.
    /// </returns>
    internal async Task<IReadOnlyList<string>> RunAsync(int tracks, SoundMeasureMode mode, CancellationToken token)
    {
        var measured = new List<MeasuredSound>();
        var failed = 0;
        var ended = "done";
        using (await analysis.EnterDecoderAsync(token).ConfigureAwait(false))
        using (var portion = sound.Begin())
        {
            if (portion is null || !await portion.OpenAsync(token).ConfigureAwait(false)) ended = "no_model";
            else
                foreach (var (job, format) in await store.SampleAsync(tracks).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    if (device.Hot || !device.CanRead || portion.IsOver)
                    {
                        ended = device.Hot ? "hot" : portion.IsOver ? "no_model" : "no_access";
                        break;
                    }
                    if (await MeasureAsync(portion, job, format, mode, token).ConfigureAwait(false) is { } one) measured.Add(one);
                    else failed++;
                }
        }

        var lines = Format(measured, failed, mode, ended);
        foreach (var line in lines) logger.LogInformation("{Measurement}", line);
        return lines;
    }

    private async Task<MeasuredSound?> MeasureAsync(SoundAnalysis.Portion portion, SoundJob job, string format, SoundMeasureMode mode, CancellationToken token)
    {
        // A recording that keeps ending the process is left to the queue, which closes it. A description it has from before stays.
        if (await store.BeginAsync(sound.Model, job).ConfigureAwait(false) > SoundAnalysis.Portion.AttemptLimit) return null;
        try
        {
            var start = time.GetTimestamp();
            var pass = await Task.Run(() => portion.Decode(job.Path, mode == SoundMeasureMode.Whole ? SoundMeasurements.Full : SoundMeasurements.None, token, job.DurationMs), token)
                .ConfigureAwait(false);
            var decoded = time.GetElapsedTime(start);
            start = time.GetTimestamp();
            var description = await portion.DescribeAsync(pass.Inputs, token).ConfigureAwait(false);
            var described = time.GetElapsedTime(start);
            if (description is not null)
            {
                // Compared before it is saved: a doubtful vector must not take the place of a good one.
                double? cosine = null;
                if (mode == SoundMeasureMode.Compare && pass.Windowed)
                {
                    var reference = await Task.Run(() => portion.Decode(job.Path, SoundMeasurements.None, token), token).ConfigureAwait(false);
                    var whole = await portion.DescribeAsync(reference.Inputs, token).ConfigureAwait(false);
                    cosine = whole is null ? 0 : SoundMath.Cosine(description.Vector, whole.Vector);
                }
                TimeSpan? written = null;
                if (cosine is null or >= LeastCosine)
                {
                    start = time.GetTimestamp();
                    await store.SaveAsync(sound.Model, job, description).ConfigureAwait(false);
                    written = time.GetElapsedTime(start);
                }
                else await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
                return new(format, new(decoded - pass.FrontEnd, pass.FrontEnd, described, written), cosine, mode != SoundMeasureMode.Whole && !pass.Windowed);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogInformation("A track of the sound measurement was skipped ({ErrorType}).", exception.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
            if (!portion.IsOver) throw;
            return null;
        }

        // The queue decides about this track on its own.
        await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// The lines of the log: counts, formats and milliseconds, nothing of the tracks.
    /// </summary>
    internal static IReadOnlyList<string> Format(IReadOnlyList<MeasuredSound> measured, int failed, SoundMeasureMode mode, string ended)
    {
        var all = string.Create(CultureInfo.InvariantCulture,
            $"Sound analysis, {(mode == SoundMeasureMode.Whole ? "whole files" : "windows")}: tracks={measured.Count} failed={failed} fallback={measured.Count(m => m.FellBack)} end={ended}");
        if (measured.Count == 0) return [all];
        return [all + Stages(measured), .. measured.GroupBy(m => m.Format).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => string.Create(CultureInfo.InvariantCulture, $"Sound analysis, {g.Key}: tracks={g.Count()} fallback={g.Count(m => m.FellBack)}") + Stages([.. g]))];
    }

    private static string Stages(IReadOnlyList<MeasuredSound> measured)
    {
        string Stage(string name, Func<SoundTimes, TimeSpan?> stage)
        {
            // The nearest rank.
            var ordered = measured.Select(m => stage(m.Times)).OfType<TimeSpan>().Select(t => t.TotalMilliseconds).Order().ToArray();
            if (ordered.Length == 0) return name + " -";
            double Percentile(double part) => ordered[Math.Max(0, (int)Math.Ceiling(ordered.Length * part) - 1)];
            return string.Create(CultureInfo.InvariantCulture, $"{name} p50={Percentile(0.5):F0} p95={Percentile(0.95):F0}");
        }
        var stages = $", ms: {Stage("decode", t => t.Decode)}; {Stage("frontend", t => t.FrontEnd)}; {Stage("model", t => t.Model)}; {Stage("write", t => t.Write)}; {Stage("total", t => t.Total)}";
        return measured.Min(m => m.Cosine) is { } least ? stages + string.Create(CultureInfo.InvariantCulture, $"; compared={measured.Count(m => m.Cosine is not null)} lowest cosine={least:F4}") : stages;
    }
}
