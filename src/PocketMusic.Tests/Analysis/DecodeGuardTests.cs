using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis;

/// <summary>
/// The crash-loop protection: a file whose decode was running when the process died is not decoded again by itself.
/// </summary>
public sealed class DecodeGuardTests
{
    private TempLibrary _library = null!;
    private string _marks = null!;
    private readonly AnalysisWorkTests.Device _device = new() { CanRead = true, Charging = true };
    private readonly AnalysisWorkTests.Decoder _decoder = new();

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _marks = Path.Combine(_library.Root, "decode-guard");
        _decoder.Calls.Clear();
        _decoder.Measure = _ => AnalysisWorkTests.Measure();
        _device.CanRead = _device.Charging = true;
    }

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    private static DecodeGuard Guard(string directory) => new(directory, NullLogger<DecodeGuard>.Instance);

    private (AnalysisWork Work, AnalysisStore Store) Process(DecodeGuard guard)
    {
        var store = new AnalysisStore(_library.Writer, _library.Time, _library.Events, guard);
        var work = new AnalysisWork(store, new MarkingDecoder(guard, _decoder), _device, _device.Power.Calm,
            _library.Time, NullLogger<AnalysisWork>.Instance);
        return (work, store);
    }

    /// <summary>
    /// Marks each file the way the Android decoder does: one mark per opened file, a held file refused before it opens.
    /// </summary>
    private sealed class MarkingDecoder(DecodeGuard guard, IAudioAnalyzer inner) : IAudioAnalyzer, ICopyAudioAnalyzer
    {
        public AudioMeasurements Analyze(string path, CancellationToken token)
        {
            using var mark = guard.Enter("analysis", path);
            return inner.Analyze(path, token);
        }

        public ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint,
            CancellationToken token)
        {
            guard.ThrowIfHeld(current, candidate);
            using (guard.Enter("copy", current)) inner.Analyze(current, token);
            using (guard.Enter("copy", candidate)) inner.Analyze(candidate, token);
            throw new NotSupportedException("Only the marks matter here.");
        }
    }

    private async Task<IndexOutcome> Add(int index)
    {
        var facts = new FileFacts(_library.Lib(index + ".mp3"), 100, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3"));
        var tags = new TagSnapshot { Title = "Song " + index, Artists = ["Artist"], TrackNumber = index };
        return await _library.Indexer.IndexAsync(facts, tags, null, Provenance.LocalScan);
    }

    private (string State, string? Error) Analysis(long file) => _library.Writer.Database.ReadAsync(c => c.Query(
        "SELECT state,error_code FROM file_analysis WHERE file_id=@id", r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)),
        ("@id", file)).Single()).GetAwaiter().GetResult();

    [Test]
    public async Task AProcessKilledOnAFileHoldsItBackAtTheNextStartAndTheRestOfTheQueueContinues()
    {
        var first = await Add(1);
        var second = await Add(2);
        var third = await Add(3);
        var killed = _library.Lib("2.mp3");
        var dead = Path.Combine(_library.Root, "decode-guard-at-death");

        // First process: the decoder dies on the second file. The disk at that moment is what the next process finds.
        _decoder.Measure = path =>
        {
            if (path != killed) return AnalysisWorkTests.Measure();
            PocketMusic.Tests.Acquisition.DownloadCheckInterruptedTests.CopyDirectory(_marks, dead);
            throw new OutOfMemoryException("The process dies here.");
        };
        var (before, _) = Process(Guard(_marks));
        Assert.ThrowsAsync<OutOfMemoryException>(() => before.RunAsync(false, default));
        Assert.That(Analysis(first.FileId).State, Is.EqualTo(AnalysisState.Done));
        Assert.That(Analysis(second.FileId).State, Is.EqualTo(AnalysisState.Pending));
        Assert.That(Directory.GetFiles(dead, "active-*.txt"), Has.Length.EqualTo(1));

        // Second process: the file with the mark is not decoded, it shows the crash state, and the next file is measured.
        _decoder.Calls.Clear();
        _decoder.Measure = _ => AnalysisWorkTests.Measure();
        var guard = Guard(dead);
        Assert.That(guard.Held, Is.EqualTo(new[] { killed }));
        Assert.That(Directory.GetFiles(dead, "active-*.txt"), Is.Empty);
        var (after, store) = Process(guard);
        await after.RunAsync(false, default);
        Assert.That(_decoder.Calls, Is.EqualTo(new[] { _library.Lib("3.mp3") }));
        Assert.That(Analysis(second.FileId), Is.EqualTo((AnalysisState.Failed, (string?)AnalysisState.AppExited)));
        Assert.That(Analysis(third.FileId).State, Is.EqualTo(AnalysisState.Done));

        // A third start still holds it back: only the owner's retry takes it again.
        Assert.That(Guard(dead).IsHeld(killed), Is.True);
        await store.CheckAgainAsync(second.FileId);
        Assert.That(guard.IsHeld(killed), Is.False);
        Assert.That(Guard(dead).IsHeld(killed), Is.False);
        await after.RunAsync(true, default);
        Assert.That(_decoder.Calls, Does.Contain(killed));
        Assert.That(Analysis(second.FileId).State, Is.EqualTo(AnalysisState.Done));
    }

    [Test]
    public async Task SuccessAndOrdinaryErrorsRemoveTheMark()
    {
        await Add(1);
        var broken = await Add(2);
        _decoder.Measure = path => path == _library.Lib("2.mp3") ? throw new InvalidDataException("Broken frame.") : AnalysisWorkTests.Measure();
        var (work, _) = Process(Guard(_marks));
        await work.RunAsync(false, default);

        Assert.That(Directory.Exists(_marks) ? Directory.GetFiles(_marks, "active-*.txt") : [], Is.Empty);
        Assert.That(Analysis(broken.FileId), Is.EqualTo((AnalysisState.Failed, (string?)"invalid_stream")));
        Assert.That(Guard(_marks).Held, Is.Empty);
    }

    [Test]
    public void AComparisonMarksOnlyTheFileItHasOpen()
    {
        var current = _library.Lib("current.mp3");
        var candidate = _library.Lib("candidate.mp3");
        var dead = Path.Combine(_library.Root, "decode-guard-at-death");
        _decoder.Measure = path =>
        {
            if (path == current)
            {
                // The process dies while the first copy is decoded: the candidate has not been opened.
                PocketMusic.Tests.Acquisition.DownloadCheckInterruptedTests.CopyDirectory(_marks, dead);
                throw new OutOfMemoryException("The process dies here.");
            }
            return AnalysisWorkTests.Measure();
        };
        var guard = Guard(_marks);
        Assert.Throws<OutOfMemoryException>(() => new MarkingDecoder(guard, _decoder).Compare(current, candidate, CopyComparison.WholeTrack, null, () => { }, default));
        Assert.That(Directory.GetFiles(_marks, "active-*.txt"), Is.Empty);

        var next = Guard(dead);
        Assert.That(next.Held, Is.EqualTo(new[] { current }));
        Assert.That(next.IsHeld(candidate), Is.False, "the unopened candidate stays free");
        var refused = Assert.Throws<InvalidDataException>(() => new MarkingDecoder(next, _decoder).Compare(current, candidate, CopyComparison.WholeTrack, null, () => { }, default));
        Assert.That(DecodeInterruptedException.Is(refused!), Is.True);
        Assert.That(_decoder.Calls, Is.EqualTo(new[] { current }), "a held copy stops the comparison before any decode");
    }

    [Test]
    public void ADownloadCheckIsMarkedAndHeldBackToo()
    {
        Directory.CreateDirectory(_marks);
        File.WriteAllText(Path.Combine(_marks, "active-probe.txt"), "probe\n/staged.m4a\n");
        var next = Guard(_marks);
        var probe = new GuardedMediaVerifier(next, new Probe()).ProbeAsync("/staged.m4a", default).GetAwaiter().GetResult();
        Assert.That(probe, Is.EqualTo(new MediaProbe(false, null, GuardedMediaVerifier.InterruptedCode)));
        Assert.That(new GuardedMediaVerifier(next, new Probe()).ProbeAsync("/fresh.m4a", default).GetAwaiter().GetResult().Decodes, Is.True);
    }

    [Test]
    public async Task WithoutADurableMarkTheDecodeWaits()
    {
        var file = await Add(1);
        // A file where the guard folder should be: no mark can be written.
        File.WriteAllText(_marks, "not a folder");
        var (work, _) = Process(Guard(_marks));

        var delay = await work.RunAsync(false, default);

        Assert.That(_decoder.Calls, Is.Empty, "nothing is decoded without a mark");
        Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
        Assert.That(Analysis(file.FileId).State, Is.EqualTo(AnalysisState.Pending));
        Assert.Throws<AnalysisEnvironmentException>(() => Guard(_marks).Enter("probe", "/x.m4a"));
    }

    [Test]
    public void MarksStayUntilTheHeldListIsSaved()
    {
        Directory.CreateDirectory(_marks);
        File.WriteAllText(Path.Combine(_marks, "active-dead.txt"), "analysis\n/a.mp3\n");
        // The list cannot be written: the temporary name is taken by a folder.
        Directory.CreateDirectory(Path.Combine(_marks, "held.txt.tmp"));

        var first = Guard(_marks);
        Assert.That(first.IsHeld("/a.mp3"), Is.True, "this process holds it anyway");
        Assert.That(File.Exists(Path.Combine(_marks, "active-dead.txt")), Is.True, "the mark is the only record and stays");

        Directory.Delete(Path.Combine(_marks, "held.txt.tmp"));
        var second = Guard(_marks);
        Assert.That(second.IsHeld("/a.mp3"), Is.True);
        Assert.That(Directory.GetFiles(_marks, "active-*.txt"), Is.Empty);
        Assert.That(Guard(_marks).IsHeld("/a.mp3"), Is.True);
    }

    [Test]
    public void HeldFilesAreNotCappedAndLeaveOnlyWhenGoneOrRetried()
    {
        Directory.CreateDirectory(_marks);
        for (var index = 0; index < 250; index++)
            File.WriteAllText(Path.Combine(_marks, $"active-{index:000}.txt"), $"analysis\n/file-{index}.mp3\n");
        Assert.That(Guard(_marks).Held, Has.Count.EqualTo(250));

        // Unknown existence (the collection is not mounted) keeps every file; a file known to be gone leaves.
        Assert.That(new DecodeGuard(_marks, NullLogger<DecodeGuard>.Instance, _ => null).Held, Has.Count.EqualTo(250));
        var pruned = new DecodeGuard(_marks, NullLogger<DecodeGuard>.Instance, path => path != "/file-7.mp3");
        Assert.That(pruned.Held, Has.Count.EqualTo(249));
        Assert.That(pruned.IsHeld("/file-7.mp3"), Is.False);
        pruned.Release("/file-8.mp3");
        Assert.That(Guard(_marks).Held, Has.Count.EqualTo(248));
    }

    [Test]
    public async Task StartupRecoveryShowsTheStateWhileAnalysisWaitsForTheCharger()
    {
        var file = await Add(1);
        await Add(2);
        Directory.CreateDirectory(_marks);
        File.WriteAllText(Path.Combine(_marks, "active-dead.txt"), "analysis\n" + _library.Lib("1.mp3") + "\n/gone/from/library.mp3\n");
        var guard = Guard(_marks);
        var store = new AnalysisStore(_library.Writer, _library.Time, _library.Events, guard);
        var notified = new List<long>();
        _library.Events.AnalysisChanged += (tracks, _) => notified.AddRange(tracks);

        // Analysis waits for the charger: nothing runs, yet the row already says what happened.
        _device.Charging = false;
        var (work, _) = Process(guard);
        await work.RunAsync(false, default);
        Assert.That(_decoder.Calls, Is.Empty);
        await new DecodeRecovery(guard, store, _ => false, NullLogger<DecodeRecovery>.Instance).EnsureAsync();

        Assert.That(Analysis(file.FileId), Is.EqualTo((AnalysisState.Failed, (string?)AnalysisState.AppExited)));
        Assert.That(notified, Is.Not.Empty);
        Assert.That(guard.IsHeld(_library.Lib("1.mp3")), Is.True);
        Assert.That(guard.IsHeld("/gone/from/library.mp3"), Is.False, "a collection file the library lost is released");
        _device.Charging = true;
    }

    [Test]
    public void AMarkOfAProcessTheOwnerOrAnUpdateStoppedHoldsNothingBack()
    {
        // The first process marks two files and is stopped from outside (force stop, app update) while both decodes run.
        var first = Guard(_marks);
        first.Enter("analysis", "/stopped.mp3");
        first.Enter("copy", "/compared.mp3");
        var marks = Directory.GetFiles(_marks, "active-*.txt");
        Assert.That(marks.Select(Path.GetFileName), Has.All.StartWith($"active-{Environment.ProcessId}-"));

        var asked = new List<int>();
        var next = new DecodeGuard(_marks, NullLogger<DecodeGuard>.Instance, _ => null, pid =>
        {
            asked.Add(pid);
            return Exit(pid, ProcessExit.PackageUpdated);
        });

        Assert.That(asked, Is.EqualTo(new[] { Environment.ProcessId, Environment.ProcessId }));
        Assert.That(next.Held, Is.Empty);
        Assert.That(next.Recovered, Is.Empty);
        Assert.That(Directory.GetFiles(_marks, "active-*.txt"), Is.Empty);
        Assert.That(Guard(_marks).Held, Is.Empty, "a later start finds nothing either");
    }

    [Test]
    public void AMarkIsHeldWhenTheProcessDiedOnItsOwnOrTheSystemCannotSay()
    {
        Directory.CreateDirectory(_marks);
        File.WriteAllText(Path.Combine(_marks, $"active-41-{Guid.NewGuid():N}.txt"), "analysis\n/crashed.mp3\n");
        File.WriteAllText(Path.Combine(_marks, $"active-42-{Guid.NewGuid():N}.txt"), "analysis\n/unknown.mp3\n");
        // A mark from before the process ID was in the name is held whatever the system says.
        File.WriteAllText(Path.Combine(_marks, $"active-{Guid.NewGuid():N}.txt"), "analysis\n/old.mp3\n");

        var guard = new DecodeGuard(_marks, NullLogger<DecodeGuard>.Instance, _ => null,
            pid => pid == 42 ? throw new InvalidOperationException("No record.") : Exit(pid, pid == 41 ? ProcessExit.CrashNative : ProcessExit.UserRequested));

        Assert.That(guard.Held, Is.EquivalentTo(new[] { "/crashed.mp3", "/unknown.mp3", "/old.mp3" }));
        Assert.That(Directory.GetFiles(_marks, "active-*.txt"), Is.Empty);
    }

    private static ProcessExit Exit(int pid, int reason, int status = 0) => new(DateTimeOffset.UnixEpoch, pid, reason, status, null, 0, 0, 400);

    [TestCase(ProcessExit.LowMemory, 0, true)]
    [TestCase(ProcessExit.Signaled, 9, true)]
    [TestCase(ProcessExit.Other, 0, true)]
    [TestCase(ProcessExit.Signaled, 11, false)]
    [TestCase(ProcessExit.CrashNative, 11, false)]
    [TestCase(ProcessExit.Crash, 0, false)]
    [TestCase(ProcessExit.Anr, 0, false)]
    [TestCase(ProcessExit.ExitSelf, 0, false)]
    [TestCase(0, 0, false)]
    public void AFileGoesBackToItsQueueWhenTheSystemTookTheProcessAndIsHeldWhenTheDecoderCrashed(int reason, int status, bool goesBack)
    {
        var first = Guard(_marks);
        first.Enter("analysis", "/measured.mp3");
        first.Enter("sound", "/heard.mp3");
        // Nothing counts the attempts of a comparison: a file that eats the memory would end one process after another.
        first.Enter("copy", "/compared.mp3");

        var next = new DecodeGuard(_marks, NullLogger<DecodeGuard>.Instance, _ => null, pid => Exit(pid, reason, status));

        Assert.That(next.Held, Is.EquivalentTo(goesBack ? ["/compared.mp3"] : new[] { "/measured.mp3", "/heard.mp3", "/compared.mp3" }));
        Assert.That(Directory.GetFiles(_marks, "active-*.txt"), Is.Empty);
    }

    private sealed class Probe : IMediaVerifier
    {
        public Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken) => Task.FromResult(new MediaProbe(true, 1000));
    }
}
