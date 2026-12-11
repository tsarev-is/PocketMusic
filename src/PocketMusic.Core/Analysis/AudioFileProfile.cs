using System.Buffers.Binary;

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

internal static class LameProfile
{
    internal static (AudioBitrateMode Mode, int HeaderBytes) Read(Stream stream)
    {
        Span<byte> start = stackalloc byte[10];
        stream.Position = 0;
        if (!Read(stream, start)) return default;
        long offset = 0;
        if (start[..3].SequenceEqual("ID3"u8))
        {
            if (start[6..10].ContainsAnyInRange((byte)128, byte.MaxValue)) return default;
            offset = 10 + (start[6] << 21 | start[7] << 14 | start[8] << 7 | start[9]);
            if (start[3] == 4 && (start[5] & 16) != 0) offset += 10;
        }
        stream.Position = offset;
        if (!Read(stream, start[..4])) return default;
        var frame = BinaryPrimitives.ReadUInt32BigEndian(start);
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
        Span<byte> bytes = stackalloc byte[length];
        stream.Position = offset;
        if (!Read(stream, bytes)) return default;
        bool mono = (frame >> 6 & 3) == 3;
        // The Xing offset includes MPEG side information. Some encoders with CRC still use the standard offset.
        int xing = 4 + (version == 3 ? mono ? 17 : 32 : mono ? 9 : 17);
        if (bytes.Length < xing + 8) return default;
        var marker = bytes.Slice(xing, 4);
        if (marker.SequenceEqual("Info"u8)) return (AudioBitrateMode.Constant, length);
        if (!marker.SequenceEqual("Xing"u8)) return default;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(xing + 4, 4));
        int tag = xing + 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0)
            + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
        const int V0Preset = 500;
        bool v0 = bytes.Length >= tag + 28 && bytes.Slice(tag, 4).SequenceEqual("LAME"u8)
            && (bytes[tag + 9] & 15) is 3 or 4 or 5 or 6
            && (BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(tag + 26, 2)) & 0x7FF) == V0Preset;
        return (v0 ? AudioBitrateMode.LameV0 : AudioBitrateMode.Variable, length);
    }

    private static bool Read(Stream stream, Span<byte> buffer) => stream.ReadAtLeast(buffer, buffer.Length, false) == buffer.Length;
}
