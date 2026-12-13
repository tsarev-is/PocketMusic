using System.Buffers.Binary;
using System.Text;
using PocketMusic.Core.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The fragmented MP4 that yt-dlp without ffmpeg writes for an HLS stream of SoundCloud becomes a plain MP4 with the real duration.
/// </summary>
public sealed class FragmentedMp4Tests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "fmp4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private static List<(string Type, int Start, int End)> Boxes(byte[] data, int start, int end)
    {
        var boxes = new List<(string, int, int)>();
        for (var at = start; at + 8 <= end;)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
            boxes.Add((Encoding.ASCII.GetString(data, at + 4, 4), at, at + size));
            at += size;
        }

        return boxes;
    }

    private static (int Start, int End) Path(byte[] data, params string[] types)
    {
        var (start, end) = (0, data.Length);
        foreach (var type in types)
        {
            var box = Boxes(data, start, end).Single(b => b.Type == type);
            (start, end) = (box.Start + 8, box.End);
        }

        return (start, end);
    }

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));

    [Test]
    public void TheFixture_IsWhatTheExtractorWrites()
    {
        var data = File.ReadAllBytes(AudioFiles.Fixture("hls-fmp4.m4a"));

        Assert.That(Boxes(data, 0, data.Length).Count(b => b.Type == "moof"), Is.EqualTo(4));
        var mvhd = Path(data, "moov", "mvhd");
        Assert.That(U32(data, mvhd.Start + 16), Is.Zero, "the header says the track lasts 0 s");
    }

    [Test]
    public void AFragmentedFile_BecomesAPlainFileWithItsWholeDuration()
    {
        var path = AudioFiles.Copy("hls-fmp4.m4a", System.IO.Path.Combine(_folder, "track.m4a"));
        var before = File.ReadAllBytes(path);

        Assert.That(FragmentedMp4.Flatten(path), Is.True);

        var data = File.ReadAllBytes(path);
        var top = Boxes(data, 0, data.Length).Select(b => b.Type).ToList();
        Assert.That(top, Is.EqualTo(new[] { "ftyp", "moov", "mdat" }), "one header first, one block of samples, no fragments");
        Assert.That(Boxes(data, Path(data, "moov").Start, Path(data, "moov").End).Select(b => b.Type), Has.None.EqualTo("mvex"));
        var mvhd = Path(data, "moov", "mvhd");
        Assert.That(U32(data, mvhd.Start + 16) / (double)U32(data, mvhd.Start + 12), Is.EqualTo(6.0).Within(0.1), "the movie lasts 6 s");
        var mdhd = Path(data, "moov", "trak", "mdia", "mdhd");
        Assert.That(U32(data, mdhd.Start + 16) / (double)U32(data, mdhd.Start + 12), Is.EqualTo(6.0).Within(0.1));
        var stsz = Path(data, "moov", "trak", "mdia", "minf", "stbl", "stsz");
        var count = (int)U32(data, stsz.Start + 8);
        Assert.That(count, Is.EqualTo(260), "every AAC frame of the four fragments (6 s · 44100 / 1024, with the priming frame)");

        // The samples are the same bytes in the same order.
        var mdat = Boxes(data, 0, data.Length).Single(b => b.Type == "mdat");
        var payload = data[(mdat.Start + 8)..mdat.End];
        var original = Boxes(before, 0, before.Length).Where(b => b.Type == "mdat").SelectMany(b => before[(b.Start + 8)..b.End]).ToArray();
        Assert.That(payload, Is.EqualTo(original));
        var stco = Path(data, "moov", "trak", "mdia", "minf", "stbl", "stco");
        Assert.That(U32(data, stco.Start + 8), Is.EqualTo(mdat.Start + 8), "the first chunk starts where the samples start");

        Assert.That(new ATL.Track(path).DurationMs, Is.EqualTo(6_000).Within(100), "a reader of the header sees the whole track");
    }

    [TestCase("plain.m4a", TestName = "A plain MP4 stays as it is")]
    [TestCase("plain.mp3", TestName = "Another container stays as it is")]
    [TestCase("truncated.mp3", TestName = "A broken file stays as it is")]
    public void AFileThatIsNotFragmented_IsNotTouched(string fixture)
    {
        var path = AudioFiles.Copy(fixture, System.IO.Path.Combine(_folder, fixture));
        var before = File.ReadAllBytes(path);

        Assert.That(FragmentedMp4.Flatten(path), Is.False);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
    }

    [Test]
    public void AFragmentedFileCutInTheMiddle_IsNotTouched()
    {
        var whole = File.ReadAllBytes(AudioFiles.Fixture("hls-fmp4.m4a"));
        var path = System.IO.Path.Combine(_folder, "cut.m4a");
        File.WriteAllBytes(path, whole[..(whole.Length - 3000)]);

        Assert.That(FragmentedMp4.Flatten(path), Is.False, "a fragment that runs past the end of the file is not guessed");
        Assert.That(File.ReadAllBytes(path), Has.Length.EqualTo(whole.Length - 3000));
    }
}
