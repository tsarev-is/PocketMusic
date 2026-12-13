using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// Which packets of a file a part of a track is decoded from, for containers that count the time in their own way.
/// </summary>
public sealed class PacketSelectorTests
{
    private static readonly SoundInterval First = new(0, 2_076), Second = new(8_000, 10_100), Third = new(16_000, 18_100);

    // The times of the packets taken for a part, counted from the first packet of the stream, in milliseconds.
    private static List<long> Take(PacketSelector selector, Packets packets, SoundInterval interval, List<string>? log = null)
    {
        selector.Select(interval, () => log?.Add("restart"), default);
        var taken = new List<long>();
        while (packets.TimeUs is >= 0 and var time && time < selector.EndUs)
        {
            taken.Add((time - packets.OriginUs) / 1000);
            packets.Advance();
        }
        return taken;
    }

    [TestCase(0, true)]
    [TestCase(1_000_000, true)]
    [TestCase(1_000_000, false)]
    [TestCase(0, false)]
    public void APartIsCountedFromTheFirstPacketWhateverItsTime(long originUs, bool seekable)
    {
        var packets = new Packets(originUs);
        var selector = new PacketSelector(packets, seekable);
        var restarts = new List<string>();

        var first = Take(selector, packets, First, restarts);
        Assert.That(restarts, Is.Empty, "the decoder is at the beginning");
        var second = Take(selector, packets, Second, restarts);
        var third = Take(selector, packets, Third, restarts);

        Assert.That((first[0], first[^1]), Is.EqualTo((0L, 2_180L)), "to the end of the part and 120 ms more");
        Assert.That((second[0], second[^1]), Is.EqualTo((7_800L, 10_200L)), "200 ms before the part");
        Assert.That((third[0], third[^1]), Is.EqualTo((15_800L, 18_200L)));
        Assert.That(restarts, Has.Count.EqualTo(2));
        Assert.That(packets.Seeks, Is.EqualTo(seekable ? new[] { originUs + 7_800_000, originUs + 15_800_000 } : []));
    }

    [Test]
    public void AStreamThatLandsBehindThePlaceIsReadFromItsStart()
    {
        var packets = new Packets(1_000_000) { Land = wanted => wanted + 3_000_000 };
        var selector = new PacketSelector(packets, seekable: true);
        Take(selector, packets, First);

        Assert.That(Take(selector, packets, Second)[0], Is.EqualTo(7_800));
        Assert.That(Take(selector, packets, Third)[0], Is.EqualTo(15_800));
        Assert.That(packets.Seeks, Is.EqualTo(new[] { 8_800_000L, 1_000_000 }), "then only forwards");
    }

    [Test]
    public void AStreamWithoutAnIndexIsNotSentBackToItsStartAgain()
    {
        var packets = new Packets(0) { Land = _ => 0 };
        var selector = new PacketSelector(packets, seekable: true);
        Take(selector, packets, First);

        Assert.That(Take(selector, packets, Second)[0], Is.EqualTo(7_800));
        Assert.That(Take(selector, packets, Third)[0], Is.EqualTo(15_800));
        Assert.That(packets.Seeks, Has.Count.EqualTo(1));
    }

    [Test]
    public void PassingOverPacketsCanBeStopped()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        Assert.Throws<OperationCanceledException>(() => new PacketSelector(new Packets(0), seekable: false).Select(Second, () => { }, stop.Token));
    }

    /// <summary>
    /// Thirty seconds in packets of 20 ms.
    /// </summary>
    internal sealed class Packets(long originUs) : IPacketReader
    {
        private const long StepUs = 20_000, Count = 1500;
        private long _at;

        internal long OriginUs => originUs;
        internal List<long> Seeks { get; } = [];
        internal Func<long, long>? Land { get; init; }

        public long TimeUs => _at < Count ? originUs + _at * StepUs : -1;

        public bool Advance() => ++_at < Count;

        public void SeekTo(long timeUs)
        {
            Seeks.Add(timeUs);
            if (timeUs != originUs && Land is { } land) timeUs = land(timeUs);
            _at = Math.Clamp((timeUs - originUs) / StepUs, 0, Count);
        }
    }
}
