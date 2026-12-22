using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

public sealed class ImportIntakeTests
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

    [Test]
    public async Task Receive_StreamFailsInTheMiddle_FailsOnlyThatFileAndDeletesItsPartialCopy()
    {
        var good = _fx.Source("a.mp3", _fx.Mp3("Звезда"));
        var broken = _fx.Source("b.mp3", _fx.Mp3("Кукушка"));
        var other = _fx.Source("c.mp3", _fx.Mp3("Печаль"));
        _fx.Streams.Failing.Add(broken.Reference);

        var result = await _fx.Intake.ReceiveAsync(ImportOrigin.Share, [good, broken, other]);

        var items = await _fx.Store.GetItemsAsync(result.BatchId);
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(i => i.State), Is.EqualTo(new[] { ImportItemState.Staged, ImportItemState.Failed, ImportItemState.Staged }));
            Assert.That(items[1].Reason, Is.EqualTo(ImportReasons.ReceiveFailed));
            Assert.That(items[1].StagingPath, Is.Null);
            Assert.That(items[0].Sha256, Has.Length.EqualTo(64));
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(2), "no partial file is left");
        });
    }

    [Test]
    public async Task Receive_TellsOfEachFileAsSoonAsItIsSettled()
    {
        var good = _fx.Source("a.mp3", _fx.Mp3("Звезда"));
        var broken = _fx.Source("b.mp3", _fx.Mp3("Кукушка"));
        var other = _fx.Source("c.mp3", _fx.Mp3("Печаль"));
        _fx.Streams.Failing.Add(broken.Reference);
        _fx.Library.Storage.HasCollectionAccess = false;
        var told = new List<string>();
        var states = new List<ImportItemState[]>();

        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [good, broken, other], settled: address =>
        {
            told.Add(address);
            states.Add(_fx.Library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "SELECT state FROM import_item ORDER BY id", r => r.GetString(0)))
                .Select(state => Enum.Parse<ImportItemState>(state.Replace("_", ""), ignoreCase: true)).ToArray());
        });
        await _fx.Service.WaitIdleAsync();

        Assert.That(told, Is.EqualTo(new[] { good.Reference, broken.Reference, other.Reference }));
        Assert.That(states[0], Is.EqualTo(new[] { ImportItemState.Staged, ImportItemState.Receiving, ImportItemState.Receiving }), "not at the end of the batch");
        Assert.That(states[1], Is.EqualTo(new[] { ImportItemState.Staged, ImportItemState.Failed, ImportItemState.Receiving }));
    }

    [Test]
    public async Task Receive_ComputesTheHashOfTheBytesItWrote()
    {
        var bytes = _fx.Mp3("Звезда");
        var result = await _fx.Intake.ReceiveAsync(ImportOrigin.Picker, [_fx.Source("a.mp3", bytes)]);

        var item = (await _fx.Store.GetItemsAsync(result.BatchId)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Sha256, Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))));
            Assert.That(item.Size, Is.EqualTo(bytes.Length));
            Assert.That(File.ReadAllBytes(item.StagingPath!), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task Receive_SameStreamTwiceWhileWaiting_KeepsOneCopy()
    {
        _fx.Library.Storage.HasCollectionAccess = false;
        var bytes = _fx.Mp3("Звезда");

        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a.mp3", bytes)]);
        await _fx.Service.WaitIdleAsync();
        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a-again.mp3", bytes)]);
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        var snapshot = await _fx.Progress.RefreshAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.StagingFiles(), Has.Count.EqualTo(1));
            Assert.That(items.Select(i => i.State), Is.EqualTo(new[] { ImportItemState.WaitingAccess, ImportItemState.Duplicate }));
            Assert.That(snapshot.Waiting, Is.EqualTo(1), "the counter grows by one");
        });
    }

    [Test]
    public async Task Receive_StreamRefusedBeforeTheFirstByte_FailsQuietlyWithoutWarningsAboutFilesThatNeverExisted()
    {
        var refused = _fx.Source("a.mp3", _fx.Mp3("Звезда"));
        _fx.Streams.Refusing.Add(refused.Reference);

        var result = await _fx.Intake.ReceiveAsync(ImportOrigin.Share, [refused]);

        var item = (await _fx.Store.GetItemsAsync(result.BatchId)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.ReceiveFailed));
            Assert.That(_fx.Library.Log.Entries.Where(e => e.Message.Contains("could not be deleted")), Is.Empty, "no stack trace for a file that was never written");
        });
    }

    [Test]
    public async Task Receive_ANamelessSource_KeepsAnEmptyNameForTheScreensToTranslate()
    {
        var source = new ImportSource(_fx.Streams.Add("x", _fx.Mp3("Звезда")), string.Empty, null);

        var result = await _fx.Intake.ReceiveAsync(ImportOrigin.Share, [source]);

        var item = (await _fx.Store.GetItemsAsync(result.BatchId)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.DisplayName, Is.Empty);
            Assert.That(item.State, Is.EqualTo(ImportItemState.Staged));
        });
    }

    [Test]
    public async Task Resume_WhileAReceiveOfTheSameProcessIsRunning_DoesNotFailIt()
    {
        // A share that arrives while the start-up recovery runs: its «receiving» rows belong to this process and stay as they are.
        var (batchId, ids) = await _fx.Store.CreateBatchAsync(ImportOrigin.Share, [new NewImportItem("a.mp3", "content://a", null, ImportItemState.Receiving)]);

        var (cutOff, _) = await _fx.Store.RecoverAsync();

        var item = await _fx.Store.GetItemAsync(ids[0]);
        Assert.Multiple(() =>
        {
            Assert.That(cutOff, Is.Empty);
            Assert.That(item!.State, Is.EqualTo(ImportItemState.Receiving));
            Assert.That(batchId, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Resume_AfterAKillDuringTheCopy_FailsTheCutOffFileAndKeepsTheWholeOnes()
    {
        var whole = _fx.Source("a.mp3", _fx.Mp3("Звезда"));
        var cut = _fx.Source("b.mp3", _fx.Mp3("Кукушка"));
        _fx.Library.Storage.HasCollectionAccess = false;
        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [whole]);
        await _fx.Service.WaitIdleAsync();

        // The process died while the second file was being copied: its row says «receiving» and half of it is on the disk.
        var (batchId, ids) = await _fx.Store.CreateBatchAsync(ImportOrigin.Share, [new NewImportItem("b.mp3", cut.Reference, null, ImportItemState.Receiving)]);
        var partial = _fx.Intake.StagingPathOf(batchId, ids[0], "b.mp3");
        await _fx.Store.SetStagingPathAsync(ids[0], partial);
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllBytes(partial + ImportIntake.PartSuffix, new byte[100]);

        _fx.Restart();
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(items[0].State, Is.EqualTo(ImportItemState.WaitingAccess));
            Assert.That(File.Exists(items[0].StagingPath), Is.True);
            Assert.That(items[1].State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(items[1].Reason, Is.EqualTo(ImportReasons.ReceiveFailed));
            Assert.That(File.Exists(partial), Is.False);
            Assert.That(File.Exists(partial + ImportIntake.PartSuffix), Is.False);
        });
    }

    [Test]
    public async Task Resume_WholeFilesAfterAKill_AreImportedOnceTheQueueRuns()
    {
        _fx.Library.Storage.HasCollectionAccess = false;
        await _fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a.mp3", _fx.Mp3("Звезда")), _fx.Source("b.mp3", _fx.Mp3("Кукушка"))]);
        await _fx.Service.WaitIdleAsync();
        Assert.That(_fx.Tracks(), Is.Zero);

        _fx.Restart();
        _fx.Library.Storage.HasCollectionAccess = true;
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(2));
            Assert.That(_fx.StagingFiles(), Is.Empty);
        });
    }

    [Test]
    public async Task Receive_DiskFull_ReportsNoSpaceInsteadOfASecondShare()
    {
        _fx.Data.Files.FreeSpace = 1024;
        var failing = new FailingWriter();
        var intake = new ImportIntake(_fx.Store, _fx.Streams, failing, _fx.Data.Files, _fx.Data.Directories, _fx.Library.Log.For<ImportIntake>());

        var result = await intake.ReceiveAsync(ImportOrigin.Share, [_fx.Source("a.mp3", _fx.Mp3("Звезда"))]);

        var item = (await _fx.Store.GetItemsAsync(result.BatchId)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.NoSpace));
        });
    }

    private sealed class FailingWriter : IStagingWriter
    {
        public long Write(Stream source, string destination, Action<ReadOnlyMemory<byte>> onChunk, CancellationToken cancellationToken)
        {
            throw new IOException("No space left on device");
        }
    }
}
