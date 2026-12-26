using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Desktop.Playback;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// Tracks outside the collection in the queue of the desktop, played by the real libmpv without an audio output from a source that is made up.
/// </summary>
[Platform("Linux")]
public sealed class DesktopNetworkTrackTests
{
    private const int Seconds = 6;
    private const int BytesPerSecond = 44100 * 2;

    // The player reads some megabytes of a file of this kind before it plays: a stream that ends in the middle has to be longer.
    private const int LongSeconds = 120;
    private const int CutSeconds = 100;
    private const int AfterCut = (LongSeconds - CutSeconds) * BytesPerSecond;

    // The player is used by one thread, as in the app: a broken stream is told of before the end it causes.
    private Channel<Action> _thread = null!;
    private Task _heard = null!;
    private string _folder = null!;
    private FakeTrackStreams _streams = null!;
    private NetworkTrackCache _cache = null!;
    private MpvPlayer _player = null!;
    private Log _log = null!;

    [SetUp]
    public void SetUp()
    {
        if (!MpvCore.IsInstalled())
            Assert.Ignore("libmpv is not installed.");
        _folder = Directory.CreateTempSubdirectory("pm-play-").FullName;
        _streams = new() { Sound = Tone() };
        _cache = new(_folder, 100_000_000, TimeProvider.System, NullLogger<NetworkTrackCache>.Instance, () => _streams, _ => _streams);
        _log = new();
        _thread = Channel.CreateUnbounded<Action>();
        _heard = Task.Run(async () =>
        {
            await foreach (var action in _thread.Reader.ReadAllAsync())
                action();
        });
        MpvDeck Deck() => new(new MpvCore(TimeProvider.System, "null", "Pocket Music", address => NetworkTrackIds.IdOf(address) is { } id ? _cache.Open(id) : null),
            action => _thread.Writer.TryWrite(action), TimeProvider.System) { Observer = _log };
        _player = new(Deck(), Deck(), null!);
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_folder is null)
            return;
        // Nothing may reach a player that is closed.
        _thread.Writer.Complete();
        await _heard;
        foreach (var deck in _player.Decks)
            deck.Dispose();
        _cache.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task ATrack_Plays_CanBeSought_AndTheNextOneFollows()
    {
        await QueueAsync("a", "b");
        await Do(() => _player.Play());
        await Until(() => _player.IsPlaying && _player.PositionMs > 300);
        Assert.That(_player.DurationMs, Is.EqualTo(Seconds * 1000).Within(50));

        await Do(() => _player.Seek(0, 4500));
        await Until(() => _player.IsPlaying && _player.PositionMs > 4600);
        await Until(() => _log.Lines.Any(line => line.StartsWith("advanced 1", StringComparison.Ordinal)));
        await Until(() => _player.CurrentIndex == 1 && _player.PositionMs > 200);

        Assert.That(_log.Lines, Has.None.StartsWith("failed"));
        Assert.That(_cache.CachedBytes(NetworkId("b")), Is.Positive);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task ATrackThatIsHereWhole_PlaysWithoutTheNetwork()
    {
        await _cache.FillAsync(NetworkId("a"), default, () => true);
        _streams.Allowed = false;
        await QueueAsync("a");
        await Do(() => _player.Play());

        await Until(() => _player.IsPlaying && _player.PositionMs > 300);

        Assert.That(_streams.Asked, Has.Length.EqualTo(1));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task AStreamThatDries_IsAWaitAndNoSound_AndGoesOnWhenItsBytesCome()
    {
        var gate = new TaskCompletionSource();
        _streams.Sound = Tone(LongSeconds);
        _streams.Answer = (_, rest) => new Drying(rest, Math.Max(0, rest.Length - AfterCut), gate.Task);
        await PlayUpToTheCut("a");

        await Until(() => !_player.IsPlaying);
        Assert.That(_player.WantsPlayback, Is.True, "the queue sees a stream that waits");
        Assert.That(_player.PositionMs, Is.InRange((CutSeconds - 1) * 1000, CutSeconds * 1000 + 100));

        gate.SetResult();
        await Until(() => _player.IsPlaying && _player.PositionMs > CutSeconds * 1000 + 500);
        Assert.That(_log.Lines, Has.None.StartsWith("failed"));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task AStreamThatBreaks_IsAFailureOfTheTrack_AndNotItsEnd()
    {
        // The connection ends in the middle, and nothing leads to another one.
        _streams.Sound = Tone(LongSeconds);
        _streams.Answer = (_, rest) => rest.Length > AfterCut ? new MemoryStream(rest[..^AfterCut])
            : throw new TrackUnavailableException("The source gives no stream.");
        await PlayUpToTheCut("a", "b");

        await Until(() => _log.Lines.Any(line => line.StartsWith("failed 1", StringComparison.Ordinal)));

        Assert.That(_log.Lines, Has.None.StartsWith("advanced").And.None.EqualTo("ended"));
        Assert.That(_player.PositionMs, Is.InRange((CutSeconds - 1) * 1000, CutSeconds * 1000 + 100), "what was received has sounded");
        Assert.That(_cache.IsWhole(NetworkId("a")), Is.False);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task ATrackFadesIntoAnotherOne()
    {
        await QueueAsync("a", "b");
        await Do(() => _player.Play());
        await Until(() => _player.IsPlaying && _player.PositionMs > 300);

        await Do(() => _player.Deck.PrepareIncoming());
        await Until(() =>
        {
            _player.Deck.OnState(1);
            return _player.Deck.Incoming == IncomingState.Ready;
        });
        await Do(() => _player.Deck.StartIncoming());
        await Until(() => _player.Deck.LeadIndex == 1 && _player.CurrentIndex == 1 && _player.IsPlaying && _player.PositionMs > 300);
        await Do(() => _player.Deck.ReleaseOutgoing());

        Assert.That(_log.Lines, Has.None.StartsWith("failed"));
        Assert.That(_streams.Asked.Count(position => position == 0), Is.EqualTo(2), "each track once, though two players may want the second one");
    }

    private async Task PlayUpToTheCut(params string[] names)
    {
        await QueueAsync(names);
        await Do(() => _player.Play());
        await Until(() => _player.IsPlaying && _player.PositionMs > 300);
        await Do(() => _player.Seek(0, (CutSeconds - 2) * 1000));
        await Until(() => _player.IsPlaying && _player.PositionMs > (CutSeconds - 2) * 1000 + 300);
    }

    private static string NetworkId(string name) => "YouTubeMusic:" + name;

    private Task QueueAsync(params string[] names) => Do(() => _player.SetWindow(new(
        [.. names.Select((name, index) => new WindowItem(new QueueEntry(index + 1, -index - 1, QueuePart.Source), new(-index - 1, name, NetworkTrackIds.UriOf(NetworkId(name)), null)
        {
            NetworkId = NetworkId(name),
        }))], 0), 0));

    // The commands go the same way as the reports.
    private Task Do(Action command)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread.Writer.TryWrite(() =>
        {
            command();
            done.SetResult();
        });
        return done.Task;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var tries = 0; tries < 1000; tries++)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }

        Assert.Fail("It did not happen in time.");
    }

    private static byte[] Tone(int seconds = Seconds)
    {
        const int rate = 44100;
        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file);
        var size = BytesPerSecond * seconds;
        writer.Write("RIFF"u8);
        writer.Write(36 + size);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(size);
        for (var i = 0; i < rate * seconds; i++)
            writer.Write((short)(8000 * Math.Sin(i * 2 * Math.PI * 440 / rate)));
        return file.ToArray();
    }

    // Stops after its first bytes until the gate opens.
    private sealed class Drying(byte[] bytes, int first, Task gate) : ForwardStream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= first)
                await gate.WaitAsync(cancellationToken);
            var end = _position < first ? first : bytes.Length;
            var count = Math.Min(buffer.Length, end - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class Log : IDeckObserver
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public ImmutableArray<string> Lines => [.. _lines];

        public void StateChanged(PauseReason? pause)
        {
        }

        public void Advanced(long? from, long fromPositionMs, long? to) => _lines.Enqueue($"advanced {from} {to}");

        public void Sought(long? entry, long fromPositionMs, long toPositionMs) => _lines.Enqueue($"sought {toPositionMs}");

        public void Ended() => _lines.Enqueue("ended");

        public void PausedAtEnd() => _lines.Enqueue("paused at end");

        public void Failed(DeckItem item, string? error) => _lines.Enqueue($"failed {item.EntryId} {error}");
    }
}
