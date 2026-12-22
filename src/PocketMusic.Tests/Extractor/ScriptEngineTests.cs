using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Tests.Extractor;

/// <summary>
/// The engine that solves the JavaScript challenges of YouTube in a sandbox of the platform: the sandbox starts at the first program and serves
/// the next ones, ends after a failure, two minutes without a program or when memory is short; starting it and running a program share one
/// deadline; a device without it leaves the challenges to QuickJS, failures in a row pause it.
/// </summary>
public sealed class ScriptEngineTests
{
    private FakeTimeProvider _clock = null!;
    private List<FakeSandbox> _sandboxes = null!;
    private Func<string, CancellationToken, Task<string>> _evaluate = null!;
    private Func<CancellationToken, Task<IScriptSandbox>>? _connecting;
    private Exception? _connectFailure;
    private int _connects;
    private SandboxScriptEngine _engine = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 20, 0, 0, TimeSpan.Zero));
        _sandboxes = [];
        _evaluate = (_, _) => Task.FromResult("{\"type\": \"result\"}\n");
        _connecting = null;
        _connectFailure = null;
        _connects = 0;
        _engine = new SandboxScriptEngine(Connect, _clock, NullLogger.Instance);
    }

    [TearDown]
    public void TearDown() => _engine.Dispose();

    [Test]
    public async Task TheSandboxStartsAtTheFirstProgramAndServesTheNextOnes()
    {
        var first = await _engine.RunAsync("console.log(1)", CancellationToken.None);
        var second = await _engine.RunAsync("console.log(2)", CancellationToken.None);

        Assert.That((first, second), Is.EqualTo(("{\"type\": \"result\"}\n", "{\"type\": \"result\"}\n")));
        Assert.That(_connects, Is.EqualTo(1));
        Assert.That(_sandboxes.Single().Scripts, Is.EqualTo(new[]
        {
            ScriptProgram.ReturningOutput("console.log(1)"), ScriptProgram.ReturningOutput("console.log(2)"),
        }), "the program runs with a console that collects what it prints");
        Assert.That(_engine.IsRunning, Is.True);
    }

    [Test]
    public async Task AFailedProgramEndsTheSandboxAndTheNextProgramStartsANewOne()
    {
        _evaluate = (_, _) => throw new ScriptFailedException("EvaluationFailedException: Uncaught Error");
        Assert.ThrowsAsync<ScriptFailedException>(() => _engine.RunAsync("broken", CancellationToken.None));
        Assert.That((_sandboxes.Single().Disposed, _engine.IsRunning, _engine.IsAvailable), Is.EqualTo((true, false, true)));

        _evaluate = (_, _) => Task.FromResult("ok");
        Assert.That(await _engine.RunAsync("console.log(1)", CancellationToken.None), Is.EqualTo("ok"));

        Assert.That((_connects, _sandboxes[1].Disposed), Is.EqualTo((2, false)));
    }

    [Test]
    public async Task FailuresInARowPauseTheEngineAndAfterThePauseANewSandboxIsTried()
    {
        var fail = true;
        _evaluate = (_, _) => fail ? throw new ScriptFailedException("SandboxDeadException: sandbox dead") : Task.FromResult("ok");

        for (var i = 0; i < SandboxScriptEngine.FailuresInARow - 1; i++)
            Assert.ThrowsAsync<ScriptFailedException>(() => _engine.RunAsync("p", CancellationToken.None));
        fail = false;
        await _engine.RunAsync("p", CancellationToken.None);
        _engine.Accept();
        fail = true;
        for (var i = 0; i < SandboxScriptEngine.FailuresInARow - 1; i++)
            Assert.ThrowsAsync<ScriptFailedException>(() => _engine.RunAsync("p", CancellationToken.None));
        Assert.That(_engine.IsAvailable, Is.True, "a result yt-dlp took in between starts the count again");
        Assert.ThrowsAsync<ScriptFailedException>(() => _engine.RunAsync("p", CancellationToken.None));

        Assert.That(_engine.IsAvailable, Is.False, "QuickJS solves the challenges during the pause");
        var connects = _connects;
        Assert.ThrowsAsync<InvalidOperationException>(() => _engine.RunAsync("p", CancellationToken.None));
        _clock.Advance(SandboxScriptEngine.Cooldown - TimeSpan.FromSeconds(1));
        Assert.That(_engine.IsAvailable, Is.False);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(_engine.IsAvailable, Is.True);

        Assert.ThrowsAsync<ScriptFailedException>(() => _engine.RunAsync("p", CancellationToken.None));
        Assert.That((_connects, _engine.IsAvailable), Is.EqualTo((connects + 1, false)), "after the pause one more failure pauses it again");
        _clock.Advance(SandboxScriptEngine.Cooldown);
        fail = false;
        Assert.That(await _engine.RunAsync("p", CancellationToken.None), Is.EqualTo("ok"));
        _engine.Accept();
        Assert.That(_engine.IsAvailable, Is.True);
    }

    [Test]
    public void ADeviceWithoutTheSandboxIsAskedOnceAndNotAfterAPause()
    {
        _connectFailure = new NotSupportedException("The WebView of the device has no JavaScript sandbox.");

        Assert.ThrowsAsync<NotSupportedException>(() => _engine.RunAsync("p", CancellationToken.None));

        Assert.That(_engine.IsAvailable, Is.False);
        _clock.Advance(SandboxScriptEngine.Cooldown * 10);
        Assert.That(_engine.IsAvailable, Is.False);
        Assert.ThrowsAsync<InvalidOperationException>(() => _engine.RunAsync("p", CancellationToken.None));
        Assert.That(_connects, Is.EqualTo(1));
    }

    [Test]
    public async Task WhileTheLastSandboxClosesTheChallengesGoToQuickJSAndAfterwardsToV8Again()
    {
        var closing = true;
        using var engine = new SandboxScriptEngine(Connect, _clock, NullLogger.Instance, () => closing);

        Assert.That(engine.IsAvailable, Is.False, "the command does not offer V8, so QuickJS solves the challenge at once");
        Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync("p", CancellationToken.None));
        Assert.That(_connects, Is.Zero);

        closing = false;
        Assert.That(engine.IsAvailable, Is.True);
        Assert.That(await engine.RunAsync("p", CancellationToken.None), Is.EqualTo("{\"type\": \"result\"}\n"));
        closing = true;
        Assert.That(engine.IsAvailable, Is.True, "a running sandbox serves on while an older one closes");
    }

    [Test]
    public void ASandboxRefusedWhileTheLastOneClosesIsNoFailure()
    {
        _connectFailure = new ScriptSandboxClosingException("The last JavaScript sandbox is still closing.");

        for (var i = 0; i < SandboxScriptEngine.FailuresInARow * 2; i++)
        {
            var refused = _engine.RunAsync("p", CancellationToken.None);
            Assert.That(refused.IsCompleted, Is.True, "no waiting for the deadline");
            Assert.ThrowsAsync<ScriptSandboxClosingException>(() => refused);
        }

        Assert.That((_engine.IsAvailable, _engine.IsRunning), Is.EqualTo((true, false)));
        _connectFailure = null;
        Assert.That(_engine.RunAsync("p", CancellationToken.None).Result, Is.EqualTo("{\"type\": \"result\"}\n"));
    }

    [Test]
    public void ASandboxThatDoesNotStartCountsAsAFailure()
    {
        _connectFailure = new TimeoutException("The V8 sandbox did not start in 8 s.");

        Assert.ThrowsAsync<TimeoutException>(() => _engine.RunAsync("p", CancellationToken.None));

        Assert.That((_engine.IsAvailable, _engine.IsRunning), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task AStalledConnectionEndsAtTheFirstDeadlineAndALateSandboxIsClosed()
    {
        var late = new TaskCompletionSource<IScriptSandbox>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connecting = _ => late.Task;
        var running = _engine.RunAsync("p", CancellationToken.None);
        var given = _lastConnectTimeout;

        _clock.Advance(SandboxScriptEngine.FirstBudget - TimeSpan.FromMilliseconds(1));
        Assert.That(running.IsCompleted, Is.False);
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.ThrowsAsync<TimeoutException>(() => running);
        Assert.That((given, _engine.IsRunning), Is.EqualTo(((TimeSpan?)SandboxScriptEngine.FirstBudget, false)),
            "the platform gets the whole budget for the binding");
        var sandbox = new FakeSandbox(this);
        late.SetResult(sandbox);
        await WaitUntil(() => sandbox.Disposed);
    }

    [Test]
    public async Task StartingTheSandboxAndRunningTheFirstProgramShareOneDeadline()
    {
        var bound = new TaskCompletionSource<IScriptSandbox>();
        _connecting = _ => bound.Task;
        TimeSpan? left = null;
        _evaluate = (_, token) => Stall(token);
        _evaluateTimeout = timeout => left = timeout;
        var running = _engine.RunAsync("for (;;) {}", CancellationToken.None);

        _clock.Advance(TimeSpan.FromSeconds(6));
        var sandbox = new FakeSandbox(this);
        bound.SetResult(sandbox);
        await WaitUntil(() => left is not null);
        Assert.That(left, Is.EqualTo(SandboxScriptEngine.FirstBudget - TimeSpan.FromSeconds(6)), "the program gets what the binding left");
        _clock.Advance(SandboxScriptEngine.FirstBudget - TimeSpan.FromSeconds(6));

        Assert.ThrowsAsync<TimeoutException>(() => running);
        await WaitUntil(() => sandbox.Cancelled && sandbox.Disposed);
    }

    [Test]
    public async Task AStalledProgramInARunningSandboxEndsAtTheShorterDeadline()
    {
        await _engine.RunAsync("p", CancellationToken.None);
        _evaluate = (_, token) => Stall(token);
        var running = _engine.RunAsync("for (;;) {}", CancellationToken.None);

        _clock.Advance(SandboxScriptEngine.Budget - TimeSpan.FromMilliseconds(1));
        Assert.That(running.IsCompleted, Is.False);
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.ThrowsAsync<TimeoutException>(() => running);
        await WaitUntil(() => _sandboxes.Single().Cancelled && _sandboxes.Single().Disposed);
        Assert.That(SandboxScriptEngine.FirstBudget + TimeSpan.FromSeconds(15), Is.LessThan(TimeSpan.FromSeconds(30)),
            "QuickJS still fits into the time playback waits for the first address");
    }

    // In the background V8 needs longer than a press of the owner may wait: a program given up there costs a minute of QuickJS.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AProgramNobodyWaitsForHasThirtySecondsAlsoInARunningSandbox(bool runs)
    {
        if (runs)
            await _engine.RunAsync("p", CancellationToken.None);
        _evaluate = (_, token) => Stall(token);
        var running = _engine.RunAsync("for (;;) {}", CancellationToken.None, patient: true);

        _clock.Advance(SandboxScriptEngine.PatientBudget - TimeSpan.FromMilliseconds(1));
        Assert.That(running.IsCompleted, Is.False);
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.ThrowsAsync<TimeoutException>(() => running);
    }

    [Test]
    public async Task AProgramThatDoesNotHearTheDeadlineIsLeftBehind()
    {
        await _engine.RunAsync("p", CancellationToken.None);
        _evaluate = (_, _) => new TaskCompletionSource<string>().Task;
        var running = _engine.RunAsync("for (;;) {}", CancellationToken.None);

        _clock.Advance(SandboxScriptEngine.Budget);

        Assert.ThrowsAsync<TimeoutException>(() => running);
        Assert.That(_sandboxes.Single().Disposed, Is.True, "closing the sandbox ends the program");
    }

    [Test]
    public async Task AGivenUpExtractionEndsItsProgramButKeepsTheSandbox()
    {
        _evaluate = (_, token) => Stall(token);
        using var stop = new CancellationTokenSource();
        var running = _engine.RunAsync("for (;;) {}", stop.Token);

        await stop.CancelAsync();

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => running);
        await WaitUntil(() => _sandboxes.Single().Cancelled);
        Assert.That((_sandboxes.Single().Disposed, _engine.IsRunning), Is.EqualTo((false, true)));
        _evaluate = (_, _) => Task.FromResult("ok");
        Assert.That(await _engine.RunAsync("p", CancellationToken.None), Is.EqualTo("ok"));
        Assert.That(_connects, Is.EqualTo(1));
    }

    // As in the sandbox of the WebView, the programs share one isolate and an abort closes the isolate its program runs in. The abort of a
    // given-up program comes late here: the next program must not have the isolate before it, or the abort would end that one instead.
    [Test]
    public async Task AGivenUpProgramLetsGoOfItsIsolateBeforeTheNextProgramGetsIt()
    {
        var shared = new SharedIsolateSandbox();
        using var engine = new SandboxScriptEngine((_, _) => Task.FromResult<IScriptSandbox>(shared), _clock, NullLogger.Instance);
        using var stop = new CancellationTokenSource();
        var given = engine.RunAsync("hang", stop.Token);
        await WaitUntil(() => shared.Started.Count == 1);
        var next = engine.RunAsync("next", CancellationToken.None);

        var cancelling = Task.Run(stop.Cancel);
        await WaitUntil(() => shared.Aborting);
        await Task.Delay(200);
        Assert.That(shared.Started, Has.Count.EqualTo(1), "the next program waits until the given-up one has let go of the isolate");
        shared.AbortMay.Set();

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => given);
        Assert.That(await next.WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo("ran in 2"));
        Assert.That(shared.Closed, Is.EqualTo(new[] { 1 }));
        await cancelling.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task AGivenUpProgramThatDoesNotEndTakesItsSandboxWithIt()
    {
        _evaluate = (_, _) => new TaskCompletionSource<string>().Task;
        using var stop = new CancellationTokenSource();
        var given = _engine.RunAsync("for (;;) {}", stop.Token);
        await WaitUntil(() => _sandboxes.Count == 1 && _sandboxes[0].Scripts.Count == 1);

        await stop.CancelAsync();
        await Task.Delay(100);
        Assert.That(given.IsCompleted, Is.False, "the program has a moment to let go of its isolate");
        _clock.Advance(SandboxScriptEngine.Retire);
        await WaitUntil(() => given.IsCompleted);

        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => given);
        Assert.That((_sandboxes[0].Disposed, _engine.IsRunning, _engine.IsAvailable), Is.EqualTo((true, false, true)),
            "the next program gets a new sandbox, and a given-up program is no failure");
        _evaluate = (_, _) => Task.FromResult("ok");
        Assert.That(await _engine.RunAsync("p", CancellationToken.None), Is.EqualTo("ok"));
        Assert.That(_connects, Is.EqualTo(2));
    }

    [Test]
    public async Task AResultYtDlpRejectsCountsAsAFailureAndTheNextProgramGetsANewSandbox()
    {
        for (var i = 0; i < SandboxScriptEngine.FailuresInARow - 1; i++)
        {
            await _engine.RunAsync("p", CancellationToken.None);
            _engine.Reject();
            Assert.That((_sandboxes[^1].Disposed, _engine.IsRunning), Is.EqualTo((true, false)), "the next program gets a new sandbox");
        }

        await _engine.RunAsync("p", CancellationToken.None);
        _engine.Accept();
        _engine.Reject();
        Assert.That(_engine.IsAvailable, Is.True, "a result yt-dlp took starts the count again");
        for (var i = 0; i < SandboxScriptEngine.FailuresInARow - 1; i++)
        {
            await _engine.RunAsync("p", CancellationToken.None);
            _engine.Reject();
        }

        Assert.That((_engine.IsAvailable, _connects), Is.EqualTo((false, 5)), "an answer yt-dlp rejects is no success, however fast it came");
    }

    [Test]
    public async Task TheSandboxEndsAfterTwoMinutesWithoutAProgram()
    {
        await _engine.RunAsync("p", CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1.5));
        await _engine.RunAsync("p", CancellationToken.None);

        _clock.Advance(SandboxScriptEngine.Idle - TimeSpan.FromSeconds(1));
        Assert.That(_sandboxes.Single().Disposed, Is.False, "a program puts off the end");
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.That((_sandboxes.Single().Disposed, _engine.IsRunning, _engine.IsAvailable), Is.EqualTo((true, false, true)));
    }

    [Test]
    public async Task ShortMemoryEndsAWaitingSandboxAtOnceAndARunningOneAfterItsProgram()
    {
        await _engine.RunAsync("p", CancellationToken.None);
        _engine.Unload();
        Assert.That(_sandboxes[0].Disposed, Is.True);

        var answer = new TaskCompletionSource<string>();
        _evaluate = (_, _) => answer.Task;
        var running = _engine.RunAsync("p", CancellationToken.None);
        _engine.Unload();
        Assert.That(_sandboxes[1].Disposed, Is.False, "the challenge the owner waits for is solved");
        answer.SetResult("ok");

        Assert.That(await running, Is.EqualTo("ok"));
        Assert.That((_sandboxes[1].Disposed, _engine.IsRunning), Is.EqualTo((true, false)));
    }

    // A request to close that comes from another thread while a program lets go of the sandbox is not lost: the program has already decided
    // to keep the sandbox when the request comes.
    [TestCase(false, TestName = "ShortMemoryAtTheEndOfAProgramEndsTheSandbox")]
    [TestCase(true, TestName = "DisposingAtTheEndOfAProgramEndsTheSandbox")]
    public async Task ARequestToCloseAtTheEndOfAProgramIsCarriedOut(bool dispose)
    {
        Task? request = null;
        _engine.Handoff = () =>
        {
            _engine.Handoff = null;
            request = Task.Run(() =>
            {
                if (dispose)
                    _engine.Dispose();
                else
                    _engine.Unload();
            });
            // Long enough for the request to have been lost if it were not held back until the sandbox is free.
            request.Wait(TimeSpan.FromMilliseconds(200));
        };

        await _engine.RunAsync("p", CancellationToken.None);
        await request!.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That((_sandboxes.Single().Disposed, _engine.IsRunning), Is.EqualTo((true, false)));
        _clock.Advance(SandboxScriptEngine.Idle);
    }

    [Test]
    public async Task TheScriptEndsWithWhatTheProgramPrintedAndLeavesNothingForTheNextOne()
    {
        // As yt-dlp writes it: the solver, then one line with its JSON; the last line ends with a comment here.
        const string program = """
            let seen = typeof globalThis.seen;
            var jsc = function (input) { return { type: 'result', input: input }; };
            console.log(JSON.stringify(jsc({ n: ['a"b'] })));
            console.info('seen', seen) // the end
            """;
        var script = ScriptProgram.ReturningOutput(program);

        var results = await RunInV8Async(script, script);

        Assert.That(results, Is.EqualTo(new[]
        {
            "{\"type\":\"result\",\"input\":{\"n\":[\"a\\\"b\"]}}\nseen undefined",
            "{\"type\":\"result\",\"input\":{\"n\":[\"a\\\"b\"]}}\nseen undefined",
        }), "the second program in the same isolate declares its names again");
    }

    // The solver of yt-dlp clones the nodes of the player it takes apart, and an isolate has no function for that. A program in strict mode, or code
    // it makes with Function, does not see what the program declares in a block of its own.
    [Test]
    public async Task TheIsolateHasStructuredClone_ForAllTheCodeOfAProgram()
    {
        const string program = """
            (function () {
            'use strict';
            if (typeof structuredClone !== 'function') { function structuredClone() { return { a: [0] }; } }
            var node = { a: [1] }, copy = structuredClone(node);
            console.log(copy.a[0], copy !== node && copy.a !== node.a, Function('return structuredClone({ a: [2] }).a[0]')());
            })();
            """;
        var script = ScriptProgram.ReturningOutput(program);

        var results = await RunInV8Async(script, script);

        Assert.That(results, Is.EqualTo(new[] { "1 true 2", "1 true 2" }));
    }

    // The programs yt-dlp wrote for a real player of YouTube, with the answers QuickJS printed for them. The player is YouTube's code, so the
    // folder stays outside the repository; PM_JSC_FIXTURES names it.
    [Test]
    public async Task TheWrapperInV8AnswersARealPlayerAsQuickJSDoes()
    {
        var folder = Environment.GetEnvironmentVariable("PM_JSC_FIXTURES");
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            Assert.Ignore("PM_JSC_FIXTURES names no folder of captured programs.");
        var programs = Directory.GetFiles(folder!, "*.js");
        Assert.That(programs, Is.Not.Empty);

        foreach (var program in programs)
        {
            var quickJs = await File.ReadAllTextAsync(Path.ChangeExtension(program, ".quickjs.json"));
            var v8 = (await RunInV8Async(ScriptProgram.ReturningOutput(await File.ReadAllTextAsync(program)))).Single();
            Assert.That(Responses(v8), Is.EqualTo(Responses(quickJs)), Path.GetFileName(program));
        }
    }

    [Test]
    public async Task AProgramThatWritesToItsErrorOutputFailsLikeInARuntime()
    {
        var script = ScriptProgram.ReturningOutput("console.log('x');\nconsole.error('broken');");

        var results = await RunInV8Async(script);

        Assert.That(results.Single(), Is.EqualTo("threw: Error: broken"));
    }

    private TimeSpan? _lastConnectTimeout;
    private Action<TimeSpan>? _evaluateTimeout;

    private static async Task<string> Stall(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return "never";
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(10);
        Assert.That(condition(), Is.True);
    }

    // The answers to the challenges, as JSON: the reworked player in the output is left out.
    private static string Responses(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("responses").GetRawText();
    }

    private Task<IScriptSandbox> Connect(TimeSpan timeout, CancellationToken cancellationToken)
    {
        _connects++;
        _lastConnectTimeout = timeout;
        if (_connectFailure is { } failure)
            return Task.FromException<IScriptSandbox>(failure);
        if (_connecting is { } connecting)
            return connecting(cancellationToken);
        var sandbox = new FakeSandbox(this);
        _sandboxes.Add(sandbox);
        return Task.FromResult<IScriptSandbox>(sandbox);
    }

    // Evaluates the scripts one after another in one fresh V8 context of Node, which, like an isolate of the sandbox, prints nothing itself.
    private static async Task<string[]> RunInV8Async(params string[] scripts)
    {
        var root = Directory.CreateTempSubdirectory("pm-v8-").FullName;
        try
        {
            var driver = Path.Combine(root, "driver.js");
            await File.WriteAllTextAsync(driver, """
                const fs = require('fs');
                const vm = require('vm');
                const context = vm.createContext({});
                const results = process.argv.slice(2).map(file => {
                  try {
                    return vm.runInContext(fs.readFileSync(file, 'utf8'), context);
                  } catch (error) {
                    return 'threw: ' + String(error);
                  }
                });
                process.stdout.write(JSON.stringify(results));
                """);
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add(driver);
            for (var i = 0; i < scripts.Length; i++)
            {
                var file = Path.Combine(root, i + ".js");
                await File.WriteAllTextAsync(file, scripts[i]);
                info.ArgumentList.Add(file);
            }

            Process node;
            try
            {
                node = Process.Start(info) ?? throw new IOException("No Node.");
            }
            catch (Win32Exception)
            {
                Assert.Ignore("Node is not installed.");
                throw;
            }

            using (node)
            {
                var output = node.StandardOutput.ReadToEndAsync();
                var errors = node.StandardError.ReadToEndAsync();
                await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.That(node.ExitCode, Is.Zero, await errors);
                return JsonSerializer.Deserialize<string[]>(await output)!;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // One sandbox whose programs share the current isolate; an abort closes the isolate its program runs in, once AbortMay is set.
    private sealed class SharedIsolateSandbox : IScriptSandbox
    {
        private readonly Lock _lock = new();
        private int _isolate = 1;

        public ManualResetEventSlim AbortMay { get; } = new();

        public ConcurrentQueue<int> Started { get; } = new();

        public List<int> Closed { get; } = [];

        public bool Aborting { get; private set; }

        public Task<string> EvaluateAsync(string script, TimeSpan timeout, CancellationToken cancellationToken)
        {
            int isolate;
            lock (_lock)
                isolate = _isolate;
            Started.Enqueue(isolate);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Registered as the program is handed over, like the abort of the WebView sandbox, and let go of when the program ends.
            var abort = cancellationToken.Register(() =>
            {
                Aborting = true;
                AbortMay.Wait();
                lock (_lock)
                {
                    Closed.Add(isolate);
                    if (_isolate == isolate)
                        _isolate++;
                }

                done.TrySetException(new ScriptFailedException("IsolateTerminatedException: isolate closed"));
            });
            if (script != ScriptProgram.ReturningOutput("hang"))
                done.TrySetResult("ran in " + isolate);
            return Ended(done.Task, abort);
        }

        public void Dispose()
        {
        }

        private static async Task<string> Ended(Task<string> program, CancellationTokenRegistration abort)
        {
            try
            {
                return await program;
            }
            finally
            {
                await abort.DisposeAsync();
            }
        }
    }

    private sealed class FakeSandbox(ScriptEngineTests owner) : IScriptSandbox
    {
        public List<string> Scripts { get; } = [];

        public bool Disposed { get; private set; }

        public bool Cancelled { get; private set; }

        public async Task<string> EvaluateAsync(string script, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Scripts.Add(script);
            owner._evaluateTimeout?.Invoke(timeout);
            try
            {
                return await owner._evaluate(script, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }

        public void Dispose() => Disposed = true;
    }
}
