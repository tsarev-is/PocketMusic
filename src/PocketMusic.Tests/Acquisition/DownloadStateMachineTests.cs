using PocketMusic.Core.Acquisition;
using static PocketMusic.Core.Acquisition.DownloadState;
using static PocketMusic.Core.Acquisition.DownloadTrigger;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The state machine of a job: every allowed transition, reasons and stop kinds, and rejected transitions.
/// </summary>
public sealed class DownloadStateMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The allowed transitions, written out by hand: the table of the machine must be exactly this.
    /// </summary>
    private static readonly (DownloadState From, DownloadTrigger Trigger, DownloadState To)[] Allowed =
    [
        (Queued, Start, Resolving),
        (Resolving, Resolved, Downloading),
        (Downloading, TransferCondition, Downloading), (Resolving, TransferCondition, Resolving),
        (Queued, NeedsChoice, WaitingForUser), (Resolving, NeedsChoice, WaitingForUser),
        (WaitingForUser, Chosen, Queued), (Failed, Chosen, Queued),
        (Resolving, Downloaded, Verifying), (Downloading, Downloaded, Verifying),
        (Verifying, Verified, Publishing),
        (Publishing, Published, Imported),
        (Queued, AlreadyImported, Imported), (Resolving, AlreadyImported, Imported), (Downloading, AlreadyImported, Imported),
        (Verifying, AlreadyImported, Imported), (Publishing, AlreadyImported, Imported),
        (Publishing, ReplacementSettled, Imported), (Imported, Reviewed, Imported),
        (Queued, Pause, Paused), (Resolving, Pause, Paused), (WaitingForNetwork, Pause, Paused), (Downloading, Pause, Paused),
        (WaitingForUser, Pause, Paused), (Verifying, Pause, Paused),
        (Paused, Resume, Queued),
        (Queued, WaitForNetwork, WaitingForNetwork), (Resolving, WaitForNetwork, WaitingForNetwork),
        (Downloading, WaitForNetwork, WaitingForNetwork), (WaitingForNetwork, WaitForNetwork, WaitingForNetwork),
        (WaitingForNetwork, NetworkBack, Queued),
        (Queued, WaitForUser, WaitingForUser), (Resolving, WaitForUser, WaitingForUser), (Downloading, WaitForUser, WaitingForUser),
        (Verifying, WaitForUser, WaitingForUser), (Publishing, WaitForUser, WaitingForUser), (WaitingForUser, WaitForUser, WaitingForUser), (WaitingForNetwork, WaitForUser, WaitingForUser),
        (WaitingForUser, Unblock, Queued),
        (Queued, ScheduleRefused, WaitingForUser), (WaitingForNetwork, ScheduleRefused, WaitingForUser),
        (Queued, Fail, Failed), (Resolving, Fail, Failed), (Downloading, Fail, Failed), (Verifying, Fail, Failed), (Publishing, Fail, Failed),
        (WaitingForUser, Fail, Failed), (WaitingForNetwork, Fail, Failed), (Paused, Fail, Failed),
        (Queued, Cancel, Cancelled), (Resolving, Cancel, Cancelled), (WaitingForNetwork, Cancel, Cancelled), (Downloading, Cancel, Cancelled),
        (Paused, Cancel, Cancelled), (WaitingForUser, Cancel, Cancelled), (Verifying, Cancel, Cancelled),
        (Failed, Cancel, Cancelled),
        (Failed, Retry, Queued),
        (Failed, RetryChild, Queued),
        (Resolving, Recover, Queued), (Downloading, Recover, Queued), (Verifying, Recover, Queued), (Publishing, Recover, Queued),
        (Queued, Recover, Queued),
        (Queued, SystemStop, Queued), (Resolving, SystemStop, Queued), (Downloading, SystemStop, Queued), (Verifying, SystemStop, Queued),
        (Publishing, SystemStop, Queued),
        (Queued, UserStop, Paused), (Resolving, UserStop, Paused), (Downloading, UserStop, Paused), (Verifying, UserStop, Paused),
        (Publishing, UserStop, Paused), (WaitingForNetwork, UserStop, Paused),
    ];

    private static IEnumerable<TestCaseData> AllowedCases() =>
        Allowed.Select(t => new TestCaseData(t.From, t.Trigger, t.To).SetName($"Allowed_{t.From}_{t.Trigger}_{t.To}"));

    [TestCaseSource(nameof(AllowedCases))]
    public void AllowedTransition_IsAccepted(DownloadState from, DownloadTrigger trigger, DownloadState to)
    {
        var job = new DownloadJob { Id = 1, State = from, Reason = DownloadReason.Blocked };

        var result = DownloadStateMachine.Apply(job, trigger, DownloadReason.Other, Now);

        Assert.Multiple(() =>
        {
            Assert.That(result.Accepted, Is.True);
            Assert.That(result.Job.State, Is.EqualTo(to));
            Assert.That(result.Job.UpdatedAt, Is.EqualTo(Now));
        });
    }

    [Test]
    public void Table_HasExactlyTheAllowedTransitions()
    {
        var expected = Allowed.ToDictionary(t => (t.From, t.Trigger), t => t.To);
        Assert.That(DownloadStateMachine.Transitions, Is.EquivalentTo(expected));
    }

    [TestCase(Imported, Start)]
    [TestCase(Imported, Retry)]
    [TestCase(Cancelled, Resume)]
    [TestCase(Queued, Published)]
    [TestCase(Downloading, Verified)]
    [TestCase(Paused, Start)]
    [TestCase(Failed, Pause)]
    [TestCase(Publishing, Pause)]
    [TestCase(Publishing, Cancel)]
    [TestCase(Cancelled, RetryChild)]
    [TestCase(Cancelled, Retry)]
    public void InvalidTransition_IsRejectedAndKeepsTheJob(DownloadState from, DownloadTrigger trigger)
    {
        var job = new DownloadJob { Id = 1, State = from, Attempt = 2 };

        var result = DownloadStateMachine.Apply(job, trigger, DownloadReason.None, Now);

        Assert.Multiple(() =>
        {
            Assert.That(result.Accepted, Is.False);
            Assert.That(result.Job, Is.SameAs(job));
        });
    }

    [Test]
    public void ProtectedItem_IsNotRetried()
    {
        var job = new DownloadJob { State = Failed, Reason = DownloadReason.Protected };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadStateMachine.Apply(job, Retry, DownloadReason.None, Now).Accepted, Is.False);
            Assert.That(DownloadStateMachine.Apply(job, RetryChild, DownloadReason.None, Now).Accepted, Is.False);
            Assert.That(DownloadStateMachine.Apply(job, Chosen, DownloadReason.None, Now).Accepted, Is.False);
        });
    }

    [TestCase(Retry)]
    [TestCase(RetryChild)]
    [TestCase(Chosen)]
    public void OwnersNewAttempt_CountsFromZeroAndPinsTheActiveVersionAgain(DownloadTrigger trigger)
    {
        var job = new DownloadJob { State = Failed, Reason = DownloadReason.ExtractorBroken, Attempt = 3, EngineVersion = "2026.10.01", ErrorDetail = "extractor" };

        var next = DownloadStateMachine.Apply(job, trigger, DownloadReason.None, Now).Job;

        Assert.Multiple(() =>
        {
            Assert.That(next.State, Is.EqualTo(Queued));
            Assert.That(next.Attempt, Is.Zero);
            Assert.That(next.EngineVersion, Is.Null);
            Assert.That(next.ErrorDetail, Is.Null);
        });
    }

    [Test]
    public void AutomaticContinuation_KeepsTheVersionOfTheJob()
    {
        var job = new DownloadJob { State = Downloading, Attempt = 1, EngineVersion = "2026.10.01" };

        var next = DownloadStateMachine.Apply(job, Recover, DownloadReason.None, Now).Job;

        Assert.That(next.EngineVersion, Is.EqualTo("2026.10.01"));
    }

    [Test]
    public void NormalPath_GoesThroughEveryStepAndCountsTheAttempt()
    {
        var job = new DownloadJob { State = Queued };
        var states = new List<DownloadState>();
        foreach (var trigger in new[] { Start, Resolved, Downloaded, Verified, Published })
        {
            job = DownloadStateMachine.Apply(job, trigger, DownloadReason.None, Now).Job;
            states.Add(job.State);
        }

        Assert.Multiple(() =>
        {
            Assert.That(states, Is.EqualTo(new[] { Resolving, Downloading, Verifying, Publishing, Imported }));
            Assert.That(job.Attempt, Is.EqualTo(1));
            Assert.That(job.FinishedAt, Is.EqualTo(Now));
            Assert.That(DownloadStateMachine.IsTerminal(job.State), Is.True);
        });
    }

    [TestCase(Pause, StopKind.UserPause)]
    [TestCase(UserStop, StopKind.UserStop)]
    [TestCase(SystemStop, StopKind.SystemStopped)]
    [TestCase(ScheduleRefused, StopKind.ScheduleRefused)]
    [TestCase(WaitForNetwork, StopKind.Network)]
    [TestCase(Start, StopKind.None)]
    public void Stops_AreTold(DownloadTrigger trigger, StopKind kind)
    {
        var job = new DownloadJob { State = Queued, StopKind = StopKind.None };

        Assert.That(DownloadStateMachine.Apply(job, trigger, DownloadReason.None, Now).Job.StopKind, Is.EqualTo(kind));
    }

    [Test]
    public void Reasons_FollowTheTrigger()
    {
        var queued = new DownloadJob { State = Queued };
        Assert.Multiple(() =>
        {
            Assert.That(DownloadStateMachine.Apply(queued, NeedsChoice, DownloadReason.None, Now).Job.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
            Assert.That(DownloadStateMachine.Apply(queued, ScheduleRefused, DownloadReason.None, Now).Job.Reason, Is.EqualTo(DownloadReason.ScheduleRefused));
            Assert.That(DownloadStateMachine.Apply(queued, AlreadyImported, DownloadReason.None, Now).Job.Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
            Assert.That(DownloadStateMachine.Apply(queued, WaitForNetwork, DownloadReason.WifiRequired, Now).Job.Reason, Is.EqualTo(DownloadReason.WifiRequired));
            Assert.That(DownloadStateMachine.Apply(queued, WaitForNetwork, DownloadReason.None, Now).Job.Reason, Is.EqualTo(DownloadReason.NoNetwork));
            Assert.That(DownloadStateMachine.Apply(queued, WaitForUser, DownloadReason.LowSpace, Now).Job.Reason, Is.EqualTo(DownloadReason.LowSpace));
            Assert.That(DownloadStateMachine.Apply(queued, Fail, DownloadReason.Blocked, Now).Job.Reason, Is.EqualTo(DownloadReason.Blocked));
            Assert.That(DownloadStateMachine.Apply(queued with { Reason = DownloadReason.LowSpace }, Start, DownloadReason.None, Now).Job.Reason,
                Is.EqualTo(DownloadReason.None), "a started job has no reason left");
        });
    }

    [Test]
    public async Task Store_InvalidTransition_LogsAcq001AndLeavesTheRow()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, Cancel);
        var before = await h.JobAsync(id);

        var result = await h.Store.ApplyAsync(id, Resume);

        var after = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(result!.Accepted, Is.False);
            Assert.That(after, Is.EqualTo(before));
            Assert.That(h.Library.Log.WithCode(DownloadStateMachine.RejectedCode), Is.Not.Empty);
        });
    }

    [Test]
    public async Task Store_AllowedTransition_IsWrittenAndTheParentFollows()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var child = (await h.ChildrenAsync(root))[0];

        await h.Store.ApplyAsync(child.Id, Start);
        await h.Store.ApplyAsync(child.Id, Resolved);

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(child.Id)).State, Is.EqualTo(Downloading));
            Assert.That((await h.JobAsync(root)).State, Is.EqualTo(Downloading));
        });
    }
}
