using PocketMusic.Core.Platform;
using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Import;

public sealed class ImportAccessTests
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

    private ImportSource[] Twenty()
    {
        return Enumerable.Range(1, 20).Select(n => _fx.Source($"{n:00}.mp3", _fx.Mp3("Песня " + n, "Кино", "Альбом", n))).ToArray();
    }

    [Test]
    public async Task Share_BeforeAccessIsGiven_WaitsInStagingAndIsImportedAfterTheGrant()
    {
        _fx.Library.Storage.HasCollectionAccess = false;

        await _fx.ShareAsync(Twenty().Take(3).ToArray());

        var waiting = await _fx.Progress.RefreshAsync();
        Assert.Multiple(() =>
        {
            Assert.That(waiting.Waiting, Is.EqualTo(3));
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(3));
            Assert.That(_fx.Data.LibraryFiles(), Is.Empty);
        });

        _fx.Library.Storage.HasCollectionAccess = true;
        _fx.Library.Storage.RaiseChanged();
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(3));
            Assert.That(_fx.Progress.RefreshAsync().Result.Waiting, Is.Zero);
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Share_AfterARebootBeforeTheGrant_TheWaitingFilesAndTheCounterAreTheSame()
    {
        _fx.Library.Storage.HasCollectionAccess = false;
        await _fx.ShareAsync(Twenty().Take(3).ToArray());

        _fx.Restart();
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        var snapshot = await _fx.Progress.RefreshAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Waiting, Is.EqualTo(3));
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(3));
        });
    }

    [Test]
    public async Task Access_RevokedInTheMiddleOfTwentyFiles_KeepsThePublishedAndTheStagedAndTouchesNoLibraryData()
    {
        var published = 0;
        _fx.Publishing.BeforePublish = _ =>
        {
            if (++published == 8)
            {
                // The owner takes the access away while the eighth file is on its way.
                _fx.Library.Storage.HasCollectionAccess = false;
            }
        };

        await _fx.ShareAsync(Twenty());

        var items = await _fx.ItemsAsync();
        var filesAfterRevoke = _fx.Files();
        var jobsAfterRevoke = _fx.Library.Count("SELECT COUNT(*) FROM publish_job");
        Assert.Multiple(() =>
        {
            Assert.That(items.Count(i => i.State == ImportItemState.Done), Is.EqualTo(8));
            Assert.That(items.Count(i => i.State == ImportItemState.WaitingAccess), Is.EqualTo(12));
            Assert.That(_fx.Tracks(), Is.EqualTo(8));
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(12));
        });

        // Waiting again changes nothing in the library or the journal.
        _fx.Service.Kick();
        await _fx.Service.WaitIdleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Files(), Is.EqualTo(filesAfterRevoke));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job"), Is.EqualTo(jobsAfterRevoke));
        });

        _fx.Publishing.BeforePublish = null;
        _fx.Library.Storage.HasCollectionAccess = true;
        _fx.Library.Storage.RaiseChanged();
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(20), "the rest is published, nothing twice");
            Assert.That(_fx.Files(), Is.EqualTo(20));
            Assert.That(_fx.Data.LibraryFiles(), Has.Count.EqualTo(20));
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Access_RevokedUnderTheCopy_PutsTheFileBackToWaitingAndPublishesItWhenAccessIsBack()
    {
        _fx.Data.Files.CopyFailure = new UnauthorizedAccessException("EACCES");
        _fx.Publishing.BeforePublish = _ => _fx.Library.Storage.HasCollectionAccess = false;

        await _fx.ShareAsync(Twenty().Take(3).ToArray());

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(i => i.State), Is.All.EqualTo(ImportItemState.WaitingAccess));
            Assert.That(items[0].PublishJobId, Is.Not.Null, "the journal row stays with the item");
            Assert.That(_fx.Tracks(), Is.Zero);
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(3));
        });

        _fx.Data.Files.CopyFailure = null;
        _fx.Publishing.BeforePublish = null;
        _fx.Library.Storage.HasCollectionAccess = true;
        _fx.Library.Storage.RaiseChanged();
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(3));
            Assert.That(_fx.Files(), Is.EqualTo(3));
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Kill_InTheMiddleOfAPublication_AfterRestartTheFileIsPublishedOnce()
    {
        _fx.Data.Restart(new ThrowingCrashPoint(CrashSteps.Copied));
        var sources = Twenty().Take(3).ToArray();

        await _fx.Service.ReceiveAsync(ImportOrigin.Share, sources);
        await _fx.Service.WaitIdleAsync();
        Assert.That(_fx.Tracks(), Is.Zero, "the first publication was killed after its copy was made");

        _fx.Restart();
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(3));
            Assert.That(_fx.Files(), Is.EqualTo(3));
            Assert.That(_fx.Data.LibraryFiles(), Has.Count.EqualTo(3));
            Assert.That(items.Select(i => i.State), Is.All.EqualTo(ImportItemState.Done));
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }
}
