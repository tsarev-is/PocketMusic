using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Tests.Extractor;

/// <summary>
/// The resident extractor: one Python with yt-dlp imported runs the extractions the owner waits for one
/// after another; a cancelled one ends its process, and the process ends after two minutes without a command or when memory is short.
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

    private static string Staging(string name) => Path.Combine(Path.GetTempPath(), "pm-resident-staging", name);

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

    // A stand-in of yt-dlp with what the server script uses: the class whose requests it observes, the error of the network and main.
    private static void WriteStandIn(string modules)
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
                if '--fail' in args:
                    print('ERROR: failed', file=sys.stderr)
                    sys.exit(1)
                print('pid=%d cwd=%s args=%s' % (os.getpid(), os.path.basename(os.getcwd()), ' '.join(args)))
                sys.exit(0)
            """);
        File.WriteAllText(Path.Combine(package, "networking", "__init__.py"), "");
        File.WriteAllText(Path.Combine(package, "networking", "exceptions.py"), "class HTTPError(Exception):\n    pass\n");
    }

    private sealed record Sent(string[] Args, string Cwd);

    private sealed class FakeProcess(ResidentExtractorTests owner, Action<string> onLine, Action onExit) : IResidentProcess
    {
        private bool _exited;

        public List<Sent> Commands { get; } = [];

        public bool Killed { get; private set; }

        public void Send(string line)
        {
            if (Killed || _exited)
                throw new IOException("Broken pipe.");
            using var json = JsonDocument.Parse(line);
            var args = json.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
            Commands.Add(new Sent(args, json.RootElement.GetProperty("cwd").GetString()!));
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
