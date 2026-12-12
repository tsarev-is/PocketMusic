namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// The encoded packets of a stream, one at a time.
/// </summary>
internal interface IPacketReader
{
    /// <summary>
    /// The time of the current packet as the container gives it; negative after the last one.
    /// </summary>
    long TimeUs { get; }

    /// <summary>
    /// Goes to the next packet.
    /// </summary>
    /// <returns>
    /// Whether there is one.
    /// </returns>
    bool Advance();

    /// <summary>
    /// Goes to a packet at or before a time, as near as the container allows.
    /// </summary>
    /// <param name="timeUs">
    /// The time as the container counts it.
    /// </param>
    void SeekTo(long timeUs);
}

/// <summary>
/// Finds the packets a part of a track is decoded from. A part is counted from the first packet of the stream, whatever time the container gives it.
/// </summary>
/// <param name="packets">
/// The packets, at the first one.
/// </param>
/// <param name="seekable">
/// Whether the container knows the exact time of the place it seeks to. Otherwise the packets between two parts are passed over one by one, which
/// keeps their times exact and costs no decoding.
/// </param>
internal sealed class PacketSelector(IPacketReader packets, bool seekable)
{
    /// <summary>
    /// The sound decoded after a part, because the samples come behind the times of their packets: the delay of a decoder and the samples held back
    /// for the padding of an encoder, about 12 and 52 ms for MP3.
    /// </summary>
    internal const int TailMs = 120;

    // A place this close to the wanted one still leaves the decoder some sound to begin with.
    private const long LatestStartUs = 100_000;

    private readonly long _originUs = Math.Max(0, packets.TimeUs);
    private bool _seekable = seekable;

    /// <summary>
    /// The container time from which on packets do not belong to the selected part; nothing is left out before the first selection.
    /// </summary>
    internal long EndUs { get; private set; } = long.MaxValue;

    /// <summary>
    /// Goes to the packets of a part that lies after the current one.
    /// </summary>
    /// <param name="interval">
    /// The part.
    /// </param>
    /// <param name="restart">
    /// Called before a jump: the decoder forgets what it has read.
    /// </param>
    /// <param name="token">
    /// Stops passing over packets.
    /// </param>
    internal void Select(SoundInterval interval, Action restart, CancellationToken token)
    {
        EndUs = _originUs + (interval.EndMs + TailMs) * 1000;
        // The first part begins where the stream does.
        if (interval.StartMs <= SoundWindows.PrerollMs) return;
        var target = _originUs + (interval.StartMs - SoundWindows.PrerollMs) * 1000;
        restart();
        if (_seekable)
        {
            var before = packets.TimeUs;
            packets.SeekTo(target);
            var at = packets.TimeUs;
            if (at < 0 || at > target + LatestStartUs)
            {
                _seekable = false;
                packets.SeekTo(_originUs);
            }
            // A stream without an index goes back to its start every time.
            else if (at < before) _seekable = false;
        }
        while (packets.TimeUs is >= 0 and var time && time < target && packets.Advance()) token.ThrowIfCancellationRequested();
    }
}
