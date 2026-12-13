using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// What a full download of an upgrade may spend. The pipeline asks it on every report of the transfer.
/// </summary>
internal interface ITransferBudget
{
    /// <summary>
    /// The bytes left for the day.
    /// </summary>
    long Remaining { get; }

    /// <summary>
    /// Counts the traffic so far and looks at the conditions of the phone.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the step must stop now.
    /// </returns>
    Task<bool> ObserveAsync();
}

/// <summary>
/// The permission and the budget of one upgrade download.
/// </summary>
internal sealed record UpgradeTransfer(OutboundIntent Intent, ITransferBudget Budget)
{
    /// <summary>
    /// The size of the whole file the budget still covers: the bytes left and the part an earlier day brought.
    /// </summary>
    internal long LargestFile { get; init; }

    /// <summary>
    /// Takes the track of the day when the first bytes of the file arrive: a file the server refuses costs none.
    /// <see langword="false"/>: the day has no track left.
    /// </summary>
    internal Func<Task<bool>>? Began { get; init; }

    /// <summary>
    /// How long the source asked to wait, when it limited the rate.
    /// </summary>
    internal TimeSpan? RetryAfter { get; set; }

    internal bool HasBegun { get; set; }
}

/// <summary>
/// Why a run of an upgrade ended.
/// </summary>
internal enum UpgradeRunEnd
{
    /// <summary>
    /// The job ended: published, waiting for review, refused, failed or cancelled.
    /// </summary>
    Finished,

    /// <summary>
    /// A download of the owner came: the job waits in the queue with its bytes.
    /// </summary>
    Preempted,

    /// <summary>
    /// The budget does not cover the file or is spent: the bytes stay for the next day.
    /// </summary>
    Budget,

    /// <summary>
    /// The phone, the system or the owner stopped it.
    /// </summary>
    Stopped,

    /// <summary>
    /// The process ended by itself, and something of the job is left: a track that waits, or one that is tried again.
    /// </summary>
    Ended,
}

public sealed partial class DownloadRunner
{
    /// <summary>
    /// Runs one upgrade through the steps every download takes, outside the queue of the owner's downloads: a download of the owner that appears stops it at once and keeps its bytes.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="transfer">
    /// Its permission and budget.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Why it ended.
    /// </returns>
    internal async Task<UpgradeRunEnd> RunUpgradeAsync(long id, UpgradeTransfer transfer, CancellationToken token)
    {
        if (await ReadyUpgradeAsync(id, token).ConfigureAwait(false) is not { } job)
            return UpgradeRunEnd.Finished;
        if (await _store.HasOwnerWorkAsync(token).ConfigureAwait(false))
            return UpgradeRunEnd.Preempted;

        var end = await RunBudgetedAsync(new DownloadUnit(job, [job]), transfer, token).ConfigureAwait(false);
        return await _store.GetAsync(id).ConfigureAwait(false) is not { IsFinished: false } ? UpgradeRunEnd.Finished
            : end == UpgradeRunEnd.Ended ? UpgradeRunEnd.Stopped : end;
    }

    // One process of work without a press: it spends the budget of the day, and a download of the owner stops it at once.
    private async Task<UpgradeRunEnd> RunBudgetedAsync(DownloadUnit plan, UpgradeTransfer transfer, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, transfer.Intent.OwnerCancellation);
        var run = new UnitRun(new ExecutorRun(stop));
        var partial = _files.SizeOf(DownloadStaging.Of(_directories.StagingDirectory, plan.Owner.Id));
        var unit = plan with { Upgrade = transfer with { LargestFile = partial + transfer.Budget.Remaining } };
        _running[unit] = run;
        var checking = 0;
        void GiveWay() => _ = CheckOwnerWorkAsync();
        async Task CheckOwnerWorkAsync()
        {
            // The reports of the upgrade itself raise the event too: one look at a time is enough, and one after the last change.
            if (Interlocked.Increment(ref checking) > 1)
                return;
            do
            {
                Interlocked.Exchange(ref checking, 1);
                try
                {
                    if (await _store.HasOwnerWorkAsync(CancellationToken.None).ConfigureAwait(false))
                        run.Preempt();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogWarning(exception, "The queue could not be read while an upgrade runs.");
                }
            }
            while (Interlocked.CompareExchange(ref checking, 0, 1) != 1);
        }

        _store.Changed += GiveWay;
        try
        {
            GiveWay();
            await RunUnitAsync(unit, run).ConfigureAwait(false);
        }
        finally
        {
            _store.Changed -= GiveWay;
            _running.TryRemove(unit, out _);
            run.Dispose();
        }

        transfer.RetryAfter = unit.Upgrade.RetryAfter;
        return run.BudgetStop ? UpgradeRunEnd.Budget : run.Preempted ? UpgradeRunEnd.Preempted
            : stop.IsCancellationRequested ? UpgradeRunEnd.Stopped : run.IsReplan ? UpgradeRunEnd.Stopped : UpgradeRunEnd.Ended;
    }

    // The first bytes of the file are there: the download counts as started, once.
    private static async Task<bool> HasBegunAsync(UpgradeTransfer upgrade) =>
        upgrade.HasBegun || (upgrade.HasBegun = upgrade.Began is null || await upgrade.Began().ConfigureAwait(false));

    // The bytes of the pipeline and the bytes the phone counted: whichever reaches the limit first stops the transfer.
    private static async Task<bool> IsOverBudgetAsync(UpgradeTransfer upgrade, ItemProgress progress) =>
        progress.BytesDone >= upgrade.LargestFile || !await upgrade.Budget.ObserveAsync().ConfigureAwait(false);

    // Brings an upgrade back to the queue: one a stopped process left, one that waited for the network, for space or for access.
    private async Task<DownloadJob?> ReadyUpgradeAsync(long id, CancellationToken token)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is not { IsUpgrade: true, IsFinished: false } job)
            return null;
        if (DownloadStateMachine.IsActive(job.State))
            await RecoverAsync(job, DownloadTrigger.Recover, token).ConfigureAwait(false);
        else if (job.State != DownloadState.Queued)
            await _store.ApplyAsync(id, job.State switch
            {
                DownloadState.WaitingForNetwork => DownloadTrigger.NetworkBack,
                DownloadState.Paused => DownloadTrigger.Resume,
                _ => DownloadTrigger.Unblock,
            }).ConfigureAwait(false);
        return await _store.GetAsync(id).ConfigureAwait(false) is { State: DownloadState.Queued } ready ? ready : null;
    }
}
