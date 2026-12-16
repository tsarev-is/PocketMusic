using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// Which tracks are heard, when, and what a stopped, broken or repeated attempt leaves behind.
/// </summary>
public sealed class SoundWorkTests
{
    private SoundRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await SoundRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private Task<TimeSpan> Run(CancellationToken token = default, CancellationToken? file = null) => _rig.Sound.RunAsync(token, file);

    private Task<(long Done, long Total)> Progress() => _rig.Store.ProgressAsync(_rig.Spec.Id);

    [Test]
    public async Task ACollectionIsHeardInPortionsWithProgress()
    {
        for (var i = 1; i <= 30; i++) await _rig.AddAsync(i, analyzed: true);
        Assert.That(await Progress(), Is.EqualTo((0L, 30L)));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Zero);

        await _rig.Queue.RunAsync(AnalysisJobQueue.Sound, Task.CompletedTask, Task.CompletedTask, default, default);

        Assert.That(await Progress(), Is.EqualTo((25L, 30L)), "one portion");
        Assert.That(_rig.Opened, Is.EqualTo(1), "the models are loaded once for a portion");
        Assert.That(_rig.Closed, Is.EqualTo(1));
        await Run();
        Assert.That(await Progress(), Is.EqualTo((30L, 30L)));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null, "nothing waits");
        Assert.That(_rig.Decoded, Has.Count.EqualTo(30));
        Assert.That(_rig.Decoded.Select(d => d.Measurements), Is.All.EqualTo(SoundMeasurements.None), "the loudness is not measured again");
        Assert.That(_rig.Announced, Is.Unique.And.Count.EqualTo(30));
    }

    [Test]
    public async Task AMeasuredTrackIsHeardOnlyInTheWindowsOfTheModel()
    {
        await _rig.AddAsync(1, analyzed: true);

        await Run();

        Assert.That(_rig.Decoded, Is.EqualTo(new[] { ("1.mp3", SoundMeasurements.None) }));
        var windows = _rig.Windows.Single()!;
        Assert.That(windows.DurationMs, Is.EqualTo(AnalysisWorkTests.Measure().DurationMs), "the length the analysis has decoded");
        Assert.That(windows.Intervals, Has.Count.EqualTo(2));
        Assert.That(windows.Intervals.Sum(i => i.EndMs - i.StartMs), Is.LessThan(3000));
        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Done));
    }

    [Test]
    public async Task EveryPartOfTheDescriptionIsKept()
    {
        var item = await _rig.AddAsync(7, analyzed: true);

        await Run();

        var sound = await _rig.Store.ReadAsync(item.TrackId!.Value, _rig.Spec.Id);
        Assert.That(sound.State, Is.EqualTo(SoundState.Done));
        Assert.That((sound.Bpm, sound.Voice, sound.Arousal, sound.Moods), Is.EqualTo((124.0, 0.9, 6.5, new SoundMoods(0.1, 0.2, 0.3, 0.4, 0.15))));
        Assert.That(sound.Styles, Is.EqualTo(new SoundStyle[] { new("Electronic---Synth-pop", 0.6), new("Electronic---Electro", 0.3) }));
        Assert.That((_rig.Value<double>(7, "dance"), _rig.Value<double>(7, "valence"), _rig.Value<double>(7, "emb_spread")), Is.EqualTo((0.8, 5.0, 0.5)));
        var vectors = await _rig.Store.ReadVectorsAsync(_rig.Spec.Id);
        Assert.That(vectors.Model, Is.EqualTo("test-1"));
        Assert.That(vectors.Vectors.Values.Single(), Is.EqualTo(new[] { 7f, 1, 0, 0 }));
    }

    [Test]
    public async Task ANewTrackIsHeardInThePassOfItsAnalysisWithoutTheCharger()
    {
        _rig.Device.Charging = false;
        await _rig.AddAsync(1, imported: true);
        await _rig.AddAsync(2);

        await _rig.Work.RunAsync(priority: true, default);

        Assert.That(_rig.Decoded, Is.EqualTo(new[] { ("1.mp3", SoundMeasurements.Full) }), "one decode for both");
        Assert.That(_rig.Windows, Is.EqualTo(new SoundWindows?[] { null }), "the loudness needs the whole file");
        Assert.That(_rig.Plain.Calls, Is.Empty);
        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Done));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM file_analysis WHERE state='done' AND loudness_lufs IS NOT NULL"), Is.EqualTo(1));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM track_transition WHERE key=9 AND mode='minor' AND audible_start_ms=2000"), Is.EqualTo(1));
        Assert.That(_rig.State(2), Is.Null, "the collection waits for the charger");
        Assert.That(await Run(), Is.EqualTo(TimeSpan.Zero));
        Assert.That(_rig.Decoded, Has.Count.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TransitionUpgradeAndMissingEmbeddingShareOneDecode(bool soundFirst)
    {
        var item = await _rig.AddAsync(1, analyzed: true);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET transition_pending=1,analyzer_version=1,loudness_lufs=-11,fingerprint='before'
            """));
        Task<TimeSpan> RunJob(int job) => _rig.Queue.RunAsync(job, Task.CompletedTask, Task.CompletedTask, default, default);
        await RunJob(soundFirst ? AnalysisJobQueue.Sound : AnalysisJobQueue.Collection);
        await RunJob(soundFirst ? AnalysisJobQueue.Collection : AnalysisJobQueue.Sound);

        Assert.That(_rig.Decoded, Is.EqualTo(new[] { ("1.mp3", SoundMeasurements.Transitions) }));
        Assert.That(_rig.Plain.Calls, Is.Empty);
        Assert.That(_rig.Plain.TransitionCalls, Is.Empty);
        var sound = await _rig.Store.ReadAsync(item.TrackId!.Value, _rig.Spec.Id);
        Assert.That(sound.Bpm, Is.EqualTo(124));
        Assert.That(sound.Transition, Is.EqualTo(new TransitionAnalysis(9, true, 0.9, 2000, 220000, 200000)));
        Assert.That(_rig.Library.Count("""
            SELECT count(*) FROM file_analysis WHERE state='done' AND transition_pending=0 AND loudness_lufs=-11 AND fingerprint='before'
            """), Is.EqualTo(1));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Collection), Is.Null);
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task WithoutAModelTheAnalysisWorksAsBefore()
    {
        await _rig.Installer.DeleteAsync();
        await _rig.AddAsync(1, imported: true);

        await _rig.Work.RunAsync(priority: true, default);

        Assert.That(_rig.Plain.Calls, Has.Count.EqualTo(1));
        Assert.That(_rig.Decoded, Is.Empty);
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM track_vec"), Is.Zero);
    }

    [Test]
    public async Task TheConditionsAreThoseOfTheAnalysisOfTheCollection()
    {
        for (var i = 1; i <= 3; i++) await _rig.AddAsync(i, analyzed: true);

        _rig.Device.Charging = false;
        Assert.That(await Run(), Is.EqualTo(AnalysisWork.CalmRetry));
        Assert.That(_rig.Decoded, Is.Empty);
        _rig.Device.Power.Phone.BatteryLevel = 80;
        _rig.Device.Hot = true;
        Assert.That(await Run(), Is.EqualTo(AnalysisWork.ThermalRetry));
        Assert.That(_rig.Decoded, Is.Empty);
        _rig.Device.Hot = false;
        _rig.Device.CanRead = false;
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null, "the collection is away");

        _rig.Device.CanRead = true;
        _rig.BeforeDecode = path => _rig.Device.Hot = path.EndsWith("2.mp3", StringComparison.Ordinal);
        Assert.That(await Run(), Is.EqualTo(AnalysisWork.ThermalRetry), "heat stops the portion between two tracks");
        Assert.That(_rig.Decoded.Select(d => d.File), Is.EqualTo(new[] { "1.mp3", "2.mp3" }));
        Assert.That(_rig.State(2), Is.EqualTo(SoundState.Done), "the track that ran was finished");
    }

    [Test]
    public async Task OnASlowPhoneTheWorkWaitsForAPause()
    {
        for (var i = 1; i <= 40; i++) await _rig.AddAsync(i, analyzed: true);
        _rig.BeforeDecode = _ => _rig.Library.Time.Advance(TimeSpan.FromSeconds(5));
        await Run();
        Assert.That(_rig.Decoded, Has.Count.EqualTo(25));

        _rig.Device.Playing = true;

        Assert.That(_rig.Work.WaitingForPause, Is.True, "the time of the models counts");
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
        await Run();
        Assert.That(_rig.Decoded, Has.Count.EqualTo(25));
        _rig.Device.Playing = false;
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Zero);
    }

    [Test]
    public async Task AnUnloadedProcessGoesOnFromTheFirstTrackThatWasNotHeard()
    {
        for (var i = 1; i <= 4; i++) await _rig.AddAsync(i, analyzed: true);
        using var killed = new CancellationTokenSource();
        _rig.BeforeDecode = path => { if (path.EndsWith("3.mp3", StringComparison.Ordinal)) killed.Cancel(); };
        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => Run(killed.Token, killed.Token));

        _rig.Restart();
        _rig.BeforeDecode = null;
        _rig.Decoded.Clear();
        await Run();

        Assert.That(_rig.Decoded.Select(d => d.File), Is.EqualTo(new[] { "3.mp3", "4.mp3" }));
        Assert.That(await Progress(), Is.EqualTo((4L, 4L)));
    }

    [Test]
    public async Task ATrackThatKeepsEndingTheProcessIsLeftAlone()
    {
        await _rig.AddAsync(1, analyzed: true);
        await _rig.AddAsync(2, analyzed: true);
        // Three processes died after they noted the attempt.
        var job = (await _rig.Store.PendingAsync(_rig.Spec.Id, 1)).Single();
        for (var i = 0; i < 3; i++) await _rig.Store.BeginAsync(_rig.Spec.Id, job);

        await Run();

        Assert.That(_rig.Decoded.Select(d => d.File), Is.EqualTo(new[] { "2.mp3" }));
        Assert.That((_rig.State(1), _rig.Value<string>(1, "error_code")), Is.EqualTo((SoundState.Failed, "interrupted_repeatedly")));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task AVeryShortTrackIsMarkedAndNotQueuedAgain()
    {
        var item = await _rig.AddAsync(1, analyzed: true);
        _rig.Answer = (_, _) => null;

        await Run();

        Assert.That((await _rig.Store.ReadAsync(item.TrackId!.Value, _rig.Spec.Id)).State, Is.EqualTo(SoundState.TooShort));
        Assert.That(await Progress(), Is.EqualTo((1L, 1L)));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task AFileThatCannotBeReadIsSkippedWithTheMarkOfTheAnalysisAndTheOthersAreHeard()
    {
        var broken = await _rig.AddAsync(1);
        await _rig.Analysis.CompleteAsync(broken.FileId, 0, null, AnalysisState.Failed, default, "invalid_stream");
        for (var i = 2; i <= 5; i++) await _rig.AddAsync(i, analyzed: true);
        _rig.BeforeDecode = path =>
        {
            throw Path.GetFileName(path) switch
            {
                "2.mp3" => new InvalidDataException(),
                "3.mp3" => new NotSupportedException(),
                "4.mp3" => new InvalidDataException("held", new DecodeInterruptedException(path)),
                _ => new TimeoutException(),
            };
        };

        Assert.That(await Run(), Is.EqualTo(TimeSpan.Zero));

        Assert.That(_rig.State(1), Is.Null, "the audio analysis has marked it");
        Assert.That((_rig.State(2), _rig.State(3), _rig.State(4)), Is.EqualTo((SoundState.Failed, SoundState.Unsupported, SoundState.Failed)));
        Assert.That(_rig.Value<string>(4, "error_code"), Is.EqualTo(AnalysisState.AppExited));
        Assert.That(_rig.State(5), Is.EqualTo(SoundState.Pending));
        Assert.That(await Progress(), Is.EqualTo((4L, 5L)));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.EqualTo(_rig.Library.Time.GetUtcNow().AddMinutes(1).ToUnixTimeMilliseconds()), "a failure of the moment waits");

        _rig.BeforeDecode = null;
        await Run();
        Assert.That(_rig.State(5), Is.EqualTo(SoundState.Pending), "not before its time");
        _rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await Run();
        Assert.That(_rig.State(5), Is.EqualTo(SoundState.Done));
    }

    [Test]
    public async Task FiveFailuresOfTheModelCloseATrack()
    {
        await _rig.AddAsync(1, analyzed: true);
        _rig.Answer = (path, _) => SoundRig.Describe(path) with { Vector = [float.NaN, 0, 0, 0] };
        for (var i = 0; i < 5; i++)
        {
            Assert.That(_rig.State(1), Is.Not.EqualTo(SoundState.Failed));
            await Run();
            _rig.Library.Time.Advance(TimeSpan.FromHours(1));
        }

        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Failed));
    }

    [Test]
    public async Task ACrashOfTheModelCostsOnlyTheDescription()
    {
        await _rig.AddAsync(1, imported: true);
        _rig.Answer = (_, _) => throw new InvalidOperationException("runtime");

        await _rig.Work.RunAsync(priority: true, default);

        Assert.That(_rig.Library.Count("SELECT count(*) FROM file_analysis WHERE state='done' AND fingerprint IS NOT NULL"), Is.EqualTo(1));
        Assert.That((_rig.State(1), _rig.Value<long>(1, "failures")), Is.EqualTo((SoundState.Pending, 1L)));
    }

    [Test]
    public async Task AModelThatCannotBeLoadedWaitsAnHourAndOneChangedOnTheDiskIsNotUsed()
    {
        await _rig.AddAsync(1, analyzed: true);
        _rig.CannotOpen = true;
        Assert.That(await Run(), Is.EqualTo(SoundWork.ModelRetry));
        Assert.That(_rig.Decoded, Is.Empty);

        _rig.CannotOpen = false;
        await File.AppendAllTextAsync(_rig.Server.PathOf(0), "x");
        Assert.That(await Run(), Is.EqualTo(TimeSpan.Zero));

        Assert.That(_rig.Installer.State, Is.EqualTo(SoundModelState.Damaged));
        Assert.That(_rig.Opened, Is.Zero);
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task DeletingTheModelStopsTheWorkAndKeepsWhatIsKnown()
    {
        var first = await _rig.AddAsync(1, analyzed: true);
        await _rig.AddAsync(2, analyzed: true);
        Task? deleted = null;
        _rig.Answer = (path, token) =>
        {
            if (!path.EndsWith("2.mp3", StringComparison.Ordinal)) return SoundRig.Describe(path);
            deleted = _rig.Installer.DeleteAsync();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            token.ThrowIfCancellationRequested();
            return null;
        };

        await Run();
        await deleted!;

        Assert.That(_rig.Installer.State, Is.EqualTo(SoundModelState.Missing));
        Assert.That((await _rig.Store.ReadAsync(first.TrackId!.Value, _rig.Spec.Id)).State, Is.EqualTo(SoundState.Done));
        Assert.That((await _rig.Store.ReadVectorsAsync(_rig.Spec.Id)).Vectors, Has.Count.EqualTo(1), "the lists by sound keep their vectors");
        Assert.That(_rig.State(2), Is.EqualTo(SoundState.Pending));
        Assert.That(await _rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task DeletingTheModelEndsTheDecodeThatRuns()
    {
        for (var i = 1; i <= 2; i++) await _rig.AddAsync(i, analyzed: true);
        Task? deleted = null;
        _rig.WhileDecoding = token =>
        {
            deleted = _rig.Installer.DeleteAsync();
            Assert.That(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)), Is.True, "the decode is told");
            token.ThrowIfCancellationRequested();
        };

        Assert.That(await Run(), Is.EqualTo(TimeSpan.Zero));
        await deleted!;

        Assert.That(_rig.Decoded, Has.Count.EqualTo(1));
        Assert.That((_rig.State(1), _rig.Value<long>(1, "attempts"), _rig.Value<long>(1, "failures")), Is.EqualTo((SoundState.Pending, 0L, 0L)), "it waits for the next model");
        Assert.That(_rig.Library.Count("SELECT count(*) FROM track_vec WHERE emb_f16 IS NOT NULL"), Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeletingTheModelDuringItsLastCallWaitsForItAndNothingIsWritten(bool withTheAnalysis)
    {
        await _rig.AddAsync(1, imported: withTheAnalysis, analyzed: !withTheAnalysis);
        Task? deleted = null;
        _rig.Answer = (path, token) =>
        {
            deleted = _rig.Installer.DeleteAsync();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            Assert.That(deleted.IsCompleted, Is.False, "a model still runs");
            Assert.That(Directory.Exists(_rig.Server.Root), Is.True);
            // The last call of the runtime ends with an answer, whatever the token says.
            return SoundRig.Describe(path);
        };

        if (withTheAnalysis) await _rig.Work.RunAsync(priority: true, default);
        else await Run();
        await deleted!;

        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Pending));
        Assert.That(_rig.Value<byte[]>(1, "emb_f16"), Is.Null);
        Assert.That(Directory.Exists(_rig.Server.Root), Is.False);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM file_analysis WHERE state='done'"), Is.EqualTo(1), "the measurements are kept");
    }

    [Test]
    public async Task DeletingTheModelDuringTheDecodeOfANewTrackCostsOnlyTheDescription()
    {
        await _rig.AddAsync(1, imported: true);
        _rig.WhileDecoding = _ => _rig.Installer.DeleteAsync().GetAwaiter().GetResult();

        await _rig.Work.RunAsync(priority: true, default);

        Assert.That(_rig.Library.Count("SELECT count(*) FROM file_analysis WHERE state='done' AND loudness_lufs IS NOT NULL"), Is.EqualTo(1));
        Assert.That(_rig.Value<byte[]>(1, "emb_f16"), Is.Null);
    }

    [Test]
    public async Task AProcessTheSystemEndedForItsMemoryGoesOnFromTheSameTrack()
    {
        for (var i = 1; i <= 2; i++) await _rig.AddAsync(i, analyzed: true);
        // The process ends without a word: the attempt is noted, the mark of the decode stays on the disk.
        var job = (await _rig.Store.PendingAsync(_rig.Spec.Id, 1)).Single();
        await _rig.Store.BeginAsync(_rig.Spec.Id, job);
        var marks = Path.Combine(_rig.Library.Root, "marks");
        DecodeGuard Start(int reason) => new(marks, NullLogger<DecodeGuard>.Instance, _ => null,
            pid => new ProcessExit(_rig.Library.Time.GetUtcNow(), pid, reason, 0, null, 0, 0, 400));
        Start(0).Enter("sound", job.Path);

        var guard = Start(ProcessExit.LowMemory);
        _rig.Restart();
        _rig.BeforeDecode = path => guard.ThrowIfHeld(path);
        await Run();

        Assert.That(_rig.Decoded.Select(d => d.File), Is.EqualTo(new[] { "1.mp3", "2.mp3" }), "from the first track that was not heard");
        Assert.That((_rig.State(1), _rig.State(2)), Is.EqualTo((SoundState.Done, SoundState.Done)));
    }

    [Test]
    public async Task AnotherContentOfAFileIsHeardAgainAndTheOldDescriptionServesUntilThen()
    {
        var item = await _rig.AddAsync(1, analyzed: true);
        await Run();

        await _rig.Analysis.CheckAgainAsync(item.FileId);
        Assert.That((await _rig.Store.ReadAsync(item.TrackId!.Value, _rig.Spec.Id)).Bpm, Is.EqualTo(124));
        Assert.That(await Progress(), Is.EqualTo((0L, 1L)));
        _rig.Answer = (path, _) => SoundRig.Describe(path, bpm: 90);
        await _rig.Work.RunAsync(priority: true, default);

        Assert.That((await _rig.Store.ReadAsync(item.TrackId!.Value, _rig.Spec.Id)).Bpm, Is.EqualTo(90));
        Assert.That(_rig.Decoded[^1], Is.EqualTo(("1.mp3", SoundMeasurements.Full)));
    }

    [Test]
    public async Task AResultForAContentThatChangedMeanwhileIsDropped()
    {
        var item = await _rig.AddAsync(1, analyzed: true);
        _rig.Answer = (path, _) =>
        {
            _rig.Analysis.CheckAgainAsync(item.FileId).GetAwaiter().GetResult();
            return SoundRig.Describe(path);
        };

        await Run();

        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Pending));
        Assert.That(_rig.Value<byte[]>(1, "emb_f16"), Is.Null);
    }
}
