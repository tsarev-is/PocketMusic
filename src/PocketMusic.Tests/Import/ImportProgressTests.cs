using PocketMusic.Core.Library.Import;

namespace PocketMusic.Tests.Import;

public sealed class ImportProgressTests
{
    private ImportFixture _fx = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await ImportFixture.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
    }

    private async Task<(long Batch, IReadOnlyList<long> Items)> Batch(int count)
    {
        return await _fx.Store.CreateBatchAsync(
            ImportOrigin.Share,
            Enumerable.Range(1, count).Select(n => new NewImportItem($"{n}.mp3", "content://x/" + n, 10, ImportItemState.Staged, Kind: ImportKind.Audio)).ToList());
    }

    [Test]
    public async Task Snapshot_CountsTheFilesOfARunningBatch()
    {
        var (_, items) = await Batch(12);
        for (var i = 0; i < 3; i++)
        {
            await _fx.Store.SetStateAsync(items[i], ImportItemState.Done);
        }

        var snapshot = await _fx.Progress.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.IsActive, Is.True);
            Assert.That(snapshot.Processed, Is.EqualTo(3));
            Assert.That(snapshot.Total, Is.EqualTo(12));
            Assert.That(snapshot.UnseenErrors, Is.Zero);
            Assert.That(snapshot.Rows, Has.Count.EqualTo(12));
        });
    }

    [Test]
    public async Task Snapshot_FailuresAreUnseenUntilTheSheetIsOpened_AndStayInTheRowsUntilCleared()
    {
        var (_, items) = await Batch(4);
        await _fx.Store.SetStateAsync(items[0], ImportItemState.Done);
        await _fx.Store.SetStateAsync(items[1], ImportItemState.Failed, ImportReasons.Unreadable);
        await _fx.Store.SetStagingPathAsync(items[2], Path.Combine(Path.GetTempPath(), "staged.mp3"));
        await _fx.Store.SetStateAsync(items[2], ImportItemState.Failed, ImportReasons.NoSpace);
        await _fx.Store.SetStateAsync(items[3], ImportItemState.Done);

        var unseen = await _fx.Progress.RefreshAsync();
        await _fx.Progress.MarkErrorsSeenAsync();
        var seen = _fx.Progress.Current;
        await _fx.Service.ClearAsync();
        var cleared = await _fx.Progress.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(unseen.IsActive, Is.False);
            Assert.That(unseen.UnseenErrors, Is.EqualTo(2));
            Assert.That(seen.UnseenErrors, Is.Zero);
            Assert.That(seen.Rows.Count(r => r.State == ImportItemState.Failed), Is.EqualTo(2), "the rows stay until «Очистить»");
            Assert.That(seen.Rows.Single(r => r.Reason == ImportReasons.NoSpace).CanRetry, Is.True);
            Assert.That(seen.Rows.Single(r => r.Reason == ImportReasons.Unreadable).CanRetry, Is.False);
            Assert.That(cleared.Rows, Is.Empty);
            Assert.That(cleared.UnseenErrors, Is.Zero);
        });
    }

    [Test]
    public async Task Snapshot_AnArchiveIsNotAFileAndItsSkippedEntriesAreNotCounted()
    {
        var (batch, ids) = await _fx.Store.CreateBatchAsync(
            ImportOrigin.Share, [new NewImportItem("a.zip", "content://x/a", 10, ImportItemState.Staged, Kind: ImportKind.Zip)]);
        await _fx.Store.AddItemsAsync(
            batch,
            [
                new NewImportItem("1.mp3", "content://x/a", 5, ImportItemState.Staged, ids[0], Kind: ImportKind.Audio),
                new NewImportItem("cover.jpg", "content://x/a", 5, ImportItemState.Staged, ids[0], Kind: ImportKind.Image),
                new NewImportItem("readme.txt", "content://x/a", 5, ImportItemState.Skipped, ids[0], Reason: ImportReasons.NotAudio),
            ]);
        await _fx.Store.SetStateAsync(ids[0], ImportItemState.Done);

        var snapshot = await _fx.Progress.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Total, Is.EqualTo(1));
            Assert.That(snapshot.Rows.Select(r => r.Name), Is.EqualTo(new[] { "1.mp3", "cover.jpg", "readme.txt" }), "the unpacked archive has no row");
        });
    }

    [Test]
    public async Task Snapshots_AreThrottledToFourPerSecond()
    {
        var (_, items) = await Batch(60);
        var raised = 0;
        _fx.Progress.Changed += (_, _) => Interlocked.Increment(ref raised);
        await Task.Delay(100);
        await _fx.Progress.RefreshAsync();
        var start = raised;

        // A hundred changes inside one simulated second.
        for (var tick = 0; tick < 100; tick++)
        {
            await _fx.Store.SetStateAsync(items[tick % items.Count], ImportItemState.Done);
            _fx.Library.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        await Task.Delay(300);

        // One snapshot per 250 ms of the simulated second, never one per change.
        Assert.That(raised - start, Is.LessThanOrEqualTo(5));
        Assert.That(raised - start, Is.GreaterThanOrEqualTo(3));
    }

    [Test]
    public async Task Snapshot_WaitingForAccess_IsCountedForTheAccessScreen()
    {
        var (_, items) = await Batch(5);
        await _fx.Store.SetStateAsync(items[0], ImportItemState.WaitingAccess);
        await _fx.Store.SetStateAsync(items[1], ImportItemState.WaitingAccess);

        await _fx.Progress.RefreshAsync();

        Assert.That(_fx.Progress.WaitingCount, Is.EqualTo(2));
    }
}
