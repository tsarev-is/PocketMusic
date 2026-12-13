namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The result of applying a trigger to a job.
/// </summary>
/// <param name="Accepted">
/// Whether the transition is allowed.
/// </param>
/// <param name="Job">
/// The job after the transition, or the unchanged job when it was rejected.
/// </param>
public sealed record DownloadTransition(bool Accepted, DownloadJob Job)
{
    /// <summary>
    /// The network track the transaction made a track of the library, by its negative number, and that track.
    /// </summary>
    internal (long From, long To)? Adopted { get; init; }
}

/// <summary>
/// The state machine of a download job: a table of allowed transitions; every change of state goes
/// through it, and a transition that is not in the table leaves the job as it is.
/// </summary>
public static class DownloadStateMachine
{
    /// <summary>
    /// The code written to the diagnostics log when a transition is rejected.
    /// </summary>
    public const string RejectedCode = "ACQ-001";

    private static readonly DownloadState[] Unfinished =
    [
        DownloadState.Queued, DownloadState.Resolving, DownloadState.WaitingForNetwork, DownloadState.Downloading,
        DownloadState.Paused, DownloadState.WaitingForUser, DownloadState.Verifying, DownloadState.Publishing,
    ];

    private static readonly Dictionary<(DownloadState From, DownloadTrigger Trigger), DownloadState> Table = Build();

    /// <summary>
    /// Gets every allowed transition, for tests and diagnostics.
    /// </summary>
    public static IReadOnlyDictionary<(DownloadState From, DownloadTrigger Trigger), DownloadState> Transitions => Table;

    /// <summary>
    /// Tells whether a state is final: «готово» and «отменено».
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for <see cref="DownloadState.Imported"/> and <see cref="DownloadState.Cancelled"/>.
    /// </returns>
    public static bool IsTerminal(DownloadState state)
    {
        return state is DownloadState.Imported or DownloadState.Cancelled;
    }

    /// <summary>
    /// Tells whether a job in the state is being worked on by an executor.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for resolving, downloading, verifying and publishing.
    /// </returns>
    public static bool IsActive(DownloadState state)
    {
        return state is DownloadState.Resolving or DownloadState.Downloading or DownloadState.Verifying or DownloadState.Publishing;
    }

    /// <summary>
    /// Tells whether a job in the state is not finished (counts in the badge of «Загрузки»).
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// <see langword="true"/> unless the job is imported, failed or cancelled.
    /// </returns>
    public static bool IsUnfinished(DownloadState state)
    {
        return Array.IndexOf(Unfinished, state) >= 0;
    }

    /// <summary>
    /// Applies a trigger.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="trigger">
    /// The event.
    /// </param>
    /// <param name="reason">
    /// The reason of a wait or of an error; ignored by the other triggers.
    /// </param>
    /// <param name="now">
    /// The time of the change.
    /// </param>
    /// <returns>
    /// The transition; a rejected one keeps the job unchanged.
    /// </returns>
    public static DownloadTransition Apply(DownloadJob job, DownloadTrigger trigger, DownloadReason reason, DateTimeOffset now)
    {
        if (!Table.TryGetValue((job.State, trigger), out var to)
            || (trigger == DownloadTrigger.Retry && DownloadActions.IsFinalReason(job.Reason))
            || (trigger is DownloadTrigger.RetryChild or DownloadTrigger.Chosen && DownloadActions.IsFinalReason(job.Reason)))
        {
            return new DownloadTransition(false, job);
        }

        var next = job with
        {
            State = to,
            Reason = ReasonAfter(trigger, reason),
            StopKind = StopKindAfter(trigger, job),
            UpdatedAt = now,
            FinishedAt = to is DownloadState.Imported or DownloadState.Cancelled or DownloadState.Failed ? now : null,
        };

        if (trigger is DownloadTrigger.Start)
        {
            next = next with { Attempt = job.Attempt + 1 };
        }

        if (trigger is DownloadTrigger.Retry or DownloadTrigger.RetryChild or DownloadTrigger.Chosen)
        {
            // A new attempt after the owner's action: the attempts count from zero and the version active now is pinned again
            // (the extractor runtime: a retry of a finished job takes the active version).
            next = next with { ErrorDetail = null, Attempt = 0, EngineVersion = null };
        }

        return new DownloadTransition(true, next);
    }

    private static DownloadReason ReasonAfter(DownloadTrigger trigger, DownloadReason reason)
    {
        return trigger switch
        {
            DownloadTrigger.NeedsChoice => DownloadReason.ChoiceRequired,
            DownloadTrigger.ScheduleRefused => DownloadReason.ScheduleRefused,
            // A replacement candidate that already is the track's file ends «Уже эта копия».
            DownloadTrigger.AlreadyImported => reason == DownloadReason.AlreadyThisCopy ? reason : DownloadReason.AlreadyInCollection,
            DownloadTrigger.WaitForNetwork => reason == DownloadReason.WifiRequired ? DownloadReason.WifiRequired : DownloadReason.NoNetwork,
            // A cancel keeps the reason it was given: a replacement candidate says why it stopped («Файл трека изменился»).
            DownloadTrigger.WaitForUser or DownloadTrigger.Fail or DownloadTrigger.TransferCondition or DownloadTrigger.Cancel => reason,
            // A replacement candidate that ends without a switch says why: «Ждёт проверки», «Другая запись, замены нет».
            DownloadTrigger.ReplacementSettled or DownloadTrigger.Reviewed => reason,
            _ => DownloadReason.None,
        };
    }

    private static StopKind StopKindAfter(DownloadTrigger trigger, DownloadJob job)
    {
        return trigger switch
        {
            DownloadTrigger.Pause => StopKind.UserPause,
            DownloadTrigger.UserStop => StopKind.UserStop,
            DownloadTrigger.SystemStop => StopKind.SystemStopped,
            DownloadTrigger.ScheduleRefused => StopKind.ScheduleRefused,
            DownloadTrigger.WaitForNetwork => StopKind.Network,
            // A job the system stopped keeps the mark while it waits in the queue, so its row says «продолжится само».
            DownloadTrigger.Recover when job.StopKind == StopKind.SystemStopped => StopKind.SystemStopped,
            _ => StopKind.None,
        };
    }

    private static Dictionary<(DownloadState, DownloadTrigger), DownloadState> Build()
    {
        var table = new Dictionary<(DownloadState, DownloadTrigger), DownloadState>();

        void Add(DownloadTrigger trigger, DownloadState to, params DownloadState[] from)
        {
            foreach (var state in from)
            {
                table[(state, trigger)] = to;
            }
        }

        // The main path.
        Add(DownloadTrigger.Start, DownloadState.Resolving, DownloadState.Queued);
        Add(DownloadTrigger.Resolved, DownloadState.Downloading, DownloadState.Resolving);
        Add(DownloadTrigger.TransferCondition, DownloadState.Downloading, DownloadState.Downloading);
        Add(DownloadTrigger.TransferCondition, DownloadState.Resolving, DownloadState.Resolving);
        Add(DownloadTrigger.NeedsChoice, DownloadState.WaitingForUser, DownloadState.Queued, DownloadState.Resolving);
        // «Другой источник» of a failed track is a choice too.
        Add(DownloadTrigger.Chosen, DownloadState.Queued, DownloadState.WaitingForUser, DownloadState.Failed);
        // A file already in staging (downloaded before the process died) goes straight to the check.
        Add(DownloadTrigger.Downloaded, DownloadState.Verifying, DownloadState.Resolving, DownloadState.Downloading);
        Add(DownloadTrigger.Verified, DownloadState.Publishing, DownloadState.Verifying);
        Add(DownloadTrigger.Published, DownloadState.Imported, DownloadState.Publishing);
        Add(DownloadTrigger.AlreadyImported, DownloadState.Imported,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing);
        // A replacement candidate the journal kept for review or rejected leaves publishing without an error; the decision in
        // «Нужна проверка» then updates the finished row (the store allows it only from «Ждёт проверки»).
        Add(DownloadTrigger.ReplacementSettled, DownloadState.Imported, DownloadState.Publishing);
        Add(DownloadTrigger.Reviewed, DownloadState.Imported, DownloadState.Imported);

        // Pause and continue: a paused job continues only by «Продолжить».
        Add(DownloadTrigger.Pause, DownloadState.Paused,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.WaitingForNetwork, DownloadState.Downloading,
            DownloadState.WaitingForUser, DownloadState.Verifying);
        Add(DownloadTrigger.Resume, DownloadState.Queued, DownloadState.Paused);

        // Waits.
        Add(DownloadTrigger.WaitForNetwork, DownloadState.WaitingForNetwork,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.WaitingForNetwork);
        Add(DownloadTrigger.NetworkBack, DownloadState.Queued, DownloadState.WaitingForNetwork);
        Add(DownloadTrigger.WaitForUser, DownloadState.WaitingForUser,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing,
            DownloadState.WaitingForUser, DownloadState.WaitingForNetwork);
        Add(DownloadTrigger.Unblock, DownloadState.Queued, DownloadState.WaitingForUser);
        Add(DownloadTrigger.ScheduleRefused, DownloadState.WaitingForUser, DownloadState.Queued, DownloadState.WaitingForNetwork);

        // Errors, cancel and retry.
        Add(DownloadTrigger.Fail, DownloadState.Failed,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing,
            DownloadState.WaitingForUser, DownloadState.WaitingForNetwork, DownloadState.Paused);
        // Publication is the commit point: once the verified file is handed to the journal it ends in the collection, so a
        // publishing job can no longer be cancelled (or paused). «Отменено» is final: a retry of a cancelled track is a new job.
        Add(DownloadTrigger.Cancel, DownloadState.Cancelled, [.. Unfinished.Where(u => u != DownloadState.Publishing), DownloadState.Failed]);
        Add(DownloadTrigger.Retry, DownloadState.Queued, DownloadState.Failed);
        Add(DownloadTrigger.RetryChild, DownloadState.Queued, DownloadState.Failed);

        // Stops and the start of a new process.
        Add(DownloadTrigger.Recover, DownloadState.Queued,
            DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing, DownloadState.Queued);
        Add(DownloadTrigger.SystemStop, DownloadState.Queued,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing);
        Add(DownloadTrigger.UserStop, DownloadState.Paused,
            DownloadState.Queued, DownloadState.Resolving, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Publishing,
            DownloadState.WaitingForNetwork);
        return table;
    }
}
