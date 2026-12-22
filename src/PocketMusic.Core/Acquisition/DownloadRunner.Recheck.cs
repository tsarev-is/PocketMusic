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

    /// <summary>
    /// Settles the files a killed nightly pass left in the middle of their check or publication: one the journal published ends its job, any
    /// other goes back to the queue. What a live process works on is left to it.
    /// </summary>
    /// <param name="root">
    /// The job, with everything below it.
    /// </param>
    /// <returns>
    /// A task that completes when no such file is left.
    /// </returns>
    internal async Task RecoverRecheckAsync(long root)
    {
        await _recovery.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var job in (await _store.GetTreeAsync(root).ConfigureAwait(false)).Where(j => j is { IsWorkItem: true, RunsAtNight: true, StagedFile: not null }
                && DownloadStateMachine.IsActive(j.State)))
            {
                if (!IsBusy(job.Id))
                    await RecoverAsync(job, DownloadTrigger.Recover).ConfigureAwait(false);
            }
        }
        finally
        {
            _recovery.Release();
        }
    }

    /// <summary>
    /// Whether a process of this app works on the job now.
    /// </summary>
    internal bool IsBusy(long id) => RunsOf([id]).Count > 0;

    /// <summary>
    /// Stops the nightly processes that hold the jobs the owner took over and waits for their end: the jobs are in the queue then, with their
    /// bytes.
    /// </summary>
    /// <param name="jobIds">
    /// The jobs.
    /// </param>
    /// <returns>
    /// A task that completes when those processes are gone.
    /// </returns>
    internal Task GiveWayAsync(IReadOnlyCollection<long> jobIds)
    {
        var runs = RunsOf(jobIds);
        foreach (var run in runs)
            run.Preempt();
        return Task.WhenAll(runs.Select(run => run.Completion));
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
