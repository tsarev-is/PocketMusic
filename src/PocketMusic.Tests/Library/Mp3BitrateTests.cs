using System.Buffers.Binary;
using System.Security.Cryptography;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Library;

public sealed class Mp3BitrateTests
{
    private static byte[] Frames(string marker, int bitrateIndex = 9)
    {
        var bytes = new byte[bitrateIndex == 14 ? 1044 * 70 : 417 * 170];
        for (var i = 0; i < bytes.Length; i += bitrateIndex == 14 ? 1044 : 417)
        {
            bytes[i] = 0xff;
            bytes[i + 1] = 0xfb;
            bytes[i + 2] = (byte)(bitrateIndex << 4);
        }
        var tag = bytes.AsSpan(36);
        if (marker == "VBRI")
        {
            "VBRI"u8.CopyTo(tag);
            BinaryPrimitives.WriteUInt32BigEndian(tag[10..], 9_600_000);
            BinaryPrimitives.WriteUInt32BigEndian(tag[14..], 10_000);
        }
        else if (marker is "Xing" or "Info")
        {
            System.Text.Encoding.ASCII.GetBytes(marker, tag);
            tag[7] = 3;
            BinaryPrimitives.WriteUInt32BigEndian(tag[8..], 10_000);
            BinaryPrimitives.WriteUInt32BigEndian(tag[12..], marker == "Xing" ? 9_600_000u : 10_440_000u);
            "LAME3.100"u8.CopyTo(tag[16..]);
            tag[25] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(tag[42..], 500);
        }
        return bytes;
    }

    [TestCase("Xing", 9, 294, AudioBitrateMode.LameV0)]
    [TestCase("VBRI", 9, 294, AudioBitrateMode.Variable)]
    [TestCase("Info", 14, 320, AudioBitrateMode.Constant)]
    [TestCase("", 14, 320, AudioBitrateMode.Unknown)]
    public void HeaderAveragesAndConstantRateRounding(string marker, int index, int expected, AudioBitrateMode mode)
    {
        using var stream = new MemoryStream(Frames(marker, index));
        Assert.That(Mp3Header.Read(stream).Mode, Is.EqualTo(mode));
        Assert.That(Mp3Header.Measure(stream).Bitrate, Is.EqualTo(expected));
    }

    [TestCase(0xf3, 294)]
    [TestCase(0xe3, 147)]
    public void LowerMpegVersionsHave576SamplesPerFrame(int version, int expected)
    {
        var data = Frames("Xing");
        data[1] = (byte)version;
        Array.Copy(data, 36, data, 21, 44);
        using var stream = new MemoryStream(data);
        Assert.That(Mp3Header.Measure(stream).Bitrate, Is.EqualTo(expected));
    }

    [Test]
    public void WithoutHeaderCountsSamplesBetweenTags()
    {
        byte[] id3 = [73, 68, 51, 4, 0, 64, 0, 0, 8, 0, 0, 0, 0, 6, 1, 0, .. new byte[1018]];
        byte[] ape = [.. new byte[2048], .. "APETAGEX"u8, 208, 7, 0, 0, 32, 8, .. new byte[18]];
        // 100 MPEG-1 frames at 48 kHz, alternating 160 and 320 kbps. Exactly 2400 ms.
        var audio = new byte[72000];
        for (int i = 0; i < audio.Length; i += 1440)
        {
            new byte[] { 0xff, 0xfb, 0xa4, 0 }.CopyTo(audio, i);
            new byte[] { 0xff, 0xfb, 0xe4, 0 }.CopyTo(audio, i + 480);
        }
        using var stream = new MemoryStream([.. id3, .. audio, .. "LYRICSBEGINtext000015LYRICS200"u8, .. ape, .. "TAG"u8, .. new byte[125]]);
        Assert.That(Mp3Header.Measure(stream), Is.EqualTo((240, 2400L)));
        using var truncated = new MemoryStream(audio[..^1]);
        Assert.That(Mp3Header.Measure(truncated).Bitrate, Is.Null);
    }

    [Test]
    public async Task RecheckOnlyCorrectsTheBitrateOnce()
    {
        await using var lib = await TempLibrary.CreateAsync();
        var path = lib.Lib("old.mp3");
        var data = Frames("Xing");
        File.WriteAllBytes(path, data);
        var modified = File.GetLastWriteTimeUtc(path);
        await lib.ScanAsync();
        Assert.That(lib.Count("SELECT bitrate FROM file"), Is.EqualTo(294));
        var reads = lib.Tags.ReadCount;
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET bitrate=128,tech_recheck=1,sha256='unchanged'"));
        await lib.ScanAsync();
        Assert.That(lib.Count("SELECT count(*) FROM file WHERE bitrate=294 AND tech_recheck=0 AND sha256='unchanged'"), Is.EqualTo(1));
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET bitrate=111"));
        await lib.ScanAsync();
        Assert.That(lib.Count("SELECT bitrate FROM file"), Is.EqualTo(111));
        Assert.That(lib.Tags.ReadCount, Is.EqualTo(reads));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(data.Length));
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(modified));
        Assert.That(SHA256.HashData(File.ReadAllBytes(path)), Is.EqualTo(SHA256.HashData(data)));
    }
}
