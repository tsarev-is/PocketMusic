using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// The diagnostic log after a crash: unhandled exceptions, earlier process exits and their traces.
/// </summary>
public sealed class CrashDiagnosticsTests
{
    private DirectoryInfo _root = null!;
    private string Logs => Path.Combine(_root.FullName, "logs");

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("pm-crash-");

    [TearDown]
    public void TearDown() => _root.Delete(recursive: true);

    [Test]
    public async Task AnUnhandledExceptionIsOnDiskWithTypeMessageStackAndThreadBeforeTheHandlerReturns()
    {
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        var reporter = new CrashReporter(provider);
        Exception? caught = null;
        var worker = new Thread(() =>
        {
            try { ThrowFromBackground(); }
            catch (Exception exception) { caught = exception; }
        }) { Name = "Analysis worker" };
        worker.Start();
        worker.Join();

        reporter.Report(caught!, "AppDomain", "Analysis worker", terminating: true);

        // No dispose and no wait: the process may end right after the handler.
        var text = File.ReadAllText(Path.Combine(Logs, "crash-0.log"));
        Assert.That(text, Does.Contain("System.InvalidOperationException").And.Contain("Decoder state broke")
            .And.Contain(nameof(ThrowFromBackground)).And.Contain("Analysis worker").And.Contain("unhandled_exception"));
        Assert.That(text, Does.Not.Contain("bearer-value"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromBackground() =>
        throw new InvalidOperationException("Decoder state broke. Authorization: Bearer bearer-value");

    [Test]
    public async Task AJavaCrashKeepsItsStackAndTheQueuedLogIsFlushedFirst()
    {
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        provider.CreateLogger("Test").LogInformation("Decoding file {FileId}.", 42);
        new CrashReporter(provider).Report("java.lang.IllegalStateException", "Codec released",
            "java.lang.IllegalStateException: Codec released\n\tat android.media.MediaCodec.native_dequeue(Native Method)",
            "Java", "pm-analysis", terminating: true);

        Assert.That(File.ReadAllText(Path.Combine(Logs, "pm-0.log")), Does.Contain("Decoding file 42"));
        Assert.That(File.ReadAllText(Path.Combine(Logs, "crash-0.log")), Does.Contain("MediaCodec.native_dequeue").And.Contain("pm-analysis"));
    }

    [Test]
    public async Task CrashFilesRotateAndTheWholeLogStaysWithinFourMegabytes()
    {
        Assert.That(FileLoggerProvider.FileCount * FileLoggerProvider.FileLimit
            + FileLoggerProvider.CrashFileCount * FileLoggerProvider.CrashFileLimit + 64 * 1024, Is.LessThanOrEqualTo(4 * 1024 * 1024));
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        var reporter = new CrashReporter(provider);
        var stack = new string('s', 40 * 1024);
        for (var index = 0; index < 40; index++)
            reporter.Report("System.Exception", "Crash " + index, stack, "AppDomain", "main", terminating: false);

        var files = new DirectoryInfo(Logs).GetFiles("crash-*.log");
        Assert.That(files, Has.Length.EqualTo(FileLoggerProvider.CrashFileCount));
        Assert.That(files.All(file => file.Length <= FileLoggerProvider.CrashFileLimit), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(Logs, "crash-0.log")), Does.Contain("Crash 39"));
        Assert.That(files.SelectMany(file => File.ReadLines(file.FullName)).Any(line => line.Contains(": Crash 0\"")), Is.False);

        var archive = new DiagnosticsArchive(provider, Path.Combine(_root.FullName, "export"));
        using var zip = ZipFile.OpenRead(await archive.BuildAsync(new("1", 1, 1, "17", 37, "Test", "Phone", [], null, null), scrub: true));
        Assert.That(zip.Entries.Select(entry => entry.FullName), Does.Contain("logs/crash-0.log").And.Contain("logs/crash-1.log"));
    }

    [Test]
    public async Task NewExitsAreLoggedOnceWithTheirTracesAndKeptNewestFirst()
    {
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        var log = new ProcessExitLog(Logs, provider, new Typed<ProcessExitLog>(provider.CreateLogger(nameof(ProcessExitLog))));
        var start = new DateTimeOffset(2026, 12, 11, 14, 7, 0, TimeSpan.Zero);
        var self = new ProcessExit(start, 1001, ProcessExit.ExitSelf, 255, null, 400_000, 720_000, 100);
        var signaled = new ProcessExit(start.AddMinutes(1), 1002, ProcessExit.Signaled, 6, null, 300_000, 500_000, 100);
        var native = new ProcessExit(start.AddMinutes(2), 1003, ProcessExit.CrashNative, 11, "crash", 300_000, 600_000, 100);
        var traces = 0;
        byte[]? Trace(ProcessExit exit)
        {
            traces++;
            return exit.Reason == ProcessExit.CrashNative ? Tombstone() : null;
        }

        Assert.That(log.Record([native, self, signaled], Trace), Is.EqualTo(new[] { self, signaled, native }));
        Assert.That(log.Record([native, self, signaled], Trace), Is.Empty);
        Assert.That(traces, Is.EqualTo(3));
        var later = new ProcessExit(start.AddMinutes(5), 1004, ProcessExit.Anr, 0, "Input dispatching timed out", 1, 1, 100);
        Assert.That(log.Record([later, native], _ => Encoding.UTF8.GetBytes("\"main\" prio=5 tid=1 Blocked\n  at Foo.bar")),
            Is.EqualTo(new[] { later }));

        var reopened = new ProcessExitLog(Logs, provider, NullLogger<ProcessExitLog>.Instance);
        Assert.That(reopened.Recent().Select(exit => exit.Pid), Is.EqualTo(new[] { 1004, 1003, 1002, 1001 }));
        Assert.That(reopened.Recent()[2].ReasonName, Is.EqualTo("SIGNALED"));

        // Each summary is on disk before its exit counts as recorded: no wait for the background writer.
        var crash = File.ReadAllText(Path.Combine(Logs, "crash-0.log"));
        Assert.That(crash, Does.Contain("EXIT_SELF").And.Contain("SIGNALED").And.Contain("CRASH_NATIVE").And.Contain("ANR"));
        Assert.That(crash.Split('\n').Count(line => line.Contains("Earlier process exit")), Is.EqualTo(4));
        Assert.That(crash, Does.Contain("pthread_mutex_lock called on a destroyed mutex").And.Contain("SIGABRT")
            .And.Contain("c2.android.mp3.decoder").And.Contain("Blocked"));
    }

    [Test]
    public async Task AnExitWhoseSummaryCannotBeWrittenIsRecordedAtTheNextStart()
    {
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        var start = new DateTimeOffset(2026, 12, 11, 14, 7, 0, TimeSpan.Zero);
        var first = new ProcessExit(start, 1001, ProcessExit.ExitSelf, 0, null, 1, 1, 100);
        var second = new ProcessExit(start.AddMinutes(1), 1002, ProcessExit.Signaled, 6, null, 1, 1, 100);
        // A folder where the crash file should be: the summary cannot be written.
        Directory.CreateDirectory(Path.Combine(Logs, "crash-0.log"));
        var log = new ProcessExitLog(Logs, provider, NullLogger<ProcessExitLog>.Instance);
        var changed = 0;
        log.Changed += () => changed++;

        Assert.That(log.Record([first, second], _ => null), Is.Empty);
        Assert.That(log.Recent(), Is.Empty);
        Assert.That(changed, Is.Zero);

        Directory.Delete(Path.Combine(Logs, "crash-0.log"));
        var next = new ProcessExitLog(Logs, provider, NullLogger<ProcessExitLog>.Instance);
        Assert.That(next.Record([first, second], _ => null), Is.EqualTo(new[] { first, second }));
        Assert.That(next.Recent().Select(exit => exit.Pid), Is.EqualTo(new[] { 1002, 1001 }));
        Assert.That(File.ReadAllText(Path.Combine(Logs, "crash-0.log")).Split('\n').Count(line => line.Contains("Earlier process exit")),
            Is.EqualTo(2));
    }

    [Test]
    public async Task CredentialsInStacksTracesAndExitDescriptionsNeverReachTheDiskOrTheArchive()
    {
        const string stored = "stored-secret-value";
        var privacy = new DiagnosticPrivacy(text => text.Replace(stored, "[скрыто]", StringComparison.Ordinal), _root.FullName);
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System, privacy: privacy);
        // A folded header: its continuation line carries the rest of the credential, then the stack frames follow.
        const string stack = "System.Net.Http.HttpRequestException: Bad response\nCookie: sid=first-part;\n  second=continuation-secret\n"
            + "   at PocketMusic.Core.Sources.Client.SendAsync()\n   at PocketMusic.Core.Sources.Client.RunAsync()\n"
            + "--- End of inner exception stack trace ---\n   at Frame.Last() token " + stored;
        new CrashReporter(provider).Report("System.Net.Http.HttpRequestException", "Authorization: Bearer message-secret", stack,
            "AppDomain", "worker", terminating: false);
        var log = new ProcessExitLog(Logs, provider, NullLogger<ProcessExitLog>.Instance);
        log.Record([new ProcessExit(DateTimeOffset.UnixEpoch.AddDays(1), 5, ProcessExit.Anr, 0,
            "ANR in com.pocketmusic, Authorization: Bearer description-secret " + stored, 1, 1, 100)],
            _ => Encoding.UTF8.GetBytes("\"main\" Blocked\nSet-Cookie: trace-secret=1\n  more=trace-continuation\n  at Foo.Bar(Foo.java:1)"));

        var archive = new DiagnosticsArchive(provider, Path.Combine(_root.FullName, "export"));
        using var zip = ZipFile.OpenRead(await archive.BuildAsync(new("1", 1, 1, "17", 37, "Test", "Phone", [], null, null), scrub: false));
        var exported = string.Concat(zip.Entries.Select(entry => new StreamReader(entry.Open()).ReadToEnd()));
        var disk = string.Concat(Directory.GetFiles(Logs).Select(File.ReadAllText));
        foreach (var text in new[] { disk, exported })
        {
            foreach (var secret in new[] { "first-part", "continuation-secret", "message-secret", "description-secret", stored,
                "trace-secret", "trace-continuation" })
                Assert.That(text, Does.Not.Contain(secret));
            Assert.That(text, Does.Contain("Client.SendAsync()").And.Contain("Client.RunAsync()").And.Contain("Frame.Last()")
                .And.Contain("Foo.Bar(Foo.java:1)"), "the stack frames after a header stay");
        }
        Assert.That(File.ReadAllText(Path.Combine(Logs, "exits.json")), Does.Not.Contain("description-secret").And.Not.Contain(stored));
    }

    [Test]
    public async Task AHugeNonAsciiCrashIsSplitIntoBoundedPartsThatKeepItsMetadata()
    {
        await using var provider = new FileLoggerProvider(Logs, TimeProvider.System);
        // Cyrillic escapes to six bytes per character in JSON: 60 000 characters are about 360 KB on disk.
        var stack = string.Concat(Enumerable.Range(0, 2000).Select(index => $"   в ЖурналСбоевДекодераЗвука{index:0000}\n"));
        stack = stack[..Math.Min(stack.Length, CrashReporter.StackLimit)];
        Assert.That(System.Text.Json.JsonEncodedText.Encode(stack).EncodedUtf8Bytes.Length, Is.GreaterThan(FileLoggerProvider.CrashFileLimit));
        new CrashReporter(provider).Report("Система.Сбой", new string('ж', 20_000), stack, "Java", "поток-1", terminating: false);

        var lines = File.ReadAllLines(Path.Combine(Logs, "crash-0.log")).Concat(
            File.Exists(Path.Combine(Logs, "crash-1.log")) ? File.ReadAllLines(Path.Combine(Logs, "crash-1.log")) : []).ToList();
        Assert.That(lines, Has.Count.GreaterThan(1), "the record is split, not dropped");
        Assert.That(lines.All(line => Encoding.UTF8.GetByteCount(line) + 1 <= FileLoggerProvider.CrashFileLimit), Is.True);
        var entries = lines.Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
            .OrderBy(entry => int.Parse(entry.GetProperty("props").GetProperty("Part").GetString()!.Split('/')[0])).ToList();
        foreach (var entry in entries)
        {
            var props = entry.GetProperty("props");
            Assert.That(props.GetProperty("ExceptionType").GetString(), Is.EqualTo("Система.Сбой"));
            Assert.That(props.GetProperty("Thread").GetString(), Is.EqualTo("поток-1"));
            Assert.That(entry.GetProperty("message").GetString(), Does.StartWith("Unhandled Система.Сбой on thread поток-1"));
        }
        Assert.That(string.Concat(entries.Select(entry => entry.GetProperty("props").GetProperty("Stack").GetString())), Is.EqualTo(stack));
        Assert.That(entries.Select(entry => entry.GetProperty("props").GetProperty("Part").GetString()).Last(),
            Is.EqualTo($"{entries.Count}/{entries.Count}"));
    }

    [Test]
    public async Task LogsLeftByAnOlderVersionAreTrimmedToTheBudget()
    {
        Directory.CreateDirectory(Logs);
        var line = new string('a', 1000) + "\n";
        foreach (var name in new[] { "pm-0.log", "pm-1.log", "pm-2.log", "pm-3.log", "pm-4.log" })
            File.WriteAllText(Path.Combine(Logs, name), string.Concat(Enumerable.Repeat(line, 1048)));
        File.WriteAllText(Path.Combine(Logs, "crash-0.log"), string.Concat(Enumerable.Repeat(line, 400)));

        await using (var provider = new FileLoggerProvider(Logs, TimeProvider.System))
        {
            new CrashReporter(provider).Report("System.Exception", "after the update", "stack", "AppDomain", "main", terminating: false);
            provider.CreateLogger("Test").LogInformation("First record after the update.");
            provider.Drain(TimeSpan.FromSeconds(5));
        }

        var files = new DirectoryInfo(Logs).GetFiles();
        Assert.That(files.Sum(file => file.Length), Is.LessThanOrEqualTo(4 * 1024 * 1024));
        Assert.That(files.Where(file => file.Name.StartsWith("pm-")).All(file => file.Length <= FileLoggerProvider.FileLimit), Is.True);
        Assert.That(files.Select(file => file.Name), Does.Not.Contain("pm-4.log"));
        Assert.That(File.ReadAllText(Path.Combine(Logs, "pm-0.log")), Does.StartWith("aaa").And.Contain("First record after the update."));
        Assert.That(File.ReadAllText(Path.Combine(Logs, "crash-0.log")), Does.Contain("after the update"));
    }

    [Test]
    public void ATombstoneCutInsideAFieldKeepsWhatCameBefore()
    {
        var whole = Tombstone();
        var cut = whole[..(whole.Length - 20)];
        Assert.That(TombstoneText.Format(whole), Does.Not.Contain("partial"));
        var text = ProcessExitLog.TraceText(ProcessExit.CrashNative, cut);
        Assert.That(text, Does.Contain("signal 6 (SIGABRT)").And.Contain("Abort message: 'FORTIFY")
            .And.Contain("--- tid: 1003, name: pocketmusic").And.Contain("[partial: the tombstone was cut"));
    }

    [Test]
    public void ATombstoneReadsAsText()
    {
        var text = TombstoneText.Format(Tombstone());
        Assert.That(text, Does.Contain("pid: 1003, tid: 1010, name: AsyncTask #2  >>> com.pocketmusic <<<"));
        Assert.That(text, Does.Contain("signal 6 (SIGABRT), code -1 (SI_QUEUE), fault addr --------"));
        Assert.That(text, Does.Contain("Abort message: 'FORTIFY: pthread_mutex_lock called on a destroyed mutex (0x7a)'"));
        Assert.That(text, Does.Contain("#00 pc 000000000005e3c4  /apex/com.android.runtime/lib64/bionic/libc.so (abort+164) (BuildId: abc)"));
        Assert.That(text, Does.Contain("--- tid: 1003, name: pocketmusic"));
        Assert.That(text, Does.Contain("I MediaCodec: [c2.android.mp3.decoder] created"));
        Assert.That(TombstoneText.Format("not a tombstone"u8.ToArray()), Is.Null);
        Assert.That(ProcessExitLog.TraceText(ProcessExit.CrashNative, [0xff, 0xff]), Does.StartWith("Unreadable tombstone"));
    }

    [Test]
    public void ARealTombstoneFromTheEmulatorReadsAsText()
    {
        // Android 16 emulator, the crash this change fixes: registers, memory maps and open files stripped to keep it small.
        var bytes = File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "diagnostics", "emulator-sigsegv.pb"));
        var text = ProcessExitLog.TraceText(ProcessExit.CrashNative, bytes);
        Assert.That(text, Does.Contain("pid: 3943, tid: 4000, name: .NET TP Worker  >>> com.pocketmusic <<<"));
        Assert.That(text, Does.Contain("signal 11 (SIGSEGV), code 1 (SEGV_MAPERR), fault addr 0x0000701cf8e0200d"));
        Assert.That(text, Does.Contain("libmonosgen-2.0.so (mono_runtime_invoke_checked+134)"));
        Assert.That(text, Does.Contain("--- tid: 3943, name: com.pocketmusic").And.Contain("--- log:"));
        Assert.That(text.Length, Is.LessThanOrEqualTo(ProcessExitLog.TraceLimit + 32));
    }

    [Test]
    public void ALongAnrTraceIsCut()
    {
        var text = ProcessExitLog.TraceText(ProcessExit.Anr, Encoding.UTF8.GetBytes(new string('x', 200_000)));
        Assert.That(text.Length, Is.LessThan(70 * 1024));
        Assert.That(text, Does.EndWith("[truncated]"));
    }

    /// <summary>
    /// A tombstone shaped like the one Android 17 writes for the FORTIFY abort on the owner's phone.
    /// </summary>
    internal static byte[] Tombstone()
    {
        var frame = new Proto().Varint(1, 0x5e3c4).Varint(2, 0x7f00_5e3c4).String(4, "abort").Varint(5, 164)
            .String(6, "/apex/com.android.runtime/lib64/bionic/libc.so").String(8, "abc");
        var crashing = new Proto().Varint(1, 1010).String(2, "AsyncTask #2").Message(4, frame);
        var main = new Proto().Varint(1, 1003).String(2, "pocketmusic").Message(4, frame);
        var signal = new Proto().Varint(1, 6).String(2, "SIGABRT").Varint(3, unchecked((ulong)-1L)).String(4, "SI_QUEUE");
        var line = new Proto().String(1, "12-11 14:07:01.100").Varint(2, 1003).Varint(3, 1010).Varint(4, 4)
            .String(5, "MediaCodec").String(6, "[c2.android.mp3.decoder] created");
        return new Proto()
            .Varint(1, 1)
            .String(2, "google/device/device:17/AAA/1:user/release-keys")
            .String(4, "2026-12-11 14:07:01.150")
            .Varint(5, 1003).Varint(6, 1010).Varint(7, 10200)
            .String(9, "com.pocketmusic")
            .Message(10, signal)
            .String(14, "FORTIFY: pthread_mutex_lock called on a destroyed mutex (0x7a)")
            .Message(16, new Proto().Varint(1, 1010).Message(2, crashing))
            .Message(16, new Proto().Varint(1, 1003).Message(2, main))
            .Message(17, new Proto().Varint(1, 0x1000).String(7, "/system/lib64/libc.so"))
            .Message(18, new Proto().String(1, "main").Message(2, line))
            .ToArray();
    }

    private sealed class Typed<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class Proto
    {
        private readonly MemoryStream _bytes = new();

        public Proto Varint(int field, ulong value)
        {
            Raw((ulong)field << 3);
            Raw(value);
            return this;
        }

        public Proto String(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

        public Proto Message(int field, Proto value) => Bytes(field, value.ToArray());

        public byte[] ToArray() => _bytes.ToArray();

        private Proto Bytes(int field, byte[] value)
        {
            Raw((ulong)field << 3 | 2);
            Raw((ulong)value.Length);
            _bytes.Write(value);
            return this;
        }

        private void Raw(ulong value)
        {
            while (value >= 0x80)
            {
                _bytes.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            _bytes.WriteByte((byte)value);
        }
    }
}
