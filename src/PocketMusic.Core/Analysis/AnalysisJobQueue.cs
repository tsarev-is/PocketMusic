using PocketMusic.Core.Metadata.AcoustId;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Selects due work for the Android analysis jobs and waits for each job's startup dependencies.
/// </summary>
internal sealed class AnalysisJobQueue(AnalysisWork work, AnalysisStore store, AcoustIdWork lookup, IAnalysisConditions device,
    DecodeRecovery? decodes = null, PocketMusic.Core.Analysis.Sound.SoundWork? sound = null)
{
    internal const int Imports = 7200, Collection = 7201, Lookup = 7202, Sound = 7203;

    /// <summary>
    /// Whether a job ID belongs to the analysis.
    /// </summary>
    internal static bool IsJob(int job) => job is >= Imports and <= Sound;

    internal Task<long?> NextDueAsync(int job)
    {
        if (job == Lookup) return lookup.NextDueAsync();
        if (job == Sound) return sound?.NextDueAsync() ?? Task.FromResult<long?>(null);
        return device.CanRead && !work.WaitingForPause ? store.NextDueAsync(job == Imports) : Task.FromResult<long?>(null);
    }

    internal async Task<TimeSpan> RunAsync(int job, Task databaseReady, Task recovery, CancellationToken token, CancellationToken activeFileToken)
    {
        if (job != Lookup && !device.CanRead) return TimeSpan.Zero;
        await databaseReady.WaitAsync(token).ConfigureAwait(false);
        if (job == Lookup)
        {
            await lookup.RunAsync(token).ConfigureAwait(false);
            return TimeSpan.Zero;
        }

        await recovery.WaitAsync(token).ConfigureAwait(false);
        // A file the previous process died on is marked before the queue can pick it.
        if (decodes is not null) await decodes.EnsureAsync().WaitAsync(token).ConfigureAwait(false);
        if (job == Sound) return sound is null ? TimeSpan.Zero : await sound.RunAsync(token, activeFileToken).ConfigureAwait(false);
        return await work.RunAsync(job == Imports, token, activeFileToken).ConfigureAwait(false);
    }
}
