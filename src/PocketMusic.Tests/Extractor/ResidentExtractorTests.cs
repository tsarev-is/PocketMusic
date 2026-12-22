using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Networking;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Extractor;

/// <summary>
/// The resident extractor: one Python with yt-dlp imported runs the extractions the owner waits for one
/// after another; a cancelled one ends its process, and the process ends after two minutes without a command or when memory is short.
/// With a script engine, the JavaScript challenges of YouTube go to it instead of to QuickJS.
/// </summary>
public sealed class ResidentExtractorTests
{
    private const string Version = "/versions/2026.11.1";

    private FakeTimeProvider _clock = null!;
    private List<FakeProcess> _processes = null!;
    private ResidentExtractor _resident = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero));
        _processes = [];
        Hold = false;
        FailAnswers = false;
        _resident = new ResidentExtractor(version => new ExtractorCommand(["-c", "serve", version], new Dictionary<string, string>()), Launch, _clock,
            NullLogger.Instance);
    }

    [TearDown]
    public void TearDown() => _resident.Dispose();

    [Test]
    public async Task TwoCommandsInARowRunInOneProcess()
    {
        var first = new List<ExtractorLine>();
        var second = new List<ExtractorLine>();

        var one = await _resident.TryRunAsync(Version, ["--print", "a"], Staging("one"), first.Add, CancellationToken.None);
        var two = await _resident.TryRunAsync(Version, ["--print", "b"], Staging("two"), second.Add, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That((one, two), Is.EqualTo(((int?)0, (int?)0)));
            Assert.That(_resident.Started, Is.EqualTo(1), "no new process for the second command");
            Assert.That(_processes.Single().Commands.Select(c => c.Args), Is.EqualTo(new[] { new[] { "--print", "a" }, new[] { "--print", "b" } }));
            Assert.That(_processes.Single().Commands.Select(c => c.Cwd), Is.EqualTo(new[] { Staging("one"), Staging("two") }));
            Assert.That(first.Select(l => (l.Stream, l.Text)), Is.EqualTo(new[] { (ExtractorStream.Stdout, "out a"), (ExtractorStream.Stderr, "err a") }));
            Assert.That(second.Select(l => l.Text), Is.EqualTo(new[] { "out b", "err b" }));
        });
    }

    [Test]
    public async Task TheCommandIsHeardAsTakenOnlyOnceItWasSent()
    {
        var sent = new List<(string Stage, int Commands)>();
        Hold = true;

        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None,
            checkBeforeStart: () => sent.Add(("check", _processes.Single().Commands.Count)), started: () => sent.Add(("started", _processes.Single().Commands.Count)));
        Assert.That(sent, Is.EqualTo(new[] { ("check", 0), ("started", 1) }));

        _processes.Single().Answer(0);
        Assert.That(await running, Is.EqualTo(0));
    }

    [Test]
    public async Task AWarmedProcessTakesTheFirstCommand()
    {
        _resident.Warm(Version);
        Assert.That(_resident.IsRunning, Is.True);

        await _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);

        Assert.That(_resident.Started, Is.EqualTo(1));
    }

    [Test]
    public async Task CancellingTheCurrentCommandEndsItsProcessAndTheNextCommandFindsANewOne()
    {
        Hold = true;
        using var stop = new CancellationTokenSource();
        var running = _resident.TryRunAsync(Version, ["slow"], Staging("one"), _ => { }, stop.Token);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        await stop.CancelAsync();

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => running);
        Assert.That(_processes[0].Killed, Is.True, "the command cannot be taken back: its process ends");
        Assert.That(_resident.IsRunning, Is.True, "a new process waits for the next command");
        Hold = false;
        var next = await _resident.TryRunAsync(Version, ["fast"], Staging("two"), _ => { }, CancellationToken.None);
        Assert.That((next, _resident.Started), Is.EqualTo(((int?)0, 2)));
        Assert.That(_processes[1].Commands.Single().Args, Is.EqualTo(new[] { "fast" }));
    }

    [Test]
    public async Task TheProcessEndsAfterTwoMinutesWithoutACommand()
    {
        await _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);

        _clock.Advance(ResidentExtractor.Idle - TimeSpan.FromSeconds(1));
        Assert.That(_processes.Single().Killed, Is.False);
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.That(_processes.Single().Killed, Is.True);
        Assert.That(_resident.IsRunning, Is.False);
    }

    [Test]
    public async Task ACommandPutsOffTheIdleEnd()
    {
        _resident.Warm(Version);
        _clock.Advance(TimeSpan.FromMinutes(1.5));
        await _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1.5));

        Assert.That(_processes.Single().Killed, Is.False);
    }

    [Test]
    public async Task ShortMemoryEndsAWaitingProcessAtOnceAndARunningOneAfterItsCommand()
    {
        _resident.Warm(Version);
        _resident.Unload();
        Assert.That(_processes.Single().Killed, Is.True);

        Hold = true;
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 2 && _processes[1].Commands.Count == 1);
        _resident.Unload();
        Assert.That(_processes[1].Killed, Is.False, "the extraction the owner waits for goes on");
        _processes[1].Answer(0);

        Assert.That(await running, Is.Zero);
        Assert.That(_processes[1].Killed, Is.True);
    }

    [Test]
    public async Task ACommandCancelledAfterShortMemoryStartsNoNewProcess()
    {
        Hold = true;
        using var stop = new CancellationTokenSource();
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, stop.Token);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);
        _resident.Unload();

        await stop.CancelAsync();

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => running);
        Assert.That((_processes[0].Killed, _resident.IsRunning, _resident.Started), Is.EqualTo((true, false, 1)),
            "the memory stays free until the next command");
    }

    [Test]
    public async Task ABusyExtractorLeavesTheSecondCommandToAProcessOfItsOwn()
    {
        Hold = true;
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        Assert.That(await _resident.TryRunAsync(Version, ["y"], Staging("two"), _ => { }, CancellationToken.None), Is.Null);

        _processes[0].Answer(0);
        await running;
    }

    [Test]
    public async Task AProcessThatEndsBeforeItSaysAnythingLeavesTheCommandToAProcessOfItsOwn()
    {
        Hold = true;
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Exit();

        Assert.That(await running, Is.Null);
    }

    [Test]
    public async Task AReportOfAConnectionIsCountedAndIsNoOutput()
    {
        Hold = true;
        var lines = new List<ExtractorLine>();
        var made = RouteCounters.Extractor.Read(RouteFamily.SoundCloud)[(int)RouteOutcome.Routed];
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), lines.Add, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("PMCONN\tSoundCloud\tRouted");
        _processes[0].Exit();

        Assert.That(await running, Is.Null, "a process of its own runs a command that has said nothing");
        Assert.That(lines, Is.Empty);
        Assert.That(RouteCounters.Extractor.Read(RouteFamily.SoundCloud)[(int)RouteOutcome.Routed], Is.EqualTo(made + 1));
    }

    [Test]
    public async Task AProcessThatEndsInTheMiddleOfAnExtractionFailsIt()
    {
        Hold = true;
        var running = _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("O\t{\"url\":");
        _processes[0].Exit();

        Assert.ThrowsAsync<IOException>(() => running);
    }

    [Test]
    public void ALineTheListenerRefusesStopsTheExtractionWithItsProcess()
    {
        var refused = new InvalidOperationException("refused");

        var thrown = Assert.ThrowsAsync<InvalidOperationException>(() =>
            _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => throw refused, CancellationToken.None));

        Assert.That(thrown, Is.SameAs(refused));
        Assert.That(_processes.Single().Killed, Is.True);
    }

    [Test]
    public async Task AProcessWhoseHandleIsGoneLeavesTheFirstCommandToAProcessOfItsOwn()
    {
        _resident.Warm(Version);
        _processes.Single().HandleDisposed = true;

        var exit = await _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);

        Assert.That((exit, _processes[0].Killed, _resident.IsRunning), Is.EqualTo(((int?)null, true, false)));
    }

    [Test]
    public void ACheckThatKeepsTheCommandBackSendsNothing()
    {
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => _resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None,
            () => throw new UnauthorizedAccessException()));

        Assert.That(_processes.Single().Commands, Is.Empty);
    }

    [Test]
    public void TheCommandIsOneLineOfJson()
    {
        var line = ResidentExtractor.Request(["-f", "a\"b", "--", "https://music.youtube.com/watch?v=x"], "/staging/preview");

        using var json = JsonDocument.Parse(line);
        Assert.Multiple(() =>
        {
            Assert.That(line, Does.Not.Contain("\n"));
            Assert.That(json.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()),
                Is.EqualTo(new[] { "-f", "a\"b", "--", "https://music.youtube.com/watch?v=x" }));
            Assert.That(json.RootElement.GetProperty("cwd").GetString(), Is.EqualTo("/staging/preview"));
            Assert.That(json.RootElement.GetProperty("tmp").GetString(), Is.EqualTo("/staging/preview"));
        });
    }

    [Test]
    public void TheCommandOffersTheScriptEngineOnlyWhenTheHostHasOne()
    {
        using var plain = JsonDocument.Parse(ResidentExtractor.Request(["x"], "/staging"));
        using var offered = JsonDocument.Parse(ResidentExtractor.Request(["x"], "/staging", scripts: true));

        Assert.That(plain.RootElement.TryGetProperty("scripts", out _), Is.False, "an older server reads the same command");
        Assert.That(offered.RootElement.GetProperty("scripts").GetBoolean(), Is.True);
    }

    [Test]
    public async Task ACommandOffersTheScriptEngineWhileItIsAvailable()
    {
        var engine = new FakeEngine();
        using var resident = Resident(engine);

        await resident.TryRunAsync(Version, ["a"], Staging("one"), _ => { }, CancellationToken.None);
        engine.Available = false;
        await resident.TryRunAsync(Version, ["b"], Staging("two"), _ => { }, CancellationToken.None);
        await _resident.TryRunAsync(Version, ["c"], Staging("three"), _ => { }, CancellationToken.None);

        Assert.That(_processes[0].Commands.Select(c => c.Scripts), Is.EqualTo(new[] { true, false }));
        Assert.That(_processes[1].Commands.Single().Scripts, Is.False, "without an engine QuickJS solves the challenges");
    }

    [Test]
    public async Task TheProgramOfAChallengeGoesToTheEngineAndWhatItPrintedBackToYtDlp()
    {
        const string program = "console.log(JSON.stringify(jsc({\"n\": \"a\\tb\"})));\n";
        var engine = new FakeEngine { Output = "{\"type\": \"result\"}\n" };
        using var resident = Resident(engine);
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("J\t" + JsonSerializer.Serialize(program));
        await WaitUntil(() => !_processes[0].Answers.IsEmpty);
        _processes[0].Answer(0);

        Assert.That(await running, Is.Zero);
        Assert.That(engine.Programs, Is.EqualTo(new[] { program }));
        var answer = _processes[0].Answers.Single();
        Assert.That(answer, Does.Not.Contain("\n"), "one line on the standard input");
        using var json = JsonDocument.Parse(answer);
        Assert.That(json.RootElement.GetProperty("output").GetString(), Is.EqualTo("{\"type\": \"result\"}\n"));
    }

    [Test]
    public async Task AProgramTheEngineCannotRunIsAnsweredWithAnErrorSoThatQuickJSSolvesIt()
    {
        var engine = new FakeEngine { Failure = new ScriptFailedException("EvaluationFailedException: Uncaught Error") };
        using var resident = Resident(engine);
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("J\t\"console.log(1)\"");
        await WaitUntil(() => !_processes[0].Answers.IsEmpty);
        _processes[0].Answer(0);

        Assert.That(await running, Is.Zero);
        using var json = JsonDocument.Parse(_processes[0].Answers.Single());
        Assert.That(json.RootElement.TryGetProperty("output", out _), Is.False);
        Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo(nameof(ScriptFailedException)));
    }

    [Test]
    public async Task CancellingTheCommandEndsItsProgramInTheEngine()
    {
        var engine = new FakeEngine { Wait = true };
        using var resident = Resident(engine);
        Hold = true;
        using var stop = new CancellationTokenSource();
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, stop.Token);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);
        _processes[0].Say("J\t\"for (;;) {}\"");
        await WaitUntil(() => !engine.Programs.IsEmpty);

        await stop.CancelAsync();

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => running);
        await WaitUntil(() => engine.Cancelled);
        Assert.That(_processes[0].Answers, Is.Empty, "the process has ended with its command");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheEngineHearsWhetherSomebodyWaitsForTheResolution(bool patient)
    {
        var engine = new FakeEngine();
        using var resident = Resident(engine);
        ChallengeSolving.Current = new ChallengeSolving { Patient = patient };
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("J\t\"p\"");
        await WaitUntil(() => !engine.Patient.IsEmpty);
        _processes[0].Answer(0);
        await running;

        Assert.That(engine.Patient, Is.EqualTo(new[] { patient }));
    }

    // For an extraction a resolution waits for, the address decides whether V8 was right: the verdict waits for it, and comes once.
    [Test]
    public async Task ABatchOfV8ThatYtDlpTookIsToldToTheResolutionWhichGivesTheVerdictOnV8Once()
    {
        var engine = new FakeEngine();
        using var resident = Resident(engine);
        var solving = new ChallengeSolving();
        ChallengeSolving.Current = solving;
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("S\tQuickJS\t9020\tok");
        Assert.That(solving.SolvedByV8, Is.False);
        _processes[0].Say("S\tV8\t812\tok");
        _processes[0].Answer(0);
        await running;

        Assert.That(solving.SolvedByV8, Is.True);
        Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((0, 0)), "not before the address answered or stayed refused");
        solving.RejectV8();
        solving.RejectV8();
        solving.AcceptV8();
        Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((0, 1)));
    }

    // yt-dlp took one result of V8 and rejected another: V8 is charged at once, and the resolution still learns that its address carries a
    // result of V8, without charging it a second time.
    [Test]
    public async Task ABatchOfV8ThatYtDlpTookInPartIsChargedAtOnceAndToldToTheResolution()
    {
        var engine = new FakeEngine();
        using var resident = Resident(engine);
        var solving = new ChallengeSolving();
        ChallengeSolving.Current = solving;
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("S\tV8\t812\tpartial");
        _processes[0].Say("S\tQuickJS\t9020\tok");
        _processes[0].Answer(0);
        await running;

        Assert.That(solving.SolvedByV8, Is.True);
        Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((0, 1)));
        solving.RejectV8();
        solving.AcceptV8();
        Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((0, 1)));
    }

    // Each extraction V8 solved gave an address that stayed refused: no success in between clears the failures, and V8 pauses.
    [Test]
    public async Task ConsecutiveRefusedAddressesOfV8PauseTheEngine()
    {
        using var engine = new SandboxScriptEngine((_, _) => Task.FromResult<IScriptSandbox>(new StallingSandbox()), _clock, NullLogger.Instance);
        using var resident = Resident(engine);
        Hold = true;
        for (var i = 0; i < SandboxScriptEngine.FailuresInARow; i++)
        {
            Assert.That(engine.IsAvailable, Is.True);
            var solving = new ChallengeSolving();
            ChallengeSolving.Current = solving;
            var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
            await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == i + 1);
            _processes[0].Say("J\t\"console.log(1)\"");
            await WaitUntil(() => _processes[0].Answers.Count == i + 1);
            _processes[0].Say("S\tV8\t812\tok");
            _processes[0].Answer(0);
            await running;
            solving.RejectV8();
        }

        Assert.That(engine.IsAvailable, Is.False);
        ChallengeSolving.Current = new ChallengeSolving();
        var paused = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes[0].Commands.Count == SandboxScriptEngine.FailuresInARow + 1);
        _processes[0].Answer(0);
        await paused;
        Assert.That(_processes[0].Commands.Select(c => c.Scripts), Is.EqualTo(new[] { true, true, true, false }));
    }

    // The resolution asks once more after the address of an extraction V8 solved stayed refused: V8 is not offered, and the server drops
    // what yt-dlp kept of the challenges in its cache.
    [Test]
    public async Task AResolutionThatAsksForQuickJSGetsACommandThatDoesNotOfferV8AndDropsTheCachedSolutions()
    {
        using var resident = Resident(new FakeEngine());
        ChallengeSolving.Current = new ChallengeSolving();
        await resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        ChallengeSolving.Current = new ChallengeSolving { WithoutV8 = true };
        await resident.TryRunAsync(Version, ["y"], Staging("one"), _ => { }, CancellationToken.None);

        Assert.That(_processes.Single().Commands.Select(c => (c.Scripts, c.Afresh)), Is.EqualTo(new[] { (true, false), (false, true) }));
    }

    [Test]
    public async Task EveryBatchOfChallengesIsLoggedWithItsTime()
    {
        var log = new TestLog();
        var engine = new FakeEngine();
        using var resident = new ResidentExtractor(version => new ExtractorCommand(["-c", "serve", version], new Dictionary<string, string>()), Launch,
            _clock, log.CreateLogger("Extractor"), engine);
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("S\tV8\t40\tfailed");
        _processes[0].Say("S\tQuickJS\t9150\tok");
        _processes[0].Say("S\tV8\t812\tok");
        _processes[0].Say("S\tV8\t790\trejected");
        _processes[0].Say("S\tQuickJS\t9020\trejected");
        _processes[0].Say("S\tV8\t770\tpartial");
        _processes[0].Answer(0);
        await running;

        Assert.That(log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message), Is.EqualTo(new[]
        {
            "JS challenges failed in V8 after 40 ms",
            "JS challenges solved by QuickJS in 9150 ms",
            "JS challenges solved by V8 in 812 ms",
            "JS challenges failed in V8 after 790 ms: yt-dlp rejected the result",
            "JS challenges failed in QuickJS after 9020 ms: yt-dlp rejected the result",
            "JS challenges partly solved by V8 in 770 ms: yt-dlp rejected the rest",
        }));
        Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((1, 2)),
            "only the verdicts on V8 reach the engine; without a resolution that waits, a result yt-dlp took counts at once");
    }

    [Test]
    public async Task TheServerScriptHandsTheJsChallengesToTheHostAndLeavesThemToQuickJSWhenV8FailsOrYtDlpRejectsItsResult()
    {
        var root = Directory.CreateTempSubdirectory("pm-resident-").FullName;
        try
        {
            var modules = Path.Combine(root, "modules");
            WriteStandIn(modules, challenges: true);
            var staging = Directory.CreateDirectory(Path.Combine(root, "one")).FullName;
            var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" };
            var engine = new FakeEngine();
            var log = new TestLog();
            using var resident = new ResidentExtractor(_ => ExtractorCommand.Server(modules, ["--ignore-config"], environment), LaunchPython,
                TimeProvider.System, log.CreateLogger("Extractor"), engine);

            async Task<List<ExtractorLine>> Solve()
            {
                var lines = new List<ExtractorLine>();
                Assert.That(await resident.TryRunAsync(root, ["--solve"], staging, lines.Add, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)),
                    Is.Zero);
                return lines;
            }

            engine.Output = """{"type": "result", "responses": [{"type": "result", "data": {"n": "v8"}}]}""" + "\n";
            var byV8 = await Solve();
            engine.Output = "not json";
            var malformed = await Solve();
            engine.Output = """{"type": "result", "responses": [{"type": "error", "error": "no solutions"}]}""";
            var solverError = await Solve();
            engine.Failure = new ScriptFailedException("EvaluationFailedException: Uncaught Error");
            var failed = await Solve();
            engine.Failure = null;
            engine.Available = false;
            var withoutEngine = await Solve();

            const string byQuickJS = "quickjs {\"n\": \"quickjs\"}";
            var batches = log.Entries.Select(e => e.Message).Where(m => m.StartsWith("JS challenges", StringComparison.Ordinal))
                .Select(m => Regex.Replace(m, @"\d+ ms", "N ms")).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(resident.Started, Is.EqualTo(1));
                Assert.That(engine.Programs, Is.EqualTo(Enumerable.Repeat(StandInProgram, 4)), "the last command did not offer the engine");
                Assert.That(byV8.Select(l => (l.Stream, l.Text)), Is.EqualTo(new[] { (ExtractorStream.Stdout, "v8 {\"n\": \"v8\"}") }));
                Assert.That(malformed.Select(l => l.Text.StartsWith("WARNING: v8: JSONDecodeError: ", StringComparison.Ordinal) ? "malformed" : l.Text),
                    Is.EqualTo(new[] { "malformed", byQuickJS }));
                Assert.That(solverError.Select(l => l.Text), Is.EqualTo(new[] { "WARNING: v8: invalid response", byQuickJS }));
                Assert.That(failed.Select(l => l.Text), Is.EqualTo(new[] { "WARNING: v8: V8: ScriptFailedException", byQuickJS }));
                Assert.That(withoutEngine.Select(l => l.Text), Is.EqualTo(new[] { byQuickJS }));
                Assert.That(batches, Is.EqualTo(new[]
                {
                    "JS challenges solved by V8 in N ms",
                    "JS challenges failed in V8 after N ms: yt-dlp rejected the result", "JS challenges solved by QuickJS in N ms",
                    "JS challenges failed in V8 after N ms: yt-dlp rejected the result", "JS challenges solved by QuickJS in N ms",
                    "JS challenges failed in V8 after N ms", "JS challenges solved by QuickJS in N ms",
                    "JS challenges solved by QuickJS in N ms",
                }));
                Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((1, 2)), "the malformed result and the error of the solver count against V8");
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // yt-dlp takes the responses of a batch one by one: one of V8 went into the address, the other was rejected and QuickJS solved it.
    [Test]
    public async Task ABatchOfV8ThatYtDlpTookInPartIsReportedAsSuchAndItsRestGoesToQuickJS()
    {
        var root = Directory.CreateTempSubdirectory("pm-resident-").FullName;
        try
        {
            var modules = Path.Combine(root, "modules");
            WriteStandIn(modules, challenges: true);
            var staging = Directory.CreateDirectory(Path.Combine(root, "one")).FullName;
            var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" };
            var engine = new FakeEngine
            {
                Output = """{"type": "result", "responses": [{"type": "result", "data": {"n": "v8"}}, {"type": "error", "error": "no solution"}]}""",
            };
            var log = new TestLog();
            using var resident = new ResidentExtractor(_ => ExtractorCommand.Server(modules, ["--ignore-config"], environment), LaunchPython,
                TimeProvider.System, log.CreateLogger("Extractor"), engine);
            var solving = new ChallengeSolving();
            ChallengeSolving.Current = solving;
            var lines = new List<ExtractorLine>();

            var exit = await resident.TryRunAsync(root, ["--solve", "--two"], staging, lines.Add, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Multiple(() =>
            {
                Assert.That(exit, Is.Zero);
                Assert.That(engine.Programs, Is.EqualTo(new[] { "console.log(JSON.stringify(jsc([\"n\", \"s\"])));" }));
                Assert.That(lines.Select(l => l.Text), Is.EqualTo(new[]
                {
                    "WARNING: v8: invalid response", "v8 {\"n\": \"v8\"}", "quickjs {\"s\": \"quickjs\"}",
                }));
                Assert.That(log.Entries.Select(e => e.Message).Where(m => m.StartsWith("JS challenges", StringComparison.Ordinal))
                    .Select(m => Regex.Replace(m, @"\d+ ms", "N ms")), Is.EqualTo(new[]
                {
                    "JS challenges partly solved by V8 in N ms: yt-dlp rejected the rest", "JS challenges solved by QuickJS in N ms",
                }));
                Assert.That(solving.SolvedByV8, Is.True, "the address carries the answer of V8 for n");
                Assert.That((engine.Accepted, engine.Rejected), Is.EqualTo((0, 1)));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task TheServerScriptDropsTheSolutionsYtDlpKeptInItsCacheBeforeACommandAfresh()
    {
        var root = Directory.CreateTempSubdirectory("pm-resident-").FullName;
        try
        {
            var modules = Path.Combine(root, "modules");
            WriteStandIn(modules);
            var cache = Path.Combine(root, "cache");
            foreach (var section in new[] { "youtube-sigfuncs", "challenge-solver", "other" })
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(cache, section)).FullName, "entry.json"), "{}");
            var staging = Directory.CreateDirectory(Path.Combine(root, "one")).FullName;
            var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" };
            using var resident = new ResidentExtractor(_ => ExtractorCommand.Server(modules, ["--ignore-config", "--cache-dir", cache], environment),
                LaunchPython, TimeProvider.System, NullLogger.Instance, new FakeEngine());
            var before = new List<ExtractorLine>();
            var afresh = new List<ExtractorLine>();

            ChallengeSolving.Current = new ChallengeSolving();
            await resident.TryRunAsync(root, ["--cached"], staging, before.Add, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            ChallengeSolving.Current = new ChallengeSolving { WithoutV8 = true };
            await resident.TryRunAsync(root, ["--cached"], staging, afresh.Add, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.That(before.Select(l => l.Text), Is.EqualTo(new[] { "cached=challenge-solver,other,youtube-sigfuncs" }));
            Assert.That(afresh.Select(l => l.Text), Is.EqualTo(new[] { "cached=other" }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A yt-dlp whose checks of a result moved could not tell a wrong answer of V8 from a right one.
    [Test]
    public async Task WithoutTheChecksOfYtDlpTheServerScriptLeavesTheChallengesToQuickJSAsTheyAre()
    {
        var root = Directory.CreateTempSubdirectory("pm-resident-").FullName;
        try
        {
            var modules = Path.Combine(root, "modules");
            WriteStandIn(modules, challenges: true, validator: false);
            var staging = Directory.CreateDirectory(Path.Combine(root, "one")).FullName;
            var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" };
            var engine = new FakeEngine { Output = """{"type": "result", "responses": [{"type": "result", "data": {"n": "v8"}}]}""" };
            var log = new TestLog();
            using var resident = new ResidentExtractor(_ => ExtractorCommand.Server(modules, ["--ignore-config"], environment), LaunchPython,
                TimeProvider.System, log.CreateLogger("Extractor"), engine);
            var lines = new List<ExtractorLine>();

            var exit = await resident.TryRunAsync(root, ["--solve"], staging, lines.Add, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Multiple(() =>
            {
                Assert.That(exit, Is.Zero);
                Assert.That(lines.Select(l => l.Text), Is.EqualTo(new[] { "quickjs {\"n\": \"quickjs\"}" }));
                Assert.That(engine.Programs, Is.Empty, "V8 is not set up although the host offers it");
                Assert.That(log.Entries.Where(e => e.Message.StartsWith("JS challenges", StringComparison.Ordinal)), Is.Empty,
                    "QuickJS runs as yt-dlp starts it");
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Playback waits 30 s for the first address of a network track: a V8 that does not answer leaves the challenge to QuickJS in time.
    [Test]
    public async Task AStalledV8ConnectionIsAnsweredWithAnErrorAtItsDeadline()
    {
        var connecting = false;
        using var engine = new SandboxScriptEngine((_, _) =>
        {
            connecting = true;
            return new TaskCompletionSource<IScriptSandbox>().Task;
        }, _clock, NullLogger.Instance);
        using var resident = Resident(engine);
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);
        Assert.That(_processes[0].Commands.Single().Scripts, Is.True);

        _processes[0].Say("J\t\"console.log(1)\"");
        await WaitUntil(() => connecting);
        _clock.Advance(SandboxScriptEngine.FirstBudget - TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);
        Assert.That(_processes[0].Answers, Is.Empty);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntil(() => !_processes[0].Answers.IsEmpty);
        _processes[0].Answer(0);

        Assert.That(await running, Is.Zero);
        using var json = JsonDocument.Parse(_processes[0].Answers.Single());
        Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo(nameof(TimeoutException)));
    }

    [Test]
    public async Task AStalledV8EvaluationIsAnsweredWithAnErrorAtItsDeadline()
    {
        var sandbox = new StallingSandbox();
        using var engine = new SandboxScriptEngine((_, _) => Task.FromResult<IScriptSandbox>(sandbox), _clock, NullLogger.Instance);
        using var resident = Resident(engine);
        Hold = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);

        _processes[0].Say("J\t\"console.log(1)\"");
        await WaitUntil(() => !_processes[0].Answers.IsEmpty);
        engine.Accept();
        sandbox.Stall = true;
        _processes[0].Say("J\t\"for (;;) {}\"");
        await WaitUntil(() => sandbox.Started == 2);
        _clock.Advance(SandboxScriptEngine.Budget);
        await WaitUntil(() => _processes[0].Answers.Count == 2);
        _processes[0].Answer(0);

        Assert.That(await running, Is.Zero);
        using var json = JsonDocument.Parse(_processes[0].Answers.Last());
        Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo(nameof(TimeoutException)));
        await WaitUntil(() => sandbox.Cancelled && sandbox.Disposed);
    }

    [TestCase(false, TestName = "AnAnswerThatCannotBeWrittenEndsTheProcessAndLeavesTheCommandToAProcessOfItsOwn")]
    [TestCase(true, TestName = "AnAnswerThatCannotBeWrittenAfterOutputEndsTheProcessAndFailsTheCommand")]
    public async Task AnAnswerThatCannotBeWrittenEndsTheProcessAndTheCommand(bool said)
    {
        using var resident = Resident(new FakeEngine());
        Hold = true;
        FailAnswers = true;
        var running = resident.TryRunAsync(Version, ["x"], Staging("one"), _ => { }, CancellationToken.None);
        await WaitUntil(() => _processes.Count == 1 && _processes[0].Commands.Count == 1);
        if (said)
            _processes[0].Say("O\t[youtube] x: Downloading webpage");

        // The process neither takes the answer nor tells that it ended.
        _processes[0].Say("J\t\"console.log(1)\"");

        if (said)
            Assert.ThrowsAsync<IOException>(() => running.WaitAsync(TimeSpan.FromSeconds(20)));
        else
            Assert.That(await running.WaitAsync(TimeSpan.FromSeconds(20)), Is.Null);
        Assert.That((_processes[0].Killed, resident.IsRunning), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task TheServerScriptRunsTwoCommandsInOnePythonAndReportsTheirExitCodes()
    {
        var root = Directory.CreateTempSubdirectory("pm-resident-").FullName;
        try
        {
            var modules = Path.Combine(root, "modules");
            WriteStandIn(modules);
            var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" };
            using var resident = new ResidentExtractor(_ => ExtractorCommand.Server(modules, ["--ignore-config"], environment), LaunchPython,
                TimeProvider.System, NullLogger.Instance);
            var first = new List<ExtractorLine>();
            var second = new List<ExtractorLine>();
            var failed = new List<ExtractorLine>();

            var one = await resident.TryRunAsync(root, ["--print", "a"], Directory.CreateDirectory(Path.Combine(root, "one")).FullName, first.Add,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            var two = await resident.TryRunAsync(root, ["--print", "b"], Directory.CreateDirectory(Path.Combine(root, "two")).FullName, second.Add,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            var three = await resident.TryRunAsync(root, ["--fail"], Path.Combine(root, "two"), failed.Add, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Multiple(() =>
            {
                Assert.That((one, two, three), Is.EqualTo(((int?)0, (int?)0, (int?)1)));
                Assert.That(resident.Started, Is.EqualTo(1));
                Assert.That(first.Single().Text, Does.EndWith(" cwd=one args=--ignore-config --print a"));
                Assert.That(second.Single().Text, Does.EndWith(" cwd=two args=--ignore-config --print b"));
                Assert.That(first.Single().Text.Split(' ')[0], Is.EqualTo(second.Single().Text.Split(' ')[0]), "the same process");
                Assert.That(failed.Select(l => (l.Stream, l.Text)), Is.EqualTo(new[] { (ExtractorStream.Stderr, "ERROR: failed") }));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private bool Hold { get; set; }

    // The processes do not take the answers to the programs of the challenges, and their end comes to nobody.
    private bool FailAnswers { get; set; }

    private static string Staging(string name) => Path.Combine(Path.GetTempPath(), "pm-resident-staging", name);

    private ResidentExtractor Resident(IScriptEngine engine) =>
        new(version => new ExtractorCommand(["-c", "serve", version], new Dictionary<string, string>()), Launch, _clock, NullLogger.Instance, engine);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(10);
        Assert.That(condition(), Is.True);
    }

    private FakeProcess Launch(ExtractorCommand command, Action<string> onLine, Action onExit)
    {
        var process = new FakeProcess(this, onLine, onExit);
        _processes.Add(process);
        return process;
    }

    private static IResidentProcess LaunchPython(ExtractorCommand command, Action<string> onLine, Action onExit)
    {
        var info = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in command.Arguments)
            info.ArgumentList.Add(argument);
        foreach (var (name, value) in command.Environment)
            info.Environment[name] = value;
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("No Python.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Ignore("python3 is not installed.");
            throw;
        }

        _ = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
                onLine(line);
            await process.WaitForExitAsync();
            onExit();
        });
        _ = process.StandardError.ReadToEndAsync();
        return new DesktopProcess(process);
    }

    // The program the stand-in of the solver writes for a JavaScript runtime.
    private const string StandInProgram = "console.log(JSON.stringify(jsc([\"n\"])));";

    // A stand-in of yt-dlp with what the server script uses: the class whose requests it observes, the error of the network and main; with
    // the challenges, also the interface of the challenge providers, a solver of the kind of the built-in ones and QuickJS.
    private static void WriteStandIn(string modules, bool challenges = false, bool validator = true)
    {
        var package = Directory.CreateDirectory(Path.Combine(modules, "yt_dlp")).FullName;
        Directory.CreateDirectory(Path.Combine(package, "networking"));
        File.WriteAllText(Path.Combine(package, "__init__.py"), """
            import os, sys

            class YoutubeDL:
                def urlopen(self, request):
                    raise NotImplementedError

            def main(argv=None):
                args = list(argv or [])
                if '--solve' in args:
                    import json
                    from yt_dlp.extractor.youtube.jsc.provider import solve
                    for name, result in solve(['n', 's'] if '--two' in args else ['n']):
                        print('%s %s' % (name, json.dumps(result)))
                    sys.exit(0)
                if '--cached' in args:
                    print('cached=%s' % ','.join(sorted(os.listdir(args[args.index('--cache-dir') + 1]))))
                    sys.exit(0)
                if '--fail' in args:
                    print('ERROR: failed', file=sys.stderr)
                    sys.exit(1)
                print('pid=%d cwd=%s args=%s' % (os.getpid(), os.path.basename(os.getcwd()), ' '.join(args)))
                sys.exit(0)
            """);
        File.WriteAllText(Path.Combine(package, "networking", "__init__.py"), "");
        File.WriteAllText(Path.Combine(package, "networking", "exceptions.py"), "class HTTPError(Exception):\n    pass\n");
        if (!challenges)
            return;
        var jsc = Directory.CreateDirectory(Path.Combine(package, "extractor", "youtube", "jsc", "_builtin")).Parent!.FullName;
        File.WriteAllText(Path.Combine(package, "extractor", "__init__.py"), "");
        File.WriteAllText(Path.Combine(package, "extractor", "youtube", "__init__.py"), "");
        File.WriteAllText(Path.Combine(jsc, "__init__.py"), "from ._builtin.quickjs import QuickJSJCP as _QuickJSJCP\n");
        File.WriteAllText(Path.Combine(jsc, "provider.py"), """
            import sys

            _providers, _preferences = {}, []

            class JsChallengeProviderError(Exception):
                def __init__(self, msg=None, expected=False):
                    super().__init__(msg)
                    self.expected = expected

            class JsChallengeProviderRejectedRequest(JsChallengeProviderError):
                pass

            class JsChallengeResponse:
                def __init__(self, output):
                    self.output = output

            class JsChallengeProviderResponse:
                def __init__(self, request, response=None, error=None):
                    self.request, self.response, self.error = request, response, error

            class JsChallengeProvider:
                def bulk_solve(self, requests):
                    yield from self._real_bulk_solve(requests)

            def register_provider(provider):
                assert provider.__name__ not in _providers
                _providers[provider.__name__] = provider
                return provider

            def register_preference(*providers):
                def outer(preference):
                    _preferences.append((providers, preference))
                    return preference
                return outer

            # As the director of yt-dlp does: each valid response is taken as it comes, and what is left goes to the next provider.
            def solve(requests):
                try:
                    from yt_dlp.extractor.youtube.jsc._director import validate_response
                except ImportError:
                    validate_response = lambda response, request: True
                def preference(provider):
                    return sum(p(provider, requests) for owners, p in _preferences if isinstance(provider, owners))
                solved = {}
                for provider in sorted((cls() for cls in _providers.values()), key=preference, reverse=True):
                    pending = [r for r in requests if r not in solved]
                    if not pending:
                        break
                    if not provider.is_available():
                        continue
                    rejected = False
                    try:
                        for r in provider.bulk_solve(pending):
                            if r.error is None and r.response is not None and validate_response(r.response, r.request) is True:
                                solved[r.request] = (provider.PROVIDER_NAME, r.response.output)
                            else:
                                rejected = True
                    except JsChallengeProviderError as error:
                        print('WARNING: %s: %s' % (provider.PROVIDER_NAME, error), file=sys.stderr)
                        continue
                    if rejected:
                        print('WARNING: %s: invalid response' % provider.PROVIDER_NAME, file=sys.stderr)
                return [solved[r] for r in requests if r in solved]
            """);
        if (validator)
        {
            File.WriteAllText(Path.Combine(jsc, "_director.py"), """
                def validate_response(response, request):
                    return True if isinstance(response.output, dict) and request in response.output else 'invalid'
                """);
        }

        File.WriteAllText(Path.Combine(jsc, "_builtin", "__init__.py"), "");
        File.WriteAllText(Path.Combine(jsc, "_builtin", "ejs.py"), """
            import json
            from yt_dlp.extractor.youtube.jsc.provider import (
                JsChallengeProvider, JsChallengeProviderError, JsChallengeProviderResponse, JsChallengeResponse)

            class EJSBaseJCP(JsChallengeProvider):
                def __init__(self):
                    self._available = True

                def _run_js_runtime(self, stdin, /):
                    raise NotImplementedError

                def _real_bulk_solve(self, /, requests):
                    output = json.loads(self._run_js_runtime('console.log(JSON.stringify(jsc(%s)));' % json.dumps(requests)))
                    if output['type'] == 'error':
                        raise JsChallengeProviderError(output['error'])
                    for request, data in zip(requests, output['responses'], strict=True):
                        if data['type'] == 'error':
                            yield JsChallengeProviderResponse(request, None, data['error'])
                        else:
                            yield JsChallengeProviderResponse(request, JsChallengeResponse(data['data']))
            """);
        File.WriteAllText(Path.Combine(jsc, "_builtin", "quickjs.py"), """
            import json
            from yt_dlp.extractor.youtube.jsc._builtin.ejs import EJSBaseJCP
            from yt_dlp.extractor.youtube.jsc.provider import register_preference, register_provider

            @register_provider
            class QuickJSJCP(EJSBaseJCP):
                PROVIDER_NAME = 'quickjs'

                def is_available(self):
                    return True

                def _run_js_runtime(self, stdin, /):
                    requests = json.loads(stdin[len('console.log(JSON.stringify(jsc('):-len(')));')])
                    return json.dumps({'type': 'result', 'responses': [{'type': 'result', 'data': {r: 'quickjs'}} for r in requests]})

            @register_preference(QuickJSJCP)
            def preference(provider, requests):
                return 850
            """);
    }

    private sealed record Sent(string[] Args, string Cwd, bool Scripts, bool Afresh);

    private sealed class FakeEngine : IScriptEngine
    {
        public bool Available { get; set; } = true;

        public string Output { get; set; } = "{}";

        public Exception? Failure { get; set; }

        public bool Wait { get; init; }

        public ConcurrentQueue<string> Programs { get; } = new();

        public bool Cancelled { get; private set; }

        public int Accepted { get; private set; }

        public int Rejected { get; private set; }

        public bool IsAvailable => Available;

        public ConcurrentQueue<bool> Patient { get; } = new();

        public async Task<string> RunAsync(string program, CancellationToken cancellationToken, bool patient = false)
        {
            Programs.Enqueue(program);
            Patient.Enqueue(patient);
            if (Wait)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    throw;
                }
            }

            return Failure is { } failure ? throw failure : Output;
        }

        public void Accept() => Accepted++;

        public void Reject() => Rejected++;

        public void Unload()
        {
        }
    }

    // A sandbox whose evaluations stall on request until they are ended.
    private sealed class StallingSandbox : IScriptSandbox
    {
        public bool Stall { get; set; }

        public int Started { get; private set; }

        public bool Cancelled { get; private set; }

        public bool Disposed { get; private set; }

        public async Task<string> EvaluateAsync(string script, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Started++;
            if (!Stall)
                return "{}";
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return "never";
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeProcess(ResidentExtractorTests owner, Action<string> onLine, Action onExit) : IResidentProcess
    {
        private bool _exited;

        public List<Sent> Commands { get; } = [];

        // What the host answered to the programs of the challenges.
        public ConcurrentQueue<string> Answers { get; } = new();

        public bool Killed { get; private set; }

        // The handle of the process was let go while a command was sent.
        public bool HandleDisposed { get; set; }

        public void Send(string line)
        {
            if (HandleDisposed)
                throw new ObjectDisposedException("Java.Lang.Process");
            if (Killed || _exited)
                throw new IOException("Broken pipe.");
            using var json = JsonDocument.Parse(line);
            if (!json.RootElement.TryGetProperty("args", out var arguments))
            {
                if (owner.FailAnswers)
                    throw new IOException("Broken pipe.");
                Answers.Enqueue(line);
                return;
            }

            var args = arguments.EnumerateArray().Select(a => a.GetString()!).ToArray();
            Commands.Add(new Sent(args, json.RootElement.GetProperty("cwd").GetString()!,
                json.RootElement.TryGetProperty("scripts", out var scripts) && scripts.GetBoolean(),
                json.RootElement.TryGetProperty("afresh", out var afresh) && afresh.GetBoolean()));
            if (owner.Hold)
                return;
            var name = args[^1];
            Say("O\tout " + name);
            Say("E\terr " + name);
            Answer(0);
        }

        public void Kill()
        {
            if (Killed)
                return;
            Killed = true;
            if (!owner.FailAnswers)
                Exit();
        }

        public void Say(string line) => onLine(line);

        public void Answer(int code) => onLine("X\t" + code);

        public void Exit()
        {
            if (_exited)
                return;
            _exited = true;
            onExit();
        }
    }

    private sealed class DesktopProcess(Process process) : IResidentProcess
    {
        public void Send(string line)
        {
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
        }

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
