using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// Hears the recordings the audio analyzer was done with before a model came: the collection on the day of the installation, and all of it again
/// after a new version of the models. It keeps the conditions of the analysis of the collection and shares its decoder.
/// </summary>
internal sealed class SoundWork(SoundAnalysis sound, SoundStore store, AnalysisWork analysis, IAnalysisConditions device, AnalysisPreferences preferences,
    TimeProvider time, ILogger<SoundWork> logger)
{
    private const int PortionSize = 25;

    /// <summary>
    /// The wait after the models could not be loaded: nothing on the phone changes that within a portion.
    /// </summary>
    internal static readonly TimeSpan ModelRetry = TimeSpan.FromHours(1);

    /// <summary>
    /// When the next recording is due, or <see langword="null"/> when nothing waits or nothing can be done now.
    /// </summary>
    internal async Task<long?> NextDueAsync()
    {
        if (!sound.IsReady || !device.CanRead || analysis.WaitingForPause) return null;
        var due = await store.NextDueAsync(sound.Model).ConfigureAwait(false);
        // The end of the work has no recording of its own in the queue: the last one may have been heard with its import.
        return due is not 0 && await store.CanFinishAsync(sound.Model).ConfigureAwait(false) ? 0 : due;
    }

    /// <summary>
    /// Describes a portion of the collection. Every outcome is saved before the next recording starts.
    /// </summary>
    /// <param name="token">
    /// Stops before the next recording.
    /// </param>
    /// <param name="activeFileToken">
    /// Stops the current one.
    /// </param>
    /// <returns>
    /// The shortest wait before the next portion.
    /// </returns>
    internal async Task<TimeSpan> RunAsync(CancellationToken token, CancellationToken? activeFileToken = null)
    {
        var stop = activeFileToken ?? token;
        using var turn = await analysis.EnterDecoderAsync(token).ConfigureAwait(false);
        using var portion = sound.Begin();
        if (portion is null) return TimeSpan.Zero;
        var start = time.GetTimestamp();
        var jobs = await store.PendingAsync(sound.Model, PortionSize).ConfigureAwait(false);
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            if (Conditions() is { } wait) return wait;
            if (analysis.WaitingForPause || time.GetElapsedTime(start) >= TimeSpan.FromMinutes(4)) return TimeSpan.Zero;
            if (!await portion.OpenAsync(token).ConfigureAwait(false)) return sound.IsReady && !portion.IsOver ? ModelRetry : TimeSpan.Zero;
            if (!await portion.BeginAsync(job).ConfigureAwait(false)) continue;
            if (await DescribeAsync(portion, job, stop).ConfigureAwait(false) is { } pause) return pause;
        }

        if (!await store.CanFinishAsync(sound.Model).ConfigureAwait(false)) return TimeSpan.Zero;
        token.ThrowIfCancellationRequested();
        if (Conditions() is { } later) return later;
        if (await store.SwitchAsync(sound.Model).ConfigureAwait(false)) logger.LogInformation("The descriptions of {Model} are in use.", sound.Model);
        if (await store.PackAsync(sound.Model, token).ConfigureAwait(false)) logger.LogInformation("The vectors of the sound are packed.");
        return TimeSpan.Zero;
    }

    private TimeSpan? Conditions() => device.Hot ? AnalysisWork.ThermalRetry
        : !device.CanRead || preferences.OnlyCharging && !device.Charging && !OwnerRun.IsAsked ? TimeSpan.FromMinutes(1) : null;

    private async Task<TimeSpan?> DescribeAsync(SoundAnalysis.Portion portion, SoundJob job, CancellationToken stop)
    {
        var start = time.GetTimestamp();
        SoundPass pass;
        try
        {
            pass = await Task.Run(() => portion.Decode(job.Path, SoundMeasurements.None, stop, job.DurationMs), stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (portion.IsOver)
        {
            // «Удалить модель»: the recording waits for the next model.
            await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
            return TimeSpan.Zero;
        }
        catch (Exception exception) when (!device.CanRead && exception is IOException or UnauthorizedAccessException)
        {
            // The volume or its grant went away: the next change of the access brings the work back.
            await store.RetryAsync(sound.Model, job, countFailure: false, delay: false).ConfigureAwait(false);
            return TimeSpan.Zero;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The scanner will find out; until then the recording steps back.
            await store.RetryAsync(sound.Model, job, countFailure: false, delay: true).ConfigureAwait(false);
            return null;
        }
        catch (InvalidDataException exception)
        {
            await store.CloseAsync(sound.Model, job, SoundState.Failed, DecodeInterruptedException.Is(exception) ? AnalysisState.AppExited : "invalid_stream").ConfigureAwait(false);
            return null;
        }
        catch (NotSupportedException)
        {
            await store.CloseAsync(sound.Model, job, SoundState.Unsupported, "unsupported_codec").ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            var systemic = !device.CanRead || AnalysisWork.IsEnvironmentFailure(exception);
            await store.RetryAsync(sound.Model, job, countFailure: !systemic, delay: true).ConfigureAwait(false);
            logger.LogWarning("The sound of file {FileId} could not be read ({ErrorType}).", job.File, exception.GetType().Name);
            return systemic ? TimeSpan.FromMinutes(1) : null;
        }

        await portion.FinishAsync([job], pass, stop).ConfigureAwait(false);
        analysis.Record(pass.DurationMs, time.GetElapsedTime(start));
        return null;
    }
}
