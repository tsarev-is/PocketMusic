using System.Buffers.Binary;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// How the encoder allocates bitrate.
/// </summary>
public enum AudioBitrateMode
{
    /// <summary>
    /// The encoder did not identify a mode.
    /// </summary>
    Unknown,
    /// <summary>
    /// The encoder uses a constant bitrate.
    /// </summary>
    Constant,
    /// <summary>
    /// The encoder uses a variable bitrate.
    /// </summary>
    Variable,
    /// <summary>
    /// The LAME V0 preset was identified by its header or by the source.
    /// </summary>
    LameV0,
}

/// <summary>
/// The advertised codec and bitrate profile.
/// </summary>
/// <param name="Codec">
/// The codec name.
/// </param>
/// <param name="BitrateKbps">
/// The declared bitrate in kilobits per second.
/// </param>
/// <param name="Mode">
/// The declared bitrate mode.
/// </param>
public sealed record NominalAudioProfile(string Codec, int? BitrateKbps, AudioBitrateMode Mode = AudioBitrateMode.Unknown)
{
    /// <summary>
    /// Applies an explicit source V0 declaration when the MP3 header permits it.
    /// </summary>
    public NominalAudioProfile WithSourceV0(bool sourceNamesV0) =>
        sourceNamesV0 && Codec == "mp3" && Mode != AudioBitrateMode.Constant ? this with { Mode = AudioBitrateMode.LameV0 } : this;
}

/// <summary>
/// The measured bitrate and declared profile of an audio file.
/// </summary>
/// <param name="EffectiveBitrateKbps">
/// The measured bitrate in kilobits per second.
/// </param>
/// <param name="Nominal">
/// The nominal profile.
/// </param>
public sealed record AudioFileProfile(int? EffectiveBitrateKbps, NominalAudioProfile Nominal)
{
    /// <summary>
    /// Measures bitrate from the audio packet bytes and decoded duration.
    /// </summary>
    public static AudioFileProfile FromPackets(long audioBytes, double decodedMilliseconds, NominalAudioProfile nominal) =>
        new(audioBytes > 0 && decodedMilliseconds > 0
            ? checked((int)Math.Round(8 * audioBytes / decodedMilliseconds)) : null, nominal);
}

internal readonly record struct Mp3Header(AudioBitrateMode Mode, int HeaderBytes, uint Frames, uint Bytes,
    int SampleRate, int SamplesPerFrame, int FrameKbps)
{
    internal static (int? Bitrate, long? DurationMs) Measure(Stream stream, CancellationToken token = default)
    {
        var (start, end) = Mp3Audio.Region(stream);
        var header = Read(stream, start);
        if (header.SampleRate == 0) return default;
        long frames = header.Frames, bytes = header.Bytes;
        var constant = header.Mode == AudioBitrateMode.Constant;
        if (frames == 0 || bytes == 0)
        {
            // ATL's estimate for a headerless stream assumes the first frame's rate throughout.
            // Count samples instead, reading sequentially even on document-provider streams.
            (frames, constant) = header.CountFrames(stream, start, end, token);
            bytes = end - start;
        }
        if (frames == 0) return default;
        var duration = frames * (double)header.SamplesPerFrame * 1000 / header.SampleRate;
        var average = 8.0 * bytes / duration;
        if (average is < 0.5 or > int.MaxValue) return default;
        var rate = constant && Math.Abs(average - header.FrameKbps) <= header.FrameKbps * 0.02
            ? header.FrameKbps : (int)Math.Round(average);
        return (rate, (long)Math.Round(duration));
    }

    private (long Frames, bool Constant) CountFrames(Stream stream, long start, long end, CancellationToken token)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            stream.Position = start;
            long frames = 0;
            var constant = true;
            int index = 0, available = 0;
            while (start < end)
            {
                if (index + 4 > available)
                {
                    token.ThrowIfCancellationRequested();
                    var left = Math.Max(0, available - index);
                    buffer.AsSpan(Math.Min(index, available), left).CopyTo(buffer);
                    index = Math.Max(0, index - available);
                    available = left + stream.ReadAtLeast(buffer.AsSpan(left), buffer.Length - left, false);
                    if (index + 4 > available) return default;
                }
                var frame = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(index));
                var (rate, kbps, length) = FrameInfo(frame);
                if (rate != SampleRate || start + length > end) return default;
                constant &= kbps == FrameKbps;
                frames++;
                start += length;
                index += length;
            }
            return (frames, constant);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static Mp3Header Read(Stream stream) => Read(stream, Mp3Audio.Region(stream).Start);

    private static Mp3Header Read(Stream stream, long offset)
    {
        Span<byte> start = stackalloc byte[4];
        stream.Position = offset;
        if (!Read(stream, start)) return default;
        var frame = BinaryPrimitives.ReadUInt32BigEndian(start);
        var (sampleRate, kbps, length) = FrameInfo(frame);
        if (length == 0) return default;
        int version = (int)(frame >> 19 & 3);
        Span<byte> bytes = stackalloc byte[length];
        stream.Position = offset;
        if (!Read(stream, bytes)) return default;
        bool mono = (frame >> 6 & 3) == 3;
        // The Xing offset includes MPEG side information. Some encoders with CRC still use the standard offset.
        int xing = 4 + (version == 3 ? mono ? 17 : 32 : mono ? 9 : 17);
        var header = new Mp3Header(AudioBitrateMode.Unknown, 0, 0, 0, sampleRate, version == 3 ? 1152 : 576, kbps);
        // Fraunhofer places VBRI 32 bytes past the MPEG header. Also accept the frame-relative offset.
        foreach (var vbri in (ReadOnlySpan<int>)[36, 32])
        {
            if (bytes.Length >= vbri + 18 && bytes.Slice(vbri, 4).SequenceEqual("VBRI"u8))
                return header with
                {
                    Mode = AudioBitrateMode.Variable,
                    Bytes = BinaryPrimitives.ReadUInt32BigEndian(bytes[(vbri + 10)..]),
                    Frames = BinaryPrimitives.ReadUInt32BigEndian(bytes[(vbri + 14)..]),
                };
        }

        if (bytes.Length < xing + 8) return header;
        var marker = bytes.Slice(xing, 4);
        var constant = marker.SequenceEqual("Info"u8);
        if (!constant && !marker.SequenceEqual("Xing"u8)) return header;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 4)..]);
        int sizeOffset = xing + ((flags & 1) != 0 ? 12 : 8);
        header = header with
        {
            HeaderBytes = length,
            Frames = (flags & 1) != 0 && bytes.Length >= xing + 12 ? BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 8)..]) : 0,
            Bytes = (flags & 2) != 0 && bytes.Length >= sizeOffset + 4 ? BinaryPrimitives.ReadUInt32BigEndian(bytes[sizeOffset..]) : 0,
        };
        if (constant) return header with { Mode = AudioBitrateMode.Constant };
        int tag = xing + 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0)
            + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
        const int V0Preset = 500;
        bool v0 = bytes.Length >= tag + 28 && bytes.Slice(tag, 4).SequenceEqual("LAME"u8)
            && (bytes[tag + 9] & 15) is 3 or 4 or 5 or 6
            && (BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(tag + 26, 2)) & 0x7FF) == V0Preset;
        return header with { Mode = v0 ? AudioBitrateMode.LameV0 : AudioBitrateMode.Variable };
    }

    private static (int SampleRate, int Kbps, int Length) FrameInfo(uint frame)
    {
        int version = (int)(frame >> 19 & 3);
        int rateIndex = (int)(frame >> 10 & 3);
        int bitrateIndex = (int)(frame >> 12 & 15);
        if ((frame & 0xFFE00000) != 0xFFE00000 || (frame >> 17 & 3) != 1
            || version == 1 || rateIndex == 3 || bitrateIndex is 0 or 15) return default;

        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        ReadOnlySpan<int> bitrates = version == 3
            ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
            : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        int sampleRate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        int length = (version == 3 ? 144000 : 72000) * bitrates[bitrateIndex] / sampleRate + (int)(frame >> 9 & 1);
        return (sampleRate, bitrates[bitrateIndex], length);
    }

    private static bool Read(Stream stream, Span<byte> buffer) => stream.ReadAtLeast(buffer, buffer.Length, false) == buffer.Length;
}
