using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Worker;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Worker;

/// <summary>
/// The worker process: the library is the same with it, without it and when it dies, and it does not outlive its work.
/// </summary>
public sealed class RemoteFileFactsTests
{
    private FakeTimeProvider _time = null!;
    private TestLog _log = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp() => (_time, _log) = (new FakeTimeProvider(TempLibrary.Start), new TestLog());

    [OneTimeSetUp]
    public void FindTheFile() => _file = AudioFiles.Fixture("id3v23-utf16.mp3");

    [TestCase(new int[0], 1)]
    [TestCase(new[] { 5 }, 2)]
    [TestCase(new[] { 1, 40 }, 3)]
    [TestCase(new[] { 3, 1, 25 }, 3)]
    public async Task AScanGivesTheSameLibrary_WhateverHappensToTheWorker(int[] deaths, int starts)
    {
        var direct = await ScanAsync(null);
        var worker = new WorkerProcess(deaths);
        var remote = await ScanAsync(worker);

        Assert.Multiple(() =>
        {
            Assert.That(direct.Count(row => row.StartsWith("file|", StringComparison.Ordinal)), Is.EqualTo(3 * 19));
            Assert.That(remote, Is.EqualTo(direct));
            Assert.That(worker.Starts, Is.EqualTo(starts));
        });
    }

    [Test]
    public void EveryFieldOfTheTagsArrives()
    {
        var full = new TagSnapshot();
        var number = 1;
        foreach (var property in typeof(TagSnapshot).GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic).Where(p => p.CanWrite))
        {
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            number++;
            property.SetValue(full, type switch
            {
                _ when type == typeof(string) => property.Name + " \u0451",
                _ when type == typeof(int) => number,
                _ when type == typeof(long) => 1L << 40,
                _ when type == typeof(double) => 1.0 / number,
                _ when type == typeof(bool) => true,
                _ when type == typeof(IReadOnlyList<string>) => new[] { property.Name, "\u0001\"" },
                _ when type == typeof(IReadOnlyList<CreditedArtist>) => new[] { new CreditedArtist(property.Name), new CreditedArtist("B", "id") },
                _ when type == typeof(ArtworkFacts) => new ArtworkFacts("sha", "image/png", 3, null),
                _ when type == typeof(LyricsText) => new LyricsText("plain", "[00:01.00]synced"),
                _ => throw new NotSupportedException($"{property.Name}: a new type has to cross to the worker and back"),
            });
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(full, WorkerJson.Default.TagSnapshot);
        var back = JsonSerializer.Deserialize(bytes, WorkerJson.Default.TagSnapshot)!;
        var empty = JsonSerializer.Deserialize("{}"u8, WorkerJson.Default.TagSnapshot);

        Assert.That(back, Is.EqualTo(full).UsingPropertiesComparer());
        Assert.That((back.ArtistMbidField, back.AlbumArtistMbidField), Is.EqualTo((full.ArtistMbidField, full.AlbumArtistMbidField)));
        Assert.That(empty, Is.Not.Null);
    }

    [Test]
    public void EveryRequestIsAnsweredByTheWorker()
    {
        var worker = new WorkerProcess();
        // This process could not open the file: whatever is right came from the other one.
        using var client = new WorkerClient(worker, _log, _time);
        var facts = new RemoteFileFacts(client, new Shut(), _log);
        var here = new LocalFileFacts(new LocalFileSystem(), _log);

        var sniff = facts.Sniff(_file);
        var tags = facts.Read(_file, sniff, withArtwork: true);
        Assert.Multiple(() =>
        {
            Assert.That(sniff, Is.EqualTo(here.Sniff(_file)));
            Assert.That(tags, Is.EqualTo(here.Read(_file, sniff, withArtwork: true)).UsingPropertiesComparer());
            Assert.That(facts.Hash(_file, CancellationToken.None), Is.EqualTo(new LocalFileSystem().ComputeSha256(_file)).And.EqualTo(here.Hash(_file, CancellationToken.None)));
            Assert.That(facts.ReadPicture(_file, tags.Artwork!.Sha256), Is.EqualTo(here.ReadPicture(_file, tags.Artwork.Sha256)).And.Not.Empty);
            Assert.That(facts.ReadLegacyFields(AudioFiles.Fixture("cp1251-id3v23.mp3")), Is.EqualTo(here.ReadLegacyFields(AudioFiles.Fixture("cp1251-id3v23.mp3"))).And.Not.Empty);
            Assert.That(facts.ReadLyrics(_file).Readable, Is.True);
            Assert.That(worker.Starts, Is.EqualTo(1));
        });
    }

    [Test]
    public void AFileTheWorkerCannotOpen_IsReadHere()
    {
        using var client = new WorkerClient(new InThisProcess(new Shut()), _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);

        var sniff = facts.Sniff(_file);

        Assert.Multiple(() =>
        {
            Assert.That(sniff.Status, Is.EqualTo(SniffStatus.Supported));
            Assert.That(facts.Read(_file, sniff, withArtwork: false).Title, Is.Not.Null);
            Assert.That(facts.ReadLyrics(_file).Readable, Is.True);
            Assert.That(facts.Hash(_file, CancellationToken.None), Has.Length.EqualTo(64));
            Assert.That(Assert.Throws<FileNotFoundException>(() => facts.Hash(_file + ".gone", CancellationToken.None)), Is.Not.Null, "the error is the one of this process");
            Assert.That(facts.Sniff(_file + ".gone").IoError, Is.True);
        });
    }

    [Test]
    public void ThreeLossesTurnTheWorkerOff_AndEveryFileIsStillRead()
    {
        var worker = new WorkerProcess(1, 1, 1, 1, 1);
        using var client = new WorkerClient(worker, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);

        var read = Enumerable.Range(0, 5).Select(_ => facts.Sniff(_file).Status).ToList();

        Assert.That(read, Is.All.EqualTo(SniffStatus.Supported));
        Assert.That(worker.Starts, Is.EqualTo(3));
        Assert.That(_log.Entries.Count(entry => entry.Message.Contains("off until", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public void LossesFarApart_DoNotTurnTheWorkerOff()
    {
        var worker = new WorkerProcess(1, 1, 1, 1);
        using var client = new WorkerClient(worker, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);
        for (var i = 0; i < 2; i++)
        {
            facts.Sniff(_file);
            _time.Advance(TimeSpan.FromMinutes(11));
        }

        facts.Sniff(_file);

        Assert.That(worker.Starts, Is.EqualTo(5));
    }

    [Test]
    public void AWorkerThatDoesNotStart_CostsNoFile()
    {
        var launcher = new Broken(() => null);
        using var client = new WorkerClient(launcher, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);

        var read = Enumerable.Range(0, 5).Select(_ => facts.Sniff(_file).Status).ToList();

        Assert.That(read, Is.All.EqualTo(SniffStatus.Supported));
        Assert.That(launcher.Starts, Is.EqualTo(3));
    }

    [Test]
    public void AWorkerThatSaysNothing_IsGivenUp()
    {
        var others = new List<Socket>();
        var launcher = new Broken(() =>
        {
            var (here, there) = Pair();
            others.Add(there);
            return new NetworkStream(here, ownsSocket: true);
        });
        using var client = new WorkerClient(launcher, _log, _time) { AnswerLimit = TimeSpan.FromMilliseconds(100) };
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);

        Assert.That(facts.Sniff(_file).Status, Is.EqualTo(SniffStatus.Supported));
        Assert.That(launcher.Starts, Is.EqualTo(1));
        others.ForEach(socket => socket.Dispose());
    }

    [Test]
    public void AnIdleWorkerEnds_AndTheNextRequestStartsAnother()
    {
        var worker = new WorkerProcess();
        using var client = new WorkerClient(worker, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);
        for (var i = 1; i <= 4; i++)
        {
            facts.Sniff(_file);
            _time.Advance(WorkerClient.IdleTime - TimeSpan.FromSeconds(1));
            facts.Sniff(_file);
            Assert.That(worker.Starts, Is.EqualTo(i), "it stays while it is asked");
            _time.Advance(WorkerClient.IdleTime);
            Assert.That(worker.WaitForEnd(TimeSpan.FromSeconds(20)), Is.True, "the worker ends when the app is gone");
        }

        Assert.That(facts.Sniff(_file).Status, Is.EqualTo(SniffStatus.Supported), "the end of an idle worker is no loss");
        Assert.That(worker.Starts, Is.EqualTo(5));
    }

    [Test]
    public void AnIdleWorkerTheSystemTook_IsNoLoss()
    {
        var worker = new WorkerProcess();
        using var client = new WorkerClient(worker, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);
        for (var i = 1; i <= 5; i++)
        {
            facts.Sniff(_file);
            Assert.That(worker.Starts, Is.EqualTo(i));
            using var process = Process.GetProcessById(worker.Ids[^1]);
            process.Kill();
            process.WaitForExit();
            Thread.Sleep(50);
        }

        Assert.That(_log.Entries.Where(entry => entry.Level == LogLevel.Warning), Is.Empty);
    }

    [Test]
    public void ACancelledRequest_FreesTheCallerAndTheWorker()
    {
        var big = Path.Combine(Path.GetTempPath(), "pm-big-" + Guid.NewGuid().ToString("N"));
        using (var stream = File.Create(big))
        {
            // Nothing is written: the file takes no room, and its hash takes many seconds.
            stream.SetLength(32L << 30);
        }

        try
        {
            var launcher = new InThisProcess(new LocalFileSystem());
            using var client = new WorkerClient(launcher, _log, _time);
            var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);
            using var stop = new CancellationTokenSource(300);
            var started = Stopwatch.GetTimestamp();

            Assert.That(() => facts.Hash(big, stop.Token), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(() => launcher.Host!.Running, Is.Zero.After(3000, 20));
            Assert.That(Stopwatch.GetElapsedTime(started), Is.LessThan(TimeSpan.FromSeconds(4)));
            Assert.That(facts.Sniff(_file).Status, Is.EqualTo(SniffStatus.Supported));
            Assert.That(launcher.Starts, Is.EqualTo(1), "the worker goes on");
        }
        finally
        {
            File.Delete(big);
        }
    }

    [Test]
    public void TheThreadOfTheInterfaceAndACover_DoNotWaitForAStart()
    {
        var launcher = new Broken(() => null);
        using var client = new WorkerClient(launcher, _log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), _log);
        var here = new LocalFileFacts(new LocalFileSystem(), NullLoggerFactory.Instance);

        Assert.That(facts.ReadPicture(_file, here.Read(_file, here.Sniff(_file), true).Artwork!.Sha256), Is.Not.Empty);
        launcher.MayWait = false;
        Assert.That(facts.Sniff(_file).Status, Is.EqualTo(SniffStatus.Supported));
        Assert.That(launcher.Starts, Is.Zero);
    }

    [Test]
    public void ALineOfTheWorker_ReachesTheLogWithItsPathApart()
    {
        var log = new TestLog();
        using var client = new WorkerClient(new WorkerProcess(), log, _time);
        var facts = new RemoteFileFacts(client, new LocalFileSystem(), log);
        var file = AudioFiles.Fixture("broken-tags.mp3");

        var tags = facts.Read(file, ContainerSniffer.Sniff(file), withArtwork: true);

        Assert.That(tags.ProblemCode, Is.EqualTo(LibraryCodes.TagsUnreadable));
        Assert.That(log.Entries.Single(), Has.Property(nameof(LogEntry.Path)).EqualTo(file).And.Property(nameof(LogEntry.Code)).EqualTo(LibraryCodes.TagsUnreadable)
            .And.Property(nameof(LogEntry.Level)).EqualTo(LogLevel.Warning));
    }

    private async Task<List<string>> ScanAsync(WorkerProcess? worker)
    {
        await using var library = await TempLibrary.CreateAsync(facts: worker is null ? null : lib => new RemoteFileFacts(new WorkerClient(worker, lib.Log, lib.Time), new LocalFileSystem(), lib.Log));
        var fixtures = Directory.EnumerateFiles(Path.GetDirectoryName(_file)!).Order(StringComparer.Ordinal).ToList();
        fixtures = [.. fixtures, .. fixtures, .. fixtures];
        for (var i = 0; i < fixtures.Count; i++)
        {
            var target = library.Lib($"Artist {i % 4}", $"Album {i % 7}", $"{i:00} {Path.GetFileName(fixtures[i])}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(fixtures[i], target);
            File.SetLastWriteTimeUtc(target, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i));
        }

        await library.ScanAsync();
        // The second pass finds what the first one left aside.
        await library.ScanAsync();
        using (var indexer = new LyricsIndexer(library.Writer, library.Events, new LyricsTagReader(library.Log.For<LyricsTagReader>(), new LocalFileSystem(), library.Facts),
            new LyricsRepository(library.Database), library.Time, NullLogger<LyricsIndexer>.Instance))
        {
            await indexer.RunAsync();
        }

        return library.Read(connection =>
        {
            var rows = new List<string>();
            foreach (var table in Names("SELECT name FROM sqlite_master WHERE type = 'table' AND sql NOT LIKE '%VIRTUAL%' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'search%' ORDER BY name"))
            {
                rows.AddRange(Names($"SELECT * FROM \"{table}\"").Select(row => table + "|" + row.Replace(library.Root, "", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
            }

            return rows;

            List<string> Names(string sql)
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                using var reader = command.ExecuteReader();
                var found = new List<string>();
                while (reader.Read())
                {
                    found.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes) : reader.GetValue(i))));
                }

                return found;
            }
        });
    }

    private static (Socket Here, Socket There) Pair()
    {
        var address = Path.Combine(Path.GetTempPath(), "pm-w-" + Guid.NewGuid().ToString("N")[..12]);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(address));
        listener.Listen(1);
        var here = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        here.Connect(new UnixDomainSocketEndPoint(address));
        var there = listener.Accept();
        File.Delete(address);
        return (here, there);
    }

    private sealed class Broken(Func<Stream?> start) : IWorkerLauncher
    {
        public bool MayWait { get; set; } = true;

        public int Starts { get; private set; }

        public Stream? Start()
        {
            Starts++;
            return start();
        }

        public void Stop()
        {
        }

        public bool WaitForEnd(TimeSpan limit) => true;
    }

    // The host with a file system of the test.
    private sealed class InThisProcess(IPublishFileSystem files) : IWorkerLauncher
    {
        public int Starts { get; private set; }

        public WorkerHost? Host { get; private set; }

        public Stream? Start()
        {
            Starts++;
            var (here, there) = Pair();
            var host = Host = new WorkerHost(new NetworkStream(there, ownsSocket: true), files);
            new Thread(host.Run) { IsBackground = true }.Start();
            return new NetworkStream(here, ownsSocket: true);
        }

        public void Stop()
        {
        }

        public bool WaitForEnd(TimeSpan limit) => true;
    }

    private sealed class Shut : LocalFileSystem
    {
        public override FileStream OpenRead(string path) => throw new UnauthorizedAccessException("Not from here.");
    }
}
