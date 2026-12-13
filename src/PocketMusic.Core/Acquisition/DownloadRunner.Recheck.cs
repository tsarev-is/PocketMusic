namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadRunner
{
    // A track that keeps going back to the queue without an end is left for the next night.
    private const int RecheckRounds = 4;

    /// <summary>
    /// Runs one find of the nightly recheck, a track or an album, through the steps every download takes, outside the queue of the owner's
    /// downloads. A part that waits for the owner (a pause, the space, «Нужна проверка») is left as it is.
    /// </summary>
    /// <param name="root">
    /// The job.
    /// </param>
    /// <param name="transfer">
    /// Its permission and budget.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Why it ended; <see cref="UpgradeRunEnd.Finished"/> also when only such parts are left.
    /// </returns>
    internal async Task<UpgradeRunEnd> RunRecheckAsync(long root, UpgradeTransfer transfer, CancellationToken token)
    {
        foreach (var job in (await _store.GetTreeAsync(root).ConfigureAwait(false)).Where(j => j is { IsWorkItem: true, RunsAtNight: true, IsFinished: false }))
            await ReadyRecheckAsync(job, token).ConfigureAwait(false);

        var rounds = 0;
        var open = int.MaxValue;
        while (true)
        {
            var tree = await _store.GetTreeAsync(root).ConfigureAwait(false);
            if (DownloadPlanner.Plan(tree, night: true).FirstOrDefault() is not { } unit)
            {
                // An album whose copy did not give every track goes on with its next whole copy.
                if (tree.FirstOrDefault(j => j.Id == root) is { Kind: DownloadKind.Album, State: DownloadState.Failed, Discography.Candidates.Count: > 1 }
                    && await _store.AdvanceDiscographyCandidateAsync(root).ConfigureAwait(false))
                    continue;
                return UpgradeRunEnd.Finished;
            }

            var left = tree.Count(j => j is { IsWorkItem: true, IsFinished: false });
            rounds = left < open ? 0 : rounds + 1;
            open = left;
            if (rounds >= RecheckRounds)
                return UpgradeRunEnd.Ended;
            if (await _store.HasOwnerWorkAsync(token).ConfigureAwait(false))
                return UpgradeRunEnd.Preempted;
            var end = await RunBudgetedAsync(unit, transfer, token).ConfigureAwait(false);
            if (end is not UpgradeRunEnd.Ended)
                return end;
        }
    }

    // Brings a track back to the queue: one a stopped process left, one that waited for the network, the space or the access.
    private async Task ReadyRecheckAsync(DownloadJob job, CancellationToken token)
    {
        if (DownloadStateMachine.IsActive(job.State))
            await RecoverAsync(job, DownloadTrigger.Recover, token).ConfigureAwait(false);
        else if (job.State == DownloadState.WaitingForNetwork)
            await _store.ApplyAsync(job.Id, DownloadTrigger.NetworkBack).ConfigureAwait(false);
        else if (job is { State: DownloadState.WaitingForUser, Reason: DownloadReason.LowSpace or DownloadReason.FileAccessRequired
            or DownloadReason.SourceDisabled })
            await _store.ApplyAsync(job.Id, DownloadTrigger.Unblock).ConfigureAwait(false);
    }
}
