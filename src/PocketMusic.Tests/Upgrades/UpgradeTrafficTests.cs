using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The traffic of the upgrades: what the phone counted goes to the day it arrived on, and the real yt-dlp against a local server stops at the
/// limit of the day and continues from the same place.
/// </summary>
public sealed class UpgradeTrafficTests
{
    private const long Mb = 1_000_000;

    [Test]
    public async Task BytesBeforeMidnightBelongToYesterday()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        // Kaliningrad: the day changes by the clock of the phone, not by UTC.
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test"));
        rig.Library.Time.SetUtcNow(new DateTimeOffset(2026, 3, 1, 21, 58, 0, TimeSpan.Zero));
        await using (var step = (await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None))!)
        {
            rig.Meter.Add(3 * Mb);
            await step.ObserveAsync();
            rig.Library.Time.SetUtcNow(new DateTimeOffset(2026, 3, 1, 22, 3, 0, TimeSpan.Zero));
            rig.Meter.Add(2 * Mb);
            await step.ObserveAsync();
            Assert.That(step.Remaining, Is.EqualTo(48 * Mb), "the new day has its own limit");
        }

        Assert.That(Days(rig), Is.EqualTo(new[] { ("2026-03-01", 3 * Mb), ("2026-03-02", 2 * Mb) }));
    }

    [Test]
    public async Task ARestartLeavesWhatTheDayHasLeft()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        // The process is killed in the middle of a step: what was counted so far is saved, the step never ends.
        var killed = (await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None))!;
        rig.Meter.Add(45 * Mb);
        Assert.That(await killed.ObserveAsync(), Is.True);

        rig.Build();
        await using var step = (await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None))!;

        Assert.That(step.Remaining, Is.EqualTo(5 * Mb));
    }

    [Test]
    public async Task AStepStopsWhenTheDayIsSpent_AndNoOtherBegins()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await using (var step = (await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None))!)
        {
            rig.Meter.Add(50 * Mb);
            Assert.That(await step.ObserveAsync(), Is.False);
            Assert.That((step.OverBudget, step.Token.IsCancellationRequested), Is.EqualTo((true, true)));
        }

        Assert.That(await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None), Is.Null);
        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        await using var next = await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None);
        Assert.That(next, Is.Not.Null);
    }

    [Test]
    public async Task TrafficOverAMeteredNetworkIsCountedApart()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        rig.Conditions.Metered = true;
        await using (var step = (await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None))!)
            rig.Meter.Add(Mb);

        Assert.That(await rig.Budget.TodayAsync(), Is.EqualTo(new UpgradeDay(0, Mb, Mb)));
    }

    [Test]
    public async Task WithoutTheCounterOfTheSystemNothingRuns()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        rig.Meter.Supported = false;

        Assert.That(await rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None), Is.Null);
    }

    // 15 MB left, the look said 20 MB: the download does not begin.
    [Test]
    public async Task ADeclaredSizeOverTheRestOfTheDayWaitsForTomorrow()
    {
        await using var rig = await ServerRig.CreateAsync(declareLength: true);
        rig.Upgrades.Source.Stream = _ => Stream(size: rig.Server.Content.Length);

        Assert.That(await rig.Upgrades.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(12)));

        Assert.That((rig.Server.Requests.Count, (await rig.Upgrades.UpgradeAsync()).State), Is.EqualTo((0, DownloadState.Queued)));
        Assert.That((await rig.Upgrades.Budget.TodayAsync()).Tracks, Is.Zero, "a download that did not begin takes no track of the day");
    }

    // The look did not know the size, the server declares it: yt-dlp leaves the file before its body.
    [Test]
    public async Task ASizeTheServerDeclaresOverTheRestIsNotDownloaded()
    {
        await using var rig = await ServerRig.CreateAsync(declareLength: true);
        rig.Upgrades.Source.Stream = _ => Stream(size: null);

        Assert.That(await rig.Upgrades.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(12)));

        var job = await rig.Upgrades.UpgradeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(rig.Upgrades.H.Files.SizeOf(rig.Upgrades.H.StagingOf(job.Id)), Is.Zero);
            Assert.That(rig.Server.Requests, Is.Not.Empty);
        });
        Assert.That((await rig.Upgrades.Budget.TodayAsync()).Tracks, Is.Zero, "a file the server refused before its first byte takes no track of the day");
    }

    // 15 MB left and no Content-Length: stopped by 16 MB, the bytes stay, the next day goes on from the same place.
    [Test]
    public async Task AnUnknownSizeStopsAtTheLimit_AndContinuesTheNextDay()
    {
        await using var rig = await ServerRig.CreateAsync(declareLength: false);
        rig.Upgrades.Source.Stream = _ => Stream(size: null);
        var before = rig.Upgrades.Meter.TotalBytes!.Value;

        Assert.That(await rig.Upgrades.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(12)));

        var job = await rig.Upgrades.UpgradeAsync();
        var spent = rig.Upgrades.Meter.TotalBytes!.Value - before;
        var counted = (await rig.Upgrades.Budget.TodayAsync()).Bytes - 35 * Mb;
        var partial = rig.Upgrades.H.Files.SizeOf(rig.Upgrades.H.StagingOf(job.Id));
        TestContext.Out.WriteLine($"spent {spent}, counted {counted}, kept {partial}");
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(spent, Is.InRange(14 * Mb, 16 * Mb), "no more than 1 MB over the limit");
            Assert.That(counted, Is.EqualTo(spent).Within(1).Percent, "the day has what the phone counted");
            Assert.That(partial, Is.GreaterThan(10 * Mb), "the bytes stay");
        });

        rig.Upgrades.Library.Time.Advance(TimeSpan.FromHours(12));
        var served = rig.Server.Requests.Count;
        Assert.That(await rig.Upgrades.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Server.Requests.Skip(served), Does.Contain(partial), "yt-dlp asks for the rest only");
            Assert.That(rig.Upgrades.Item(rig.Track), Is.EqualTo(("done", "applied")));
            Assert.That(rig.Upgrades.Library.Read(c => c.Scalar<long>("SELECT size FROM file WHERE id = @f", ("@f", rig.Upgrades.PrimaryFile(rig.Track)))),
                Is.EqualTo(rig.Server.Content.Length), "the file is whole");
        });
        var today = await rig.Upgrades.Budget.TodayAsync();
        Assert.That(today.Tracks, Is.Zero, "the track was taken yesterday");
        Assert.That(today.Bytes, Is.InRange(rig.Server.Content.Length - partial, rig.Server.Content.Length - partial + Mb));
    }

    // The real process reports the 429 and the wait of the source; the pilot waits that long, not its own day.
    [TestCase("172800")]
    [TestCase("date")]
    public async Task TheSourceAsksToWaitTwoDays_ThePilotWaitsThemAll(string header)
    {
        await using var rig = await ServerRig.CreateAsync(declareLength: true, probe: true);
        rig.Server.RetryAfter = header == "date" ? DateTimeOffset.UtcNow.AddDays(2).ToString("R", CultureInfo.InvariantCulture) : header;

        var next = await rig.Upgrades.Work.RunAsync(CancellationToken.None);

        Assert.That(next!.Value.TotalHours, Is.EqualTo(48).Within(0.1));
        Assert.That((rig.Server.Requests.Count, rig.Upgrades.Item(rig.Track).State), Is.EqualTo((1, "pending")), "one request, no attempt is spent");
        Assert.That(rig.Upgrades.Library.Count("SELECT sum(attempts) FROM upgrade_pilot_track"), Is.Zero);
    }

    private static ProbedStream Stream(long? size) => UpgradeRig.Opus(size);

    private static List<(string, long)> Days(UpgradeRig rig) => rig.Library.Read(c => c.Query(
        "SELECT day_local, bytes_total FROM upgrade_budget ORDER BY day_local", r => (r.GetString(0), r.GetInt64(1))));

    /// <summary>
    /// The pilot with one track, 15 MB left today, the real executor and the real yt-dlp, whose addresses lead to a local server.
    /// </summary>
    private sealed class ServerRig : IAsyncDisposable
    {
        private ServerRig(UpgradeRig upgrades, LocalServer server, long track)
        {
            Upgrades = upgrades;
            Server = server;
            Track = track;
        }

        public UpgradeRig Upgrades { get; }

        public LocalServer Server { get; }

        public long Track { get; }

        public static async Task<ServerRig> CreateAsync(bool declareLength, bool probe = false)
        {
            if (!LocalYtDlp.IsInstalled)
                Assert.Ignore("python3 with yt-dlp is not installed on this computer.");
            var rig = await UpgradeRig.CreateAsync();
            var server = new LocalServer(rig.Meter, declareLength);
            var runtime = new LocalYtDlp(server.Address);
            rig.Probe = probe ? new UpgradeProbe(runtime, rig.H.Safety.Directories, NullLogger<UpgradeProbe>.Instance) : null;
            rig.Build(engine: new YtDlpDownloadEngine(runtime, NullLogger<YtDlpDownloadEngine>.Instance));
            var track = await rig.PublishAsync("Кукушка", "video000001");
            await rig.StartAsync(track);
            await rig.SpendAsync(0, 35 * Mb);
            return new ServerRig(rig, server, track);
        }

        public async ValueTask DisposeAsync()
        {
            Server.Dispose();
            await Upgrades.DisposeAsync();
        }
    }

    /// <summary>
    /// The yt-dlp of the computer in place of the phone's, started by the command of the app with the same arguments; the address of the source
    /// becomes the local server's.
    /// </summary>
    private sealed class LocalYtDlp(string address) : IExtractorRuntime
    {
        public ExtractorVersion ActiveVersion { get; } = new("local", "local", true);

        public ExtractorStatus Status => throw new NotSupportedException();

        public event EventHandler? StatusChanged { add { } remove { } }

        private static readonly Lazy<bool> Installed = new(() =>
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo("python3", ["-P", "-s", "-c", "import yt_dlp"])
                    { RedirectStandardError = true, RedirectStandardOutput = true })!;
                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        });

        public static bool IsInstalled => Installed.Value;

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<ExtractorVersion> PinActiveVersionAsync(Func<ExtractorVersion, CancellationToken, Task> persist,
            CancellationToken cancellationToken = default)
        {
            await persist(ActiveVersion, cancellationToken);
            return ActiveVersion;
        }

        public async IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider, IReadOnlyList<string> args,
            string stagingDir, string version, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Assert.That((operation!.Operation, provider), Is.EqualTo((OutboundOperation.QualityUpgrade, OutboundProvider.YouTubeMusic)));
            var home = Path.Combine(stagingDir, "..", "home");
            var command = ExtractorCommand.Create(home, home, home, stagingDir, home, compiled: true, ["--proxy", "", .. args.SkipLast(1), address]);
            var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = stagingDir };
            foreach (var argument in command.Arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var lines = Channel.CreateUnbounded<ExtractorLine>();
            var reading = Task.WhenAll(ReadAsync(process.StandardOutput, ExtractorStream.Stdout), ReadAsync(process.StandardError, ExtractorStream.Stderr))
                .ContinueWith(_ => lines.Writer.TryComplete(), TaskScheduler.Default);
            try
            {
                await foreach (var line in lines.Reader.ReadAllAsync(cancellationToken))
                    yield return line;
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0)
                    throw new ExtractorProcessException(process.ExitCode);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
                await reading;
            }

            async Task ReadAsync(StreamReader reader, ExtractorStream stream)
            {
                while (await reader.ReadLineAsync(CancellationToken.None) is { } text)
                    await lines.Writer.WriteAsync(new ExtractorLine(stream, text), CancellationToken.None);
            }
        }

        public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void SetChannel(ExtractorChannel channel) => throw new NotSupportedException();

        public void SetAutomaticUpdates(bool enabled) => throw new NotSupportedException();
    }

    /// <summary>
    /// Serves one audio file of 20 MB, with or without its length, and counts every byte on the wire like the counter of the phone.
    /// </summary>
    private sealed class LocalServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly FakeTrafficMeter _meter;
        private readonly bool _declareLength;

        public LocalServer(FakeTrafficMeter meter, bool declareLength)
        {
            _meter = meter;
            _declareLength = declareLength;
            Content = LongWebm(20 * Mb);
            _listener.Start();
            _ = AcceptAsync();
        }

        public byte[] Content { get; }

        /// <summary>
        /// The first byte each request asked for.
        /// </summary>
        public ConcurrentQueue<long> Requests { get; } = new();

        /// <summary>
        /// Refuses every request with 429 and this wait.
        /// </summary>
        public string? RetryAfter { get; set; }

        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/track.webm";

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Dispose();
            _stop.Dispose();
        }

        // A real WebM made 20 MB long by a Void element at the end of its segment, whose eight-byte size grows with it.
        private static byte[] LongWebm(long length)
        {
            var fixture = File.ReadAllBytes(AudioFiles.Fixture(DownloadContainerTests.CuedWebm));
            var content = new byte[length];
            fixture.CopyTo(content, 0);
            var segment = content.AsSpan().IndexOf((byte[])[0x18, 0x53, 0x80, 0x67]) + 4;
            Assert.That(content[segment], Is.EqualTo(1), "the size of the segment takes eight bytes");
            WriteSize(segment, length - segment - 8);
            content[fixture.Length] = 0xEC;
            WriteSize(fixture.Length + 1, length - fixture.Length - 9);
            return content;

            void WriteSize(int at, long size) => BinaryPrimitives.WriteInt64BigEndian(content.AsSpan(at), size | 1L << 56);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.SendBufferSize = 64 * 1024;
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                            return;
                        _meter.Add(read);
                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var request = head.ToString();
                    var range = request.Split("\r\n").FirstOrDefault(line => line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
                    var from = range is null ? 0 : long.Parse(range[13..range.IndexOf('-', 13)], CultureInfo.InvariantCulture);
                    Requests.Enqueue(from);
                    if (RetryAfter is { } wait)
                    {
                        await SendAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 429 Too Many Requests\r\nRetry-After: {wait}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        return;
                    }

                    var answer = new StringBuilder(range is null ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 206 Partial Content\r\n")
                        // The type names the format of the stream to the generic extractor.
                        .Append("Content-Type: audio/251\r\nAccept-Ranges: bytes\r\nConnection: close\r\n");
                    if (range is not null)
                        answer.Append(CultureInfo.InvariantCulture, $"Content-Range: bytes {from}-{Content.Length - 1}/{(_declareLength ? Content.Length : "*")}\r\n");
                    if (_declareLength)
                        answer.Append(CultureInfo.InvariantCulture, $"Content-Length: {Content.Length - from}\r\n");
                    await SendAsync(Encoding.ASCII.GetBytes(answer.Append("\r\n").ToString()));
                    if (request.StartsWith("HEAD", StringComparison.Ordinal))
                        return;
                    for (var at = from; at < Content.Length; at += 32 * 1024)
                        await SendAsync(Content.AsMemory((int)at, (int)Math.Min(32 * 1024, Content.Length - at)));

                    async Task SendAsync(ReadOnlyMemory<byte> bytes)
                    {
                        await stream.WriteAsync(bytes, _stop.Token);
                        _meter.Add(bytes.Length);
                    }
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
                {
                }
            }
        }
    }
}
