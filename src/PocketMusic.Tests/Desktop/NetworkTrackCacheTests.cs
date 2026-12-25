using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Desktop.Playback;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The streams of the tracks outside the collection on the desktop: what the player reads, and what stays on the disk.
/// </summary>
public sealed class NetworkTrackCacheTests
{
    private const string Id = "YouTubeMusic:abc";

    private string _folder = null!;
    private FakeTrackStreams _streams = null!;
    private List<NetworkTrackCache> _caches = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("pm-tracks-").FullName;
        _streams = new();
        _caches = [];
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var cache in _caches)
            cache.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public void ATrackThatPlayedToItsEnd_IsWhole_AndPlaysAgainWithoutTheNetwork()
    {
        var cache = Cache();
        Assert.That(Play(cache, Id), Is.EqualTo(_streams.Sound));
        Assert.That(cache.IsWhole(Id), Is.True);
        Assert.That(cache.Whole(), Is.EquivalentTo(new[] { Id }));
        Assert.That(_streams.First, Is.EqualTo(1));
        cache.Dispose();

        var later = Cache();
        Assert.That(later.IsWhole(Id), Is.True);
        Assert.That(later.Size(), Is.EqualTo(_streams.Sound.Length));
        Assert.That(Play(later, Id), Is.EqualTo(_streams.Sound));
        Assert.That(_streams.Asked, Is.EqualTo(new[] { 0L }), "the second time everything is here");
    }

    [Test]
    public void FilesOfSomebodyElse_StayInTheFolder_AndLeftoversGo()
    {
        var cache = Cache();
        Play(cache, Id);
        cache.Dispose();
        var folder = Path.GetDirectoryName(Directory.EnumerateFiles(_folder, "*" + TrackFile.MapEnding, SearchOption.AllDirectories).Single())!;
        var foreign = new[] { "cover.jpg", "list.map", "my-notes.data" }.Select(name => Path.Combine(folder, name)).ToArray();
        var left = Path.Combine(folder, TrackFile.NameOf("yt:gone") + "-1.data");
        foreach (var file in foreign.Append(left))
            File.WriteAllText(file, "x");

        Assert.That(Cache().IsWhole(Id), Is.True);

        Assert.That(foreign.All(File.Exists), Is.True);
        Assert.That(File.Exists(left), Is.False);
    }

    [Test]
    public async Task ASeek_AsksFromThere_AndAPartIsNeverTakenForTheWhole()
    {
        var cache = Cache();
        using (var source = cache.Open(Id))
        {
            Assert.That(source.Open(), Is.True);
            Assert.That(source.Length, Is.EqualTo(_streams.Sound.Length));
            Assert.That(Read(source, 1000), Is.EqualTo(_streams.Sound[..1000]));
            source.Seek(200_000);
            Assert.That(Rest(source), Is.EqualTo(_streams.Sound[200_000..]));
            Assert.That(_streams.Asked, Is.EqualTo(new[] { 0L, 200_000L }));

            // Back to what is here.
            source.Seek(500);
            Assert.That(Read(source, 100), Is.EqualTo(_streams.Sound[500..600]));
            Assert.That(_streams.Asked, Has.Length.EqualTo(2));
        }

        cache.Dispose();
        var later = Cache();
        var copy = Path.Combine(_folder, "copy");
        Assert.Multiple(() =>
        {
            Assert.That(later.IsWhole(Id), Is.False);
            Assert.That(later.Whole(), Is.Empty);
            Assert.That(later.CachedBytes(Id), Is.GreaterThanOrEqualTo(1000).And.LessThan(200_000));
            Assert.That(later.Missing(Id), Is.EqualTo(200_000 - later.CachedBytes(Id)));
        });
        Assert.That(await later.CopyAsync(Id, copy, default), Is.False);

        // The gap is received, and nothing else.
        var here = later.CachedBytes(Id);
        Assert.That(Play(later, Id), Is.EqualTo(_streams.Sound));
        Assert.That(_streams.Asked[2..], Is.EqualTo(new[] { here }));
        Assert.That(await later.CopyAsync(Id, copy, default), Is.True);
        Assert.That(await File.ReadAllBytesAsync(copy), Is.EqualTo(_streams.Sound));
    }

    [Test]
    public void AConnectionThatBreaks_GoesOnAtTheSamePlace()
    {
        _streams.Answer = (number, rest) => new MemoryStream(number < 3 ? rest[..70_000] : rest);
        var cache = Cache();

        Assert.That(Play(cache, Id), Is.EqualTo(_streams.Sound));

        Assert.That(_streams.Asked, Is.EqualTo(new[] { 0L, 70_000L, 140_000L }));
        Assert.That(cache.IsWhole(Id), Is.True);
    }

    [Test]
    public void AnAddressThatExpired_IsAskedForAnewOnce()
    {
        _streams.Answer = (number, rest) => number == 1 ? throw FakeTrackStreams.Forbidden() : new MemoryStream(rest);

        Assert.That(Play(Cache(), Id), Is.EqualTo(_streams.Sound));

        Assert.That(_streams.Refused, Is.EqualTo(new[] { "https://source.example/0" }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task AStreamThatStops_IsGivenUpAfterThePatience_AndSaysSo()
    {
        var clock = new FakeTimeProvider();
        _streams.Answer = (number, rest) => number == 1 ? new SilentStream(rest[..5000]) : throw new IOException("no network");
        using var source = Cache(clock: clock).Open(Id);
        var broken = 0;
        source.Broken = () => broken++;
        Assert.That(source.Open(), Is.True);
        Assert.That(Read(source, 5000), Is.EqualTo(_streams.Sound[..5000]));

        var started = clock.GetTimestamp();
        var read = Task.Run(() => source.Read(new byte[100]));
        while (!read.IsCompleted)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1);
        }

        Assert.That(await read, Is.EqualTo(-1));
        Assert.That(broken, Is.EqualTo(1));
        Assert.That(clock.GetElapsedTime(started).TotalSeconds, Is.InRange(9, 13));
        Assert.That(_streams.Asked, Has.Length.GreaterThan(3), "it was tried again and again meanwhile");
    }

    [Test]
    public void AStreamTheOwnerLeaves_IsNotBroken()
    {
        _streams.Answer = (_, rest) => new SilentStream(rest[..5000]);
        using var source = Cache().Open(Id);
        source.Broken = () => Assert.Fail("nothing is wrong with the track");
        Assert.That(source.Open(), Is.True);
        Read(source, 5000);
        var read = Task.Run(() => source.Read(new byte[100]));

        source.Cancel();

        Assert.That(read.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(read.Result, Is.EqualTo(-1));
    }

    [Test]
    public void StreamsThatAreForbidden_EndAtOnce_AndNothingIsAskedFor()
    {
        _streams.Answer = (_, rest) => new SilentStream(rest[..5000]);
        var cache = Cache();
        using var source = cache.Open(Id);
        Assert.That(source.Open(), Is.True);
        Read(source, 5000);
        var read = Task.Run(() => source.Read(new byte[100]));

        _streams.Allowed = false;
        cache.Stop();
        Thread.Sleep(1200);
        Assert.That(_streams.Asked, Has.Length.EqualTo(1), "a request may not leave now");
        _streams.Answer = null;
        _streams.Allowed = true;

        Assert.That(read.Result, Is.EqualTo(100), "it goes on when streams are allowed again");
        Assert.That(_streams.Asked[^1], Is.EqualTo(5000));
    }

    [Test]
    public void AnotherFileBehindTheSameTrack_IsNotMixedWithTheFirst()
    {
        var cache = Cache();
        using (var source = cache.Open(Id))
        {
            source.Open();
            Read(source, 1000);
        }

        _streams.Sound = FakeTrackStreams.Bytes(250_000);
        using (var source = cache.Open(Id))
        {
            Assert.That(source.Open(), Is.True);
            source.Seek(150_000);
            Assert.That(Rest(source), Is.EqualTo(_streams.Sound[150_000..]));
        }

        Assert.That(cache.Length(Id), Is.EqualTo(250_000));
        Assert.That(Play(cache, Id), Is.EqualTo(_streams.Sound));
    }

    [Test]
    public async Task TheLimit_IsKept_TheOldestLeaves_AndTheHeldStay()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var cache = Cache(limit: 700_000, clock);
        foreach (var id in new[] { "a", "b" })
        {
            Play(cache, id);
            clock.Advance(TimeSpan.FromMinutes(3));
        }

        cache.Hold("a", null);
        Play(cache, "c");

        Assert.That(cache.Whole(), Is.EquivalentTo(new[] { "a", "c" }));
        Assert.That(cache.Size(), Is.LessThanOrEqualTo(700_000));

        cache.SetLimit(300_000);
        Assert.That(cache.Whole(), Is.EquivalentTo(new[] { "a" }));
        Play(cache, "d");
        Assert.That(cache.Clear(), Is.EqualTo(cache.Whole().Contains("d") ? 300_000 : 0), "the one that plays stays");
        Assert.That(cache.Whole(), Is.EquivalentTo(new[] { "a" }));
        cache.Dispose();
        await Task.Yield();
        Assert.That(Files().Sum(file => file.Length), Is.LessThan(301_000), "what has left is not on the disk either");
    }

    [Test]
    public void AfterACrash_OnlyWhatReachedTheDiskIsPromised()
    {
        _streams.Sound = FakeTrackStreams.Bytes(3_000_000);
        var cache = Cache();
        using var source = cache.Open(Id);
        source.Open();
        Read(source, 2_500_000);

        // The app is gone in this moment: nothing was closed.
        var after = Directory.CreateDirectory(Path.Combine(_folder, "after")).FullName;
        foreach (var file in Files())
            file.CopyTo(Path.Combine(after, file.Name));
        File.WriteAllText(Path.Combine(after, "41-lost.data"), "bytes without a map");
        var later = Cache(folder: after);

        Assert.That(later.IsWhole(Id), Is.False);
        Assert.That(later.CachedBytes(Id), Is.InRange(1_000_000, 2_500_000));
        Assert.That(File.Exists(Path.Combine(after, "41-lost.data")), Is.False);
        Assert.That(Play(later, Id), Is.EqualTo(_streams.Sound));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ADamagedTrack_IsReceivedAnew(bool map)
    {
        var cache = Cache();
        Play(cache, Id);
        cache.Dispose();
        var file = Files().Single(file => file.Name.EndsWith(map ? TrackFile.MapEnding : TrackFile.DataEnding, StringComparison.Ordinal));
        using (var damaged = file.Open(FileMode.Open))
            damaged.SetLength(file.Length / 2);

        var later = Cache();

        Assert.That(later.IsWhole(Id), Is.False);
        Assert.That(Play(later, Id), Is.EqualTo(_streams.Sound));
        Assert.That(later.IsWhole(Id), Is.True);
    }

    [Test]
    public void AFolderEmptiedWhileTheAppRuns_AsksTheNetworkAgain()
    {
        var cache = Cache();
        Play(cache, Id);
        Assert.That(() => TryEmpty(), Is.True.After(5000, 50));

        Assert.That(Play(cache, Id), Is.EqualTo(_streams.Sound));

        bool TryEmpty()
        {
            foreach (var file in Files())
                file.Delete();
            return Files().Length == 0;
        }
    }

    [Test]
    public void WithoutRoomOnTheDisk_TheTrackPlays_AndNothingIsKept()
    {
        var file = Path.Combine(_folder, "file");
        File.WriteAllText(file, "not a folder");
        var cache = Cache(folder: file);

        Assert.That(Play(cache, Id), Is.EqualTo(_streams.Sound));

        Assert.That(() => cache.IsWhole(Id), Is.False.After(5000, 20));
        Assert.That(cache.Size(), Is.Zero);
    }

    [Test]
    public void TwoPlayersOfOneTrack_AskOnce()
    {
        var gate = new SemaphoreSlim(0);
        _streams.Answer = (_, rest) => new SlowStream(rest, gate);
        var cache = Cache();
        using var first = cache.Open(Id);
        using var second = cache.Open(Id);
        Assert.That(first.Open(), Is.True);
        var one = Task.Run(() => Rest(first));
        gate.Release();
        Assert.That(() => cache.CachedBytes(Id), Is.GreaterThan(0).After(5000, 10));
        Assert.That(second.Open(), Is.True);
        var two = Task.Run(() => Rest(second));
        gate.Release(1000);

        Assert.That(one.Result, Is.EqualTo(_streams.Sound));
        Assert.That(two.Result, Is.EqualTo(_streams.Sound));
        Assert.That(_streams.Asked, Is.EqualTo(new[] { 0L }));
    }

    [Test]
    public async Task TheBeginningOfTheNextTrack_AndTheStock_AreReceivedAhead()
    {
        var cache = Cache();
        cache.Start(Id, 100_000);
        Assert.That(() => cache.CachedBytes(Id), Is.EqualTo(100_000).After(5000, 10));
        Assert.That(cache.IsWhole(Id), Is.False);

        Assert.That(() => cache.FillAsync(Id, default, () => true).Result, Is.True.After(5000, 50));
        Assert.That(_streams.Asked, Is.EqualTo(new[] { 0L, 100_000L }), "only what is missing");

        _streams.Answer = (_, rest) => new SilentStream(rest[..5000]);
        using var stop = new CancellationTokenSource();
        var fill = cache.FillAsync("other", stop.Token, () => true);
        Assert.That(() => cache.CachedBytes("other"), Is.EqualTo(5000).After(5000, 10));
        await stop.CancelAsync();
        Assert.That(async () => await fill, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(cache.CachedBytes("other"), Is.EqualTo(5000), "what came stays");

        var clearing = cache.FillAsync("third", default, () => true);
        Assert.That(() => cache.CachedBytes("third"), Is.EqualTo(5000).After(5000, 10));
        cache.Clear();
        Assert.That(await clearing, Is.False, "a cleared track is not received on");
        Assert.That(cache.Size(), Is.Zero);
    }

    [Test]
    public async Task AStockThatAsksForATrackOnItsWay_LeavesNothingBehind()
    {
        _streams.Answer = (_, rest) => new SilentStream(rest[..5000]);
        var cache = Cache();
        using var stop = new CancellationTokenSource();
        var fill = cache.FillAsync(Id, stop.Token, () => true);
        Assert.That(await cache.FillAsync(Id, stop.Token, () => true), Is.False);

        // Every registration on the token that lives on would take more than a hundred bytes.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 100_000; i++)
            _ = await cache.FillAsync(Id, stop.Token, () => true);
        Assert.That(GC.GetTotalMemory(forceFullCollection: true) - before, Is.LessThan(5_000_000));

        await stop.CancelAsync();
        Assert.That(async () => await fill, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public void TwoTracks_MayDifferOnlyInTheCaseOfALetter()
    {
        var cache = Cache();
        Play(cache, "YouTube:aB");
        _streams.Sound = FakeTrackStreams.Bytes(1000);
        Play(cache, "YouTube:Ab");

        Assert.That(cache.Length("YouTube:aB"), Is.EqualTo(300_000));
        Assert.That(cache.Length("YouTube:Ab"), Is.EqualTo(1000));
        Assert.That(TrackFile.NameOf("YouTube:aB"), Is.Not.EqualTo(TrackFile.NameOf("YouTube:Ab")).IgnoreCase);
    }

    [Test]
    public void ThePartsOfAStream_AreCountedOnce()
    {
        var random = new Random(7);
        var ranges = new ByteRanges();
        var here = new bool[200];
        for (var step = 0; step < 300; step++)
        {
            var start = random.Next(200);
            var end = Math.Min(200, start + random.Next(12));
            var added = Enumerable.Range(start, end - start).Count(at => !here[at]);
            Array.Fill(here, true, start, end - start);
            Assert.That(ranges.Add(start, end), Is.EqualTo(added));
            Assert.That(ranges.Total, Is.EqualTo(here.Count(at => at)));
            var place = random.Next(200);
            Assert.That(ranges.From(place), Is.EqualTo(here.Skip(place).TakeWhile(at => at).Count()));
            Assert.That(ranges.Parts.Zip(ranges.Parts.Skip(1)).All(pair => pair.First.End < pair.Second.Start), Is.True);
        }
    }

    private NetworkTrackCache Cache(long limit = 100_000_000, TimeProvider? clock = null, string? folder = null)
    {
        var cache = new NetworkTrackCache(folder ?? _folder, limit, clock ?? TimeProvider.System, NullLogger<NetworkTrackCache>.Instance, () => _streams, _ => _streams);
        _caches.Add(cache);
        return cache;
    }

    private FileInfo[] Files() => new DirectoryInfo(_folder).GetFiles();

    private static byte[] Play(NetworkTrackCache cache, string id)
    {
        using var source = cache.Open(id);
        Assert.That(source.Open(), Is.True);
        return Rest(source);
    }

    private static byte[] Rest(NetworkSource source) => Read(source, int.MaxValue);

    private static byte[] Read(NetworkSource source, int most)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[10_000];
        int read;
        while (bytes.Length < most && (read = source.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, most - bytes.Length)))) != 0)
        {
            Assert.That(read, Is.Positive);
            bytes.Write(buffer, 0, read);
        }

        return bytes.ToArray();
    }

    private sealed class SlowStream(byte[] bytes, SemaphoreSlim gate) : ForwardStream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            var count = Math.Min(buffer.Length, bytes.Length - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }
}
