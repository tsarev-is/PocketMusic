using System.Diagnostics;
using Android.Media;
using Java.Nio;
using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// The decoded samples of the selected track of an extractor, from its beginning or in parts.
/// </summary>
/// <param name="extractor">
/// The extractor, owned by the caller.
/// </param>
/// <param name="seekable">
/// Whether the extractor knows the exact time of the place it seeks to. Otherwise the packets between two parts are passed over one by one, which
/// keeps their times exact and costs no decoding.
/// </param>
/// <param name="token">
/// Stops passing over packets.
/// </param>
internal abstract class PcmStream(MediaExtractor extractor, bool seekable, CancellationToken token) : IPcmSource
{
    private readonly PacketSelector _packets = new(new ExtractorPackets(extractor), seekable);
    private float[] _scratch = [];

    /// <inheritdoc />
    public int Rate { get; protected set; }

    /// <inheritdoc />
    public int Channels { get; protected set; }

    /// <summary>
    /// The encoded bytes read so far, without the header frame of an encoder.
    /// </summary>
    public long AudioBytes { get; protected set; }

    /// <summary>
    /// Packets from this time on are not needed.
    /// </summary>
    protected long EndUs => _packets.EndUs;

    /// <summary>
    /// The extractor.
    /// </summary>
    protected MediaExtractor Extractor => extractor;

    /// <inheritdoc />
    public void Select(SoundInterval interval) => _packets.Select(interval, Restart, token);

    /// <inheritdoc />
    public abstract bool Read(PcmSink sink);

    /// <summary>
    /// Forgets what was read before a jump.
    /// </summary>
    protected abstract void Restart();

    /// <summary>
    /// Hands samples over as floating-point numbers.
    /// </summary>
    protected unsafe void Deliver(PcmSink sink, long timeUs, nint address, int size, Encoding encoding)
    {
        if (Rate <= 0 || Channels <= 0) throw new InvalidDataException("Invalid codec buffer.");
        if (encoding == Encoding.PcmFloat && size % 4 == 0)
        {
            sink(timeUs, new ReadOnlySpan<float>((void*)address, size / 4));
            return;
        }
        var width = encoding switch
        {
            Encoding.Pcm16bit => 2,
            Encoding.Pcm24bitPacked => 3,
            Encoding.Pcm32bit => 4,
            Encoding.Pcm8bit => 1,
            _ => throw new NotSupportedException("Unsupported PCM encoding."),
        };
        if (size % width != 0) throw new InvalidDataException("Partial PCM sample.");
        var length = size / width;
        if (_scratch.Length < length) _scratch = new float[length];
        var bytes = (byte*)address;
        for (var i = 0; i < length; i++, bytes += width)
            _scratch[i] = width switch
            {
                1 => (bytes[0] - 128) / 128f,
                2 => *(short*)bytes / 32768f,
                3 => (bytes[0] << 8 | bytes[1] << 16 | bytes[2] << 24) / 2147483648f,
                _ => *(int*)bytes / 2147483648f,
            };
        sink(timeUs, _scratch.AsSpan(0, length));
    }
}

/// <summary>
/// The packets of the selected track of an extractor.
/// </summary>
internal sealed class ExtractorPackets(MediaExtractor extractor) : IPacketReader
{
    /// <inheritdoc />
    public long TimeUs => extractor.SampleTime;

    /// <inheritdoc />
    public bool Advance() => extractor.Advance();

    /// <inheritdoc />
    public void SeekTo(long timeUs) => extractor.SeekTo(timeUs, MediaExtractorSeekTo.PreviousSync);
}

/// <summary>
/// Samples the extractor gives decoded already. The extractor of Android decodes FLAC itself and declares <c>audio/raw</c>.
/// </summary>
/// <remarks>
/// A packet here is one FLAC block: 4096 samples in an ordinary file, 34 in the measured file that took 4.5 minutes for 2.5 minutes of music. The
/// measured decoding times come to about a millisecond a packet in every format, so the way through a codec, which would only copy these
/// samples, is taken for the cause. It is left out, and many packets are handed over at once.
/// </remarks>
internal sealed class RawPcmStream : PcmStream, IDisposable
{
    private const int Portion = 128 * 1024;

    private readonly Encoding _encoding;
    private ByteBuffer _buffer = ByteBuffer.AllocateDirect(2 * Portion)!;

    /// <summary>
    /// Reads the geometry of the samples.
    /// </summary>
    /// <param name="extractor">
    /// The extractor, owned by the caller.
    /// </param>
    /// <param name="format">
    /// The format of the selected track.
    /// </param>
    /// <param name="token">
    /// Stops passing over packets.
    /// </param>
    public RawPcmStream(MediaExtractor extractor, MediaFormat format, CancellationToken token) : base(extractor, seekable: true, token)
    {
        Rate = format.GetInteger(MediaFormat.KeySampleRate);
        Channels = format.GetInteger(MediaFormat.KeyChannelCount);
        _encoding = (Encoding)format.GetInteger(MediaFormat.KeyPcmEncoding, (int)Encoding.Pcm16bit);
    }

    /// <inheritdoc />
    protected override void Restart()
    {
    }

    /// <inheritdoc />
    public override bool Read(PcmSink sink)
    {
        var filled = 0;
        long first = 0;
        var more = true;
        while (filled < Portion)
        {
            var time = Extractor.SampleTime;
            var size = time < 0 || time >= EndUs ? -1 : (int)Extractor.SampleSize;
            if (size < 0)
            {
                more = false;
                break;
            }
            if (size > _buffer.Capacity() - filled)
            {
                if (filled > 0) break;
                _buffer.Dispose();
                _buffer = ByteBuffer.AllocateDirect(size)!;
            }
            _buffer.Clear();
            var count = Extractor.ReadSampleData(_buffer, filled);
            if (count < 0)
            {
                more = false;
                break;
            }
            if (filled == 0) first = time;
            filled += count;
            AudioBytes += count;
            if (!Extractor.Advance())
            {
                more = false;
                break;
            }
        }
        if (filled > 0) Deliver(sink, first, _buffer.GetDirectBufferAddress(), filled, _encoding);
        return more;
    }

    /// <inheritdoc />
    public void Dispose() => _buffer.Dispose();
}

/// <summary>
/// Samples of a codec.
/// </summary>
/// <param name="codec">
/// The started codec, owned by the caller.
/// </param>
/// <param name="extractor">
/// The extractor, owned by the caller.
/// </param>
/// <param name="seekable">
/// Whether the extractor knows the exact time of the place it seeks to.
/// </param>
/// <param name="headerBytes">
/// The size of the Xing/Info frame of an MP3 file.
/// </param>
/// <param name="token">
/// Stops passing over packets.
/// </param>
internal sealed class CodecPcmStream(MediaCodec codec, MediaExtractor extractor, bool seekable, int headerBytes, CancellationToken token)
    : PcmStream(extractor, seekable, token), IDisposable
{
    private readonly MediaCodec.BufferInfo _info = new();
    private readonly Stopwatch _stalled = Stopwatch.StartNew();
    private bool _inputDone;
    private bool _firstPacket = true;
    private bool _delivered;
    private Encoding _encoding;

    /// <inheritdoc />
    protected override void Restart()
    {
        if (_firstPacket) return;
        // Samples came before, so the codec has used the headers given to it at its start: a flush does not lose them.
        codec.Flush();
        _inputDone = false;
        _stalled.Restart();
    }

    /// <inheritdoc />
    public override bool Read(PcmSink sink)
    {
        Feed();
        var output = codec.DequeueOutputBuffer(_info, 1000);
        if (output == (int)MediaCodecInfoState.OutputFormatChanged)
        {
            using var format = codec.OutputFormat;
            var rate = format.GetInteger(MediaFormat.KeySampleRate);
            var channels = format.GetInteger(MediaFormat.KeyChannelCount);
            if (_delivered && (rate != Rate || channels != Channels)) throw new InvalidDataException("PCM geometry changed.");
            Rate = rate;
            Channels = channels;
            _encoding = (Encoding)format.GetInteger(MediaFormat.KeyPcmEncoding, (int)Encoding.Pcm16bit);
            return true;
        }
        if (output < 0)
        {
            if (_stalled.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("Decoder stalled.");
            return true;
        }
        try
        {
            if (_info.Size > 0)
            {
                using var buffer = codec.GetOutputBuffer(output)!;
                if (_info.Offset < 0 || _info.Size > buffer.Capacity() - _info.Offset) throw new InvalidDataException("Invalid codec buffer.");
                Deliver(sink, _info.PresentationTimeUs, buffer.GetDirectBufferAddress() + _info.Offset, _info.Size, _encoding);
                _delivered = true;
            }
        }
        finally { codec.ReleaseOutputBuffer(output, false); }
        _stalled.Restart();
        return !_info.Flags.HasFlag(MediaCodecBufferFlags.EndOfStream);
    }

    private void Feed()
    {
        while (!_inputDone)
        {
            var input = codec.DequeueInputBuffer(0);
            if (input < 0) return;
            using var buffer = codec.GetInputBuffer(input)!;
            // The end of a part is the end of the stream for the codec, so that it gives out everything it holds.
            var count = Extractor.SampleTime >= EndUs ? -1 : Extractor.ReadSampleData(buffer, 0);
            _inputDone = count < 0;
            // Read the packet before it is queued: from then on the buffer belongs to the codec, which can unmap or
            // reuse its memory (a read after the queue crashed the process).
            // Extractors generally skip the Xing/Info frame. Exclude it if it is returned.
            var header = !_inputDone && _firstPacket && count == headerBytes && IsEncoderHeader(buffer, count);
            var sampleTime = _inputDone ? 0 : Extractor.SampleTime;
            codec.QueueInputBuffer(input, 0, Math.Max(0, count), sampleTime, _inputDone ? MediaCodecBufferFlags.EndOfStream : 0);
            if (!_inputDone)
            {
                if (!header) AudioBytes += count;
                _firstPacket = false;
                Extractor.Advance();
            }
            _stalled.Restart();
        }
    }

    /// <summary>
    /// Whether an input packet is the Xing/Info frame. Call it only while the buffer is still the caller's, before it is queued.
    /// </summary>
    private static unsafe bool IsEncoderHeader(ByteBuffer buffer, int length)
    {
        var address = buffer.GetDirectBufferAddress();
        if (address == 0 || length > buffer.Capacity()) return false;
        var bytes = new ReadOnlySpan<byte>((void*)address, length);
        foreach (var offset in new[] { 13, 21, 36 })
            if (length >= offset + 4 && (bytes.Slice(offset, 4).SequenceEqual("Xing"u8)
                || bytes.Slice(offset, 4).SequenceEqual("Info"u8))) return true;
        return false;
    }

    /// <inheritdoc />
    public void Dispose() => _info.Dispose();
}
