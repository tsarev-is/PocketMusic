using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;
using static PocketMusic.Core.DataSafety.Reconciliation.FileFact;
using static PocketMusic.Core.DataSafety.Reconciliation.ReconcileAction;
using static PocketMusic.Core.DataSafety.Publishing.PublishState;

namespace PocketMusic.Tests.DataSafety;

public sealed class ReconcileDecisionTests
{
    [TestCase(Copying, Absent, Absent, true, ExpectedResult = Recopy, Description = "18.3: copying, no .part, source there")]
    [TestCase(Copying, Mismatch, Absent, true, ExpectedResult = Recopy, Description = "18.3: copying, incomplete .part")]
    [TestCase(Copied, Match, Absent, true, ExpectedResult = RenamePart, Description = "18.3: copied, whole .part")]
    [TestCase(Copied, Mismatch, Absent, true, ExpectedResult = Recopy, Description = "18.3: copied, damaged .part")]
    [TestCase(Renamed, Absent, Match, true, ExpectedResult = PublishFinal, Description = "18.3: renamed, final file there")]
    [TestCase(Renamed, Absent, Match, false, ExpectedResult = PublishFinal, Description = "renamed, source already gone")]
    [TestCase(Renamed, Match, Match, true, ExpectedResult = PublishFinal, Description = "final file and a leftover .part")]
    [TestCase(Copying, Absent, Absent, false, ExpectedResult = Lost, Description = "18.3: nothing at all")]
    [TestCase(Copied, Absent, Absent, false, ExpectedResult = Lost)]
    [TestCase(Renamed, Absent, Absent, false, ExpectedResult = Lost)]
    [TestCase(Published, Absent, Match, true, ExpectedResult = CleanupOnly, Description = "18.3: published")]
    [TestCase(Published, Absent, Match, false, ExpectedResult = CleanupOnly)]
    [TestCase(Copying, Absent, Absent, true, ExpectedResult = Recopy, Description = "only the source is left")]
    [TestCase(Renamed, Absent, Absent, true, ExpectedResult = Recopy, Description = "only the source is left, any state")]
    [TestCase(Renamed, Absent, Mismatch, true, ExpectedResult = RecopyToNewName, Description = "renamed, but replaced from outside")]
    [TestCase(Renamed, Absent, Mismatch, false, ExpectedResult = Lost, Description = "replaced from outside, no source")]
    [TestCase(Renamed, Match, Absent, true, ExpectedResult = RenamePart, Description = "lost renamed with a whole .part")]
    [TestCase(Renamed, Match, Absent, false, ExpectedResult = RenamePart, Description = "lost renamed with a whole .part, no source")]
    [TestCase(Copied, Match, Mismatch, false, ExpectedResult = RenamePartToNewName, Description = "foreign file at the final path, whole .part")]
    public ReconcileAction Decide_FollowsTheRecoveryTable(PublishState state, FileFact part, FileFact final, bool source)
    {
        return ReconcileDecision.Decide(state, part, final, source);
    }
}

public sealed class ReconcilerTests
{
    private DataSafetyFixture _fx = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await DataSafetyFixture.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
    }

    [TestCase(CrashSteps.Copying)]
    [TestCase(CrashSteps.Copied)]
    [TestCase(CrashSteps.Renamed)]
    [TestCase(CrashSteps.Published)]
    public async Task KilledAtAnyStep_AfterRestartExactlyOnePlayableTrack(string step)
    {
        var source = _fx.Stage("Один трек");
        _fx.Restart(new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        var tracks = await _fx.Library.Queries.GetVisibleTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(1));
            Assert.That(File.Exists(tracks[0].PlayablePath), Is.True);
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(1));
            Assert.That(_fx.LibraryFiles(), Has.Count.EqualTo(1));
            Assert.That(_fx.LibraryFiles().Any(f => Path.GetFileName(f).StartsWith('.')), Is.False, "no .part is left");
            Assert.That(Directory.Exists(_fx.Directories.StagingDirectory) && Directory.EnumerateFileSystemEntries(_fx.Directories.StagingDirectory).Any(), Is.False, "no staging is left");
            Assert.That(_fx.JobCount("published"), Is.EqualTo(1));
            Assert.That(_fx.Reconciler.IsComplete, Is.True);
        });
    }

    [Test]
    public async Task ThePartThatIsTheOnlyCopyAndCannotBeReadNow_WaitsForTheNextStart()
    {
        var source = _fx.Stage("Единственный");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Copied));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        File.Delete(source);
        var part = _fx.Library.Lib("Кино", "Singles", ".Единственный.mp3.pocketmusic.part");

        _fx.Restart();
        _fx.Files.HashHook = path => { if (path == part) throw new IOException("the storage is busy"); };
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(File.Exists(part), Is.True, "a failed read says nothing about the bytes");
        Assert.That(_fx.JobCount("failed"), Is.Zero);

        _fx.Files.HashHook = null;
        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(_fx.LibraryFiles(), Is.EqualTo(new[] { _fx.Library.Lib("Кино", "Singles", "Единственный.mp3") }));
        Assert.That(_fx.TrackCount(), Is.EqualTo(1));
    }

    [Test]
    public async Task ThePartThatCannotBeReadNow_IsKeptWhileTheSourceIsAnotherFile()
    {
        var source = await KilledAsync("Подменён", CrashSteps.Copied);
        AudioFiles.Tagged(source, "Другой", "Кто-то");
        var part = Single(".Подменён.mp3.pocketmusic.part");

        _fx.Restart();
        _fx.Files.HashHook = path => { if (path == part) throw new IOException("the storage is busy"); };
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(File.Exists(part), Is.True);
        Assert.That(_fx.JobCount("copied"), Is.EqualTo(1));

        await NextStartPublishesAsync("Подменён.mp3");
    }

    [Test]
    public async Task AWholeFinalFile_IsPublishedWhateverIsLeftOfThePart()
    {
        File.Delete(await KilledAsync("Готов", CrashSteps.Renamed));
        var part = Single(".Готов.mp3.pocketmusic.part");
        File.WriteAllText(part, "left over");

        _fx.Restart();
        _fx.Files.HashHook = path => { if (path == part) throw new IOException("the storage is busy"); };
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(_fx.TrackCount(), Is.EqualTo(1));
        Assert.That(_fx.LibraryFiles(), Is.EqualTo(new[] { Single("Готов.mp3") }));
    }

    [TestCase(false)]
    [TestCase(true, Description = "somebody's file has taken the name meanwhile")]
    public async Task ThePartThatCannotBeRenamedNow_StaysWithItsJobWhenThereIsNoSource(bool occupied)
    {
        File.Delete(await KilledAsync("Без исходника", CrashSteps.Copied));
        if (occupied) AudioFiles.Copy("plain.flac", Single("Без исходника.mp3"));

        _fx.Restart();
        _fx.Files.BeforeMove = (_, _) => throw new IOException("the storage is busy");
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(File.Exists(Single(".Без исходника.mp3.pocketmusic.part")), Is.True);
        Assert.That(_fx.JobCount("copied"), Is.EqualTo(1));

        await NextStartPublishesAsync(occupied ? "Без исходника (2).mp3" : "Без исходника.mp3");
    }

    [Test]
    public async Task APublicationWhoseSourceVanishedBeforeTheRename_IsFinishedByTheNextStart()
    {
        var source = _fx.Stage("Исчез");
        _fx.Files.BeforeMove = (_, _) =>
        {
            File.Delete(source);
            throw new IOException("the storage is busy");
        };

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Failed));
        Assert.That(File.Exists(Single(".Исчез.mp3.pocketmusic.part")), Is.True);
        await NextStartPublishesAsync("Исчез.mp3");
    }

    [Test]
    public async Task ACopyThatCannotBeReadBack_StaysWhileTheSourceCannotBeReadEither()
    {
        var source = _fx.Stage("Обе");
        var part = Single(".Обе.mp3.pocketmusic.part");
        var silent = false;
        _fx.Files.HashHook = path =>
        {
            silent |= path == part;
            if (silent) throw new IOException("the storage is busy");
        };

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.That((result.Outcome, result.ErrorCode), Is.EqualTo((PublishOutcome.Failed, PublishCodes.IoError)));
        Assert.That(File.Exists(part), Is.True);
        File.Delete(source);
        await NextStartPublishesAsync("Обе.mp3");
    }

    [Test]
    public async Task ANameAJobIsMovingTo_IsNotGivenToAnotherJob()
    {
        var (first, second) = (_fx.Stage("Одно"), _fx.Stage("Одно", album: "Одно"));
        AudioFiles.Tagged(second, "Одно", "Кино", comment: "other bytes");
        _fx.Files.BeforeMove = (_, to) =>
        {
            if (to == Single("Одно.mp3")) AudioFiles.Copy("plain.flac", to);
            if (to != Single("Одно (2).mp3")) return;

            // The other job has taken its name and is killed in its copy, before this one is moved.
            _fx.Files.BeforeMove = null;
            _fx.Files.CrashMidCopy = true;
            Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(second)));
            _fx.Files.CrashMidCopy = false;
        };

        var result = await _fx.Publisher.PublishAsync(_fx.Share(first));

        Assert.That((result.Outcome, result.TargetPath), Is.EqualTo((PublishOutcome.Published, Single("Одно (2).mp3"))));
        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(_fx.Library.Count($"SELECT COUNT(*) FROM file WHERE path = '{Single("Одно (3).mp3")}'"), Is.EqualTo(1));
    }

    [Test]
    public async Task AWholeFinalFile_IsPublishedWhenItsSourceCannotBeLookedAt()
    {
        var source = await KilledAsync("Закрыт", CrashSteps.Renamed);

        _fx.Restart();
        _fx.Files.BeforeFileExists = path => { if (path == source) throw new UnauthorizedAccessException("no answer"); };
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(_fx.TrackCount(), Is.EqualTo(1));
    }

    [Test]
    public async Task AMovedFileWhoseSourceCannotBeLookedAt_IsPublishedAndTheSourceGoesAtTheNextStart()
    {
        var source = _fx.External("Переезд");
        _fx.Files.AfterMove = (_, _) => _fx.Files.BeforeGetStamp = path => { if (path == source) throw new UnauthorizedAccessException("no answer"); };

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));

        Assert.That((result.Outcome, result.Warning), Is.EqualTo((PublishOutcome.Published, PublishCodes.SourceNotRemoved)));
        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(File.Exists(source), Is.False);
    }

    private string Single(string name) => _fx.Library.Lib("Кино", "Singles", name);

    private async Task<string> KilledAsync(string title, string step)
    {
        var source = _fx.Stage(title);
        _fx.Restart(new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        await Task.CompletedTask;
        return source;
    }

    private async Task NextStartPublishesAsync(string name)
    {
        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.Library.Count($"SELECT COUNT(*) FROM file WHERE path = '{Single(name)}'"), Is.EqualTo(1));
            Assert.That(_fx.LibraryFiles().Any(f => Path.GetFileName(f).StartsWith('.')), Is.False);
        });
    }

    [Test]
    public async Task KilledInTheMiddleOfTheCopy_PartialPartIsDeletedAndTheFileIsCopiedAgain()
    {
        var source = _fx.Stage("Половина");
        _fx.Files.CrashMidCopy = true;
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        Assert.That(File.Exists(_fx.Library.Lib("Кино", "Singles", ".Половина.mp3.pocketmusic.part")), Is.True);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.LibraryFiles(), Is.EqualTo(new[] { _fx.Library.Lib("Кино", "Singles", "Половина.mp3") }));
        });
    }

    [TestCase(CrashSteps.Copying)]
    [TestCase(CrashSteps.Copied)]
    public async Task KilledAndNothingLeft_FailsAsLostWithoutADuplicate(string step)
    {
        var source = _fx.Stage("Потерян");
        _fx.Restart(new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        File.Delete(source);
        File.Delete(_fx.Library.Lib("Кино", "Singles", ".Потерян.mp3.pocketmusic.part"));

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(_fx.JobCount("failed"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job WHERE error_code = 'lost'"), Is.EqualTo(1));
            Assert.That(_fx.TrackCount(), Is.Zero);
            Assert.That(_fx.LibraryFiles(), Is.Empty);
            Assert.That(_fx.Journal.IsReserved(_fx.Library.Lib("Кино", "Singles", "Потерян.mp3")), Is.False);
        });
    }

    [Test]
    public async Task RenamedButReplacedFromOutside_TheFoundFileIsLeftAndThePublicationRepeatsUnderANewName()
    {
        var source = _fx.Stage("Подмена");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        var target = _fx.Library.Lib("Кино", "Singles", "Подмена.mp3");
        File.Copy(AudioFiles.Fixture("plain.flac"), target, overwrite: true);
        var foreign = File.ReadAllBytes(target);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(foreign), "the foreign file is not touched");
            Assert.That(File.Exists(_fx.Library.Lib("Кино", "Singles", "Подмена (2).mp3")), Is.True);
            Assert.That(_fx.TrackCount(), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task RenamedButReplacedAndNoSource_FailsAsLost()
    {
        var source = _fx.Stage("Подмена без исходника");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        File.Copy(AudioFiles.Fixture("plain.flac"), _fx.Library.Lib("Кино", "Singles", "Подмена без исходника.mp3"), overwrite: true);
        File.Delete(source);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job WHERE error_code = 'lost'"), Is.EqualTo(1));
    }

    [Test]
    public async Task Abandoned_PartOfTheApp_IsDeleted_ForeignFilesAndOtherAppsPartsAreNot()
    {
        var abandoned = _fx.Library.Lib("Кино", ".Забытый.mp3.pocketmusic.part");
        var otherApp = _fx.Library.Lib("Видео", ".clip.mkv.part");
        var plainPart = _fx.Library.Lib("Видео", ".notes.part");
        var otherAudioPart = _fx.Library.Lib("Видео", ".song.mp3.part");
        var unusualExtension = _fx.Library.Lib("Кино", ".Редкий.wv.pocketmusic.part");
        var foreign = _fx.Library.Lib("Чужой", "song.mp3");
        foreach (var path in new[] { abandoned, otherApp, plainPart, otherAudioPart, unusualExtension })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }

        AudioFiles.Copy("plain.mp3", foreign);

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(abandoned), Is.False);
            Assert.That(File.Exists(otherApp), Is.True);
            Assert.That(File.Exists(plainPart), Is.True);
            Assert.That(File.Exists(otherAudioPart), Is.True, "another program's .mp3.part is not ours");
            Assert.That(File.Exists(unusualExtension), Is.False, "an own part of any extension is");
            Assert.That(File.Exists(foreign), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file"), Is.Zero, "a foreign file is the scanner's, not the reconciliation's");
        });
    }

    [Test]
    public async Task Abandoned_PartInTheFolderOfPreviousCopies_IsDeletedAndTheCopiesStay()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_fx.Library.CollectionRoot, ".trash", "file-swap", "7")).FullName;
        var part = Path.Combine(folder, ".song.flac.pocketmusic.part");
        var copy = Path.Combine(folder, "song.flac");
        File.WriteAllText(part, "half");
        File.WriteAllText(copy, "whole");

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That((File.Exists(part), File.Exists(copy)), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task ForeignFile_ThenAScan_BecomesATrack()
    {
        var foreign = _fx.Library.Lib("Чужой", "song.mp3");
        AudioFiles.Copy("plain.mp3", foreign);
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        var scanner = new LibraryScanner(
            _fx.Library.Writer, _fx.Library.Tags, _fx.Library.Storage, _fx.Journal, _fx.Reconciler, _fx.Library.AppState, _fx.Library.Events,
            _fx.Library.Progress, _fx.Library.Thumbnails, _fx.Library.Time, _fx.Library.Log.For<LibraryScanner>(), new Core.Platform.LocalFileSystem());
        await scanner.ScanAsync(ScanScope.Full);

        Assert.That(_fx.TrackCount(), Is.EqualTo(1));
        scanner.Dispose();
    }

    [Test]
    public async Task Scanner_LeavesAReservedPathAndItsPartAlone()
    {
        var source = _fx.Stage("Резерв");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Renamed));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        _fx.Restart();
        await _fx.Journal.LoadReservationsAsync();
        // The reconciliation of this process has not run yet: the renamed file is reserved by its journal row.
        var scanner = new LibraryScanner(
            _fx.Library.Writer, _fx.Library.Tags, _fx.Library.Storage, _fx.Journal, new FakeReconciliation(), _fx.Library.AppState, _fx.Library.Events,
            _fx.Library.Progress, _fx.Library.Thumbnails, _fx.Library.Time, _fx.Library.Log.For<LibraryScanner>(), new Core.Platform.LocalFileSystem());

        await scanner.ScanAsync(ScanScope.Full);

        Assert.That(_fx.TrackCount(), Is.Zero, "only the publication creates the track");
        scanner.Dispose();
    }

    [Test]
    public async Task UnavailablePartSweepStillReleasesThePublicationQueue()
    {
        _fx.Files.ListingUnavailable = true;
        await _fx.Reconciler.ReconcileAsync(default);
        Assert.That(_fx.Reconciler.IsComplete, Is.True);
        Assert.That((await _fx.Publisher.PublishAsync(_fx.Share(_fx.Stage("After recovery")))).IsSuccess, Is.True);
    }

    [Test]
    public async Task NewPublicationQueuedDuringTheReconciliation_StartsAfterIt()
    {
        using var queue = new PublishQueue(_fx.Publisher, _fx.Reconciler, _fx.Library.Log.For<PublishQueue>());
        var source = _fx.Stage("После сверки");

        var pending = queue.PublishAsync(_fx.Share(source));
        await Task.Delay(200);
        Assert.That(pending.IsCompleted, Is.False, "the reconciliation has not run");

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
    }

    [Test]
    public async Task Queue_Paused_DoesNotStartPublicationsUntilResumed()
    {
        using var queue = new PublishQueue(_fx.Publisher, _fx.Reconciler, _fx.Library.Log.For<PublishQueue>());
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        await queue.PauseAsync();

        var pending = queue.PublishAsync(_fx.Share(_fx.Stage("На паузе")));
        await Task.Delay(200);
        Assert.That(pending.IsCompleted, Is.False);

        queue.Resume();
        Assert.That((await pending.WaitAsync(TimeSpan.FromSeconds(20))).Outcome, Is.EqualTo(PublishOutcome.Published));
    }

    [Test]
    public async Task WithoutAccess_TheJournalIsLeftAlone()
    {
        var source = _fx.Stage("Без доступа");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Copied));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        _fx.Restart();
        _fx.Library.Storage.HasCollectionAccess = false;

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Reconciler.IsComplete, Is.False);
            Assert.That(_fx.JobCount("copied"), Is.EqualTo(1));
        });

        _fx.Library.Storage.HasCollectionAccess = true;
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);
        Assert.That(_fx.TrackCount(), Is.EqualTo(1));
    }

    [Test]
    public async Task PublishedButMediaIndexNotTold_ReconciliationTellsIt()
    {
        var source = _fx.Stage("Медиаиндекс");
        _fx.Restart(new ThrowingCrashPoint(CrashSteps.Published));
        Assert.ThrowsAsync<SimulatedCrash>(() => _fx.Publisher.PublishAsync(_fx.Share(source)));
        Assert.That(_fx.Library.MediaIndex.Paths, Is.Empty);

        _fx.Restart();
        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.That(_fx.Library.MediaIndex.Paths, Is.EqualTo(new[] { _fx.Library.Lib("Кино", "Singles", "Медиаиндекс.mp3") }));
    }
}
