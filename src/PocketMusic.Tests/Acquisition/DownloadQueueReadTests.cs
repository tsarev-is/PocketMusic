using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// What the executor and the notification read of the table that keeps every finished download, and the changes of many jobs in one step.
/// </summary>
public sealed class DownloadQueueReadTests
{
    [Test]
    public async Task TheQueueHasTheUnfinishedJobsWithTheirParentsAndTheFailedAlbums()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var done = await h.EnqueueTrackAsync("done", "Готово");
        await h.RunAsync();
        var failedTrack = await h.EnqueueTrackAsync("failed", "Ошибка");
        await SetAsync(h, failedTrack, "failed");
        var waiting = await h.EnqueueTrackAsync("waiting", "Ждёт");
        var open = await AlbumAsync(h, "open");
        await SetAsync(h, open.Tracks[0], "imported");
        var failed = await AlbumAsync(h, "failed");
        foreach (var id in failed.Tracks.Append(failed.Id))
            await SetAsync(h, id, "failed");

        var queue = (await h.Store.GetQueueAsync()).Select(j => j.Id);
        var with = (await h.Store.GetQueueAsync([done, open.Tracks[0]])).Select(j => j.Id);

        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.EqualTo(new[] { waiting, open.Id, open.Tracks[1], failed.Id }));
            Assert.That(with, Is.EqualTo(new[] { done, waiting, open.Id, open.Tracks[0], open.Tracks[1], failed.Id }));
        });
    }

    [Test]
    public async Task TheRunHasWhatIsUnfinishedAndWhatEndedSinceItBegan()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await h.EnqueueTrackAsync("old", "Давно");
        await h.RunAsync();
        h.Library.Time.Advance(TimeSpan.FromHours(1));
        var began = h.Library.Time.GetUtcNow();
        var ended = await h.EnqueueTrackAsync("ended", "Сейчас");
        await h.RunAsync();
        var open = await AlbumAsync(h, "open");
        await SetAsync(h, open.Tracks[0], "imported");

        Assert.Multiple(async () =>
        {
            Assert.That((await h.Store.GetRunAsync(began)).Select(j => j.Id), Is.EqualTo(new[] { ended, open.Id, open.Tracks[0], open.Tracks[1] }));
            Assert.That((await h.Store.GetRunAsync(null)).Select(j => j.Id), Is.EqualTo(new[] { open.Id, open.Tracks[0], open.Tracks[1] }));
        });
    }

    [Test]
    public async Task TheListLeavesOutWhatEndedBeforeDoneBegins()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await h.EnqueueTrackAsync("old", "Давно");
        var review = await h.EnqueueTrackAsync("review", "Ждёт проверки");
        await h.RunAsync();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET reason = 'awaiting_review' WHERE id = @id", ("@id", review)));
        var failed = await h.EnqueueTrackAsync("failed", "Ошибка");
        await SetAsync(h, failed, "failed");
        h.Library.Time.Advance(DownloadActions.DoneWindow + TimeSpan.FromMinutes(1));
        var done = await h.EnqueueTrackAsync("done", "Готово");
        await h.RunAsync();
        var open = await AlbumAsync(h, "open");
        await SetAsync(h, open.Tracks[0], "imported");
        var now = h.Library.Time.GetUtcNow();

        var listed = await h.Store.GetListedAsync(now - DownloadActions.DoneWindow);

        Assert.That(listed.Select(j => j.Id), Is.EqualTo(new[] { review, failed, done, open.Id, open.Tracks[0], open.Tracks[1] }));
        Assert.That(DownloadActions.Group(listed, now).SelectMany(g => g.Jobs).Select(j => j.Id),
            Is.EqualTo(DownloadActions.Group(await h.Store.GetAllAsync(), now).SelectMany(g => g.Jobs).Select(j => j.Id)), "the page shows the same");
    }

    [Test]
    public async Task TheListLeavesOutWhatTheOwnerCancelled()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var cancelled = await AlbumAsync(h, "cancelled");
        foreach (var id in cancelled.Tracks.Append(cancelled.Id))
            await SetAsync(h, id, "cancelled");
        // A track below an ended album still asks for a choice.
        var asking = await AlbumAsync(h, "asking");
        await SetAsync(h, asking.Id, "cancelled");
        await SetAsync(h, asking.Tracks[0], "cancelled");
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET state='waiting_for_user', reason='choice_required' WHERE id=@id", ("@id", asking.Tracks[1])));
        var told = new List<long>();
        foreach (var reason in new[] { "target_changed", "target_removed", "peer_unavailable", "verification_failed" })
            told.Add(await CancelledCopyAsync(h, reason));
        var revoked = await CancelledCopyAsync(h, "target_revoked");
        var now = h.Library.Time.GetUtcNow();

        var listed = await h.Store.GetListedAsync(now - DownloadActions.DoneWindow);

        Assert.That(listed.Select(j => j.Id), Is.SupersetOf(told.Concat([asking.Id, asking.Tracks[1]])));
        Assert.That(listed.Select(j => j.Id), Has.None.AnyOf([cancelled.Id, .. cancelled.Tracks, revoked]));
        await SameAsAllAsync();

        h.Library.Time.Advance(DownloadActions.DoneWindow + TimeSpan.FromMinutes(1));
        now = h.Library.Time.GetUtcNow();
        listed = await h.Store.GetListedAsync(now - DownloadActions.DoneWindow);
        Assert.That(listed.Select(j => j.Id), Is.EqualTo(new[] { asking.Id, asking.Tracks[0], asking.Tracks[1] }), "a week is enough for the rest");
        await SameAsAllAsync();

        async Task SameAsAllAsync() => Assert.That(DownloadActions.Group(listed, now).SelectMany(g => g.Jobs).Select(j => j.Id),
            Is.EqualTo(DownloadActions.Group(await h.Store.GetAllAsync(), now).SelectMany(g => g.Jobs).Select(j => j.Id)), "the page shows the same");
    }

    private static async Task<long> CancelledCopyAsync(DownloadHarness h, string reason)
    {
        var target = await ReplacementTargetTests.PublishAsync(h, reason);
        var id = (await h.Store.EnqueueReplacementAsync(target, await ReplacementTargetTests.Version(h, target),
            Core.DataSafety.Publishing.FileSwapKind.Manual, ReplacementTargetTests.Candidate(reason)))!.Value.Id;
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='cancelled', reason=@r, finished_at=@now WHERE id=@id",
            ("@r", reason), ("@now", h.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", id)));
        return id;
    }

    [Test]
    public async Task AChangeOfManyTracksLeavesEachAlbumInItsState()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await AlbumAsync(h, "first");
        var second = await AlbumAsync(h, "second");

        await h.Store.ApplyManyAsync(first.Tracks.Append(second.Tracks[0]), DownloadTrigger.Pause);
        Assert.That((await h.JobAsync(first.Id)).State, Is.EqualTo(DownloadState.Paused));
        Assert.That((await h.JobAsync(second.Id)).State, Is.EqualTo(DownloadState.Queued));

        await h.Store.ApplyManyAsync(first.Tracks, DownloadTrigger.Resume);
        Assert.That((await h.JobAsync(first.Id)).State, Is.EqualTo(DownloadState.Queued));
    }

    [Test]
    public async Task TheWifiRuleIsSetForTheGivenJobsOnly()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await h.EnqueueTrackAsync("v1", "Кукушка");
        var second = await h.EnqueueTrackAsync("v2", "Звезда");

        await h.Store.SetWifiOnlyAsync([first], true);
        Assert.That(((await h.JobAsync(first)).WifiOnly, (await h.JobAsync(second)).WifiOnly), Is.EqualTo((true, false)));

        await h.Store.SetWifiOnlyAsync([first, second], false);
        Assert.That((await h.JobAsync(first)).WifiOnly, Is.False);
    }

    private static async Task<(long Id, long[] Tracks)> AlbumAsync(DownloadHarness h, string id)
    {
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album(id, id, id + " one", id + " two"));
        return (root, (await h.ChildrenAsync(root)).Select(j => j.Id).ToArray());
    }

    private static Task SetAsync(DownloadHarness h, long id, string state) =>
        h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state = @s WHERE id = @id", ("@s", state), ("@id", id)));
}
