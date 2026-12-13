using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Presentation;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Acquisition;

public sealed class DownloadContainerTests
{
    internal const string CuedWebm = "download-cues.webm";

    [Test]
    public async Task WritingSourceTagsKeepsWebmSeekReferencesIntact()
    {
        await using var harness = await DownloadHarness.CreateAsync();
        var job = await harness.JobAsync(await harness.EnqueueTrackAsync("cues", "A different title"));
        var path = Path.Combine(harness.StagingOf(job.Id), "audio.webm");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(AudioFiles.Fixture(CuedWebm), path);
        var files = new LocalDownloadFiles(NullLogger<LocalDownloadFiles>.Instance);

        using (var original = File.OpenRead(path))
            Assert.That(MatroskaIndex.IsIntact(original), Is.True);

        files.WriteSourceTags(path, job with { Album = "A new album title", Artist = "A new artist", ItemIndex = 5 });

        using var published = File.OpenRead(path);
        Assert.That(MatroskaIndex.IsIntact(published), Is.True);
        Assert.That(files.Sha256(path), Is.EqualTo(files.Sha256(AudioFiles.Fixture(CuedWebm))));
        var renamed = Path.ChangeExtension(path, ".mp3");
        File.Move(path, renamed);
        Assert.That(files.WriteSourceTags(renamed, job), Is.False, "the content decides if writing is supported");
        Assert.That(files.Sha256(renamed), Is.EqualTo(files.Sha256(AudioFiles.Fixture(CuedWebm))));
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.m4a")]
    [TestCase("plain.opus")]
    [TestCase(CuedWebm)]
    public async Task PublicationPreservesSeekDataAndStoresSourceTags(string fixture)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var item = DownloadHarness.Item("cues", "Source title", index: 5, album: "Source album");
        if (fixture == CuedWebm)
            item = item with { Link = new(LinkType.Track, Year: 1982, TrackNumber: 5) };
        var (id, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, item));
        h.Engine.Scripts.Enqueue(Fixture(fixture));
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        var track = h.Library.Database.Read(c => c.Query("""
            SELECT r.title,a.name,rel.title,t.track_no,f.path,f.duration_ms,rel.date
            FROM track t JOIN recording r ON r.id=t.recording_id
            JOIN recording_artist ra ON ra.recording_id=r.id JOIN artist a ON a.id=ra.artist_id
            JOIN release rel ON rel.id=t.release_id JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
            WHERE t.id=@id
            """, r => (Title: r.GetString(0), Artist: r.GetString(1), Album: r.GetString(2),
                Number: r.GetInt64(3), Path: r.GetString(4), Duration: r.GetInt64(5), Date: r.GetStringOrNull(6)),
                ("@id", job.TrackId)).Single());
        Assert.That((track.Title, track.Artist, track.Album, track.Number), Is.EqualTo((item.Title, item.Artist, item.Album, 5L)));

        var original = File.ReadAllBytes(AudioFiles.Fixture(fixture));
        var published = File.ReadAllBytes(track.Path);
        if (fixture == CuedWebm)
        {
            using var stream = new MemoryStream(published);
            Assert.That(MatroskaIndex.IsIntact(stream), Is.True);
            Assert.That(h.Files.Sha256(track.Path), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(fixture))));
            Assert.That(track.Duration, Is.EqualTo(2008).Within(1));
            Assert.That(track.Date, Is.EqualTo("1982"));

            var details = await new ShellQueries(h.Library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
            Assert.That(details!.BitrateKbps, Is.EqualTo((int)Math.Round(8.0 * published.Length / track.Duration)));
            Assert.That(FormatLabel.Of(details.Codec, details.BitrateKbps), Is.EqualTo("Opus 96"));
            return;
        }

        Assert.That(published, Is.Not.EqualTo(original));
        var tags = h.Library.Tags.Read(track.Path, h.Library.Tags.Sniff(track.Path));
        Assert.That((tags.Title, tags.Artists.Single(), tags.Album, tags.TrackNumber),
            Is.EqualTo((item.Title, item.Artist, item.Album, 5)));
        switch (Path.GetExtension(fixture))
        {
            case ".mp3":
                Assert.That(Mp3Frames(published), Is.EqualTo(Mp3Frames(original)));
                break;
            case ".m4a":
                Assert.That(Mp4Chunks(published), Is.EqualTo(Mp4Chunks(original)));
                break;
            case ".opus":
                var before = OggPackets(original);
                var after = OggPackets(published);
                Assert.That(after.Audio, Is.EqualTo(before.Audio));
                Assert.That(after.LastGranule, Is.EqualTo(before.LastGranule));
                break;
        }
    }

    [Test]
    public async Task DurationFailureChecksSourceBytesBeforeAnyTagWrite()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("short", "Short track", durationMs: 120_000);
        h.Engine.Scripts.Enqueue(Fixture(CuedWebm));
        h.Verifier.Probe = path =>
        {
            Assert.That(h.Files.Sha256(path), Is.EqualTo(h.Files.Sha256(AudioFiles.Fixture(CuedWebm))));
            return new(true, 2008);
        };
        await h.RunAsync();
        Assert.That((await h.JobAsync(id)).ErrorDetail, Is.EqualTo("duration"));
        Assert.That(h.Files.Tagged, Is.Empty);
        Assert.That(h.Publishing.Requests, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ResumedPreviouslyVerifiedWebmWithADamagedIndexIsDownloadedAgainOnce(bool replacementDamaged)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("staged", "Staged track");
        var staged = AudioFiles.Copy(CuedWebm, Path.Combine(h.StagingOf(id), "ready", "staged.webm"));
        File.WriteAllBytes(staged, [.. File.ReadAllBytes(staged), 0]);
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await h.Store.ApplyAsync(id, DownloadTrigger.Verified);
        await h.Runner.RecoverAsync(await h.JobAsync(id), DownloadTrigger.Recover);
        h.Engine.Scripts.Enqueue(Fixture(CuedWebm, damageIndex: replacementDamaged));
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
        Assert.That(File.Exists(staged), Is.False);
        Assert.That(job.State, Is.EqualTo(replacementDamaged ? DownloadState.Failed : DownloadState.Imported));
        Assert.That(job.ErrorDetail, Is.EqualTo(replacementDamaged ? "container_index" : null));
        Assert.That(h.Verifier.Calls, Is.EqualTo(replacementDamaged ? 0 : 1));
        Assert.That(h.Publishing.Requests, Has.Count.EqualTo(replacementDamaged ? 0 : 1));
    }

    [Test]
    public void MatroskaRejectsWrongSeekAndCueOffsetsAndTrailingBytes()
    {
        var original = File.ReadAllBytes(AudioFiles.Fixture(CuedWebm));
        Assert.That(MatroskaIndex.IsIntact(new MemoryStream(original)), Is.True);

        // These are the first SeekPosition and CueClusterPosition in the generated multi-cluster file.
        foreach (var marker in new[] { new byte[] { 0x53, 0xAC, 0x81 }, new byte[] { 0xF1, 0x82 } })
        {
            var damaged = original.ToArray();
            var position = damaged.AsSpan().IndexOf(marker);
            Assert.That(position, Is.GreaterThanOrEqualTo(0));
            damaged[position + marker.Length] ^= 1;
            Assert.That(MatroskaIndex.IsIntact(new MemoryStream(damaged)), Is.False);
        }
        Assert.That(MatroskaIndex.IsIntact(new MemoryStream([.. original, 0])), Is.False);
    }

    internal static FakeEngine.Script Fixture(string name, bool damageIndex = false) =>
        (unit, root, token) => Transfer(unit, root, name, damageIndex, token);

    private static async IAsyncEnumerable<EngineEvent> Transfer(DownloadUnit unit, string root, string fixture, bool damageIndex,
        [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        var track = unit.Tracks.Single();
        var folder = YtDlpProtocol.TrackFolder(unit, root, track);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fixture);
        File.Copy(AudioFiles.Fixture(fixture), path);
        if (damageIndex) File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0]);
        token.ThrowIfCancellationRequested();
        yield return new ItemStarted("251", Path.GetExtension(fixture)[1..], new FileInfo(path).Length, null, null)
            { Index = track.ItemIndex, SourceId = track.SourceId };
        yield return new ItemFinished(path, "251") { Index = track.ItemIndex, SourceId = track.SourceId };
    }

    private static List<byte[]> Mp3Frames(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.StartsWith("ID3"u8))
        {
            var tagSize = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
            data = data[(10 + tagSize)..];
        }
        if (data.Length >= 128 && data[^128..].StartsWith("TAG"u8))
            data = data[..^128];

        // The fixture uses constant-rate MPEG-1 Layer III (32 kbps at 44.1 kHz).
        var frames = new List<byte[]>();
        while (!data.IsEmpty)
        {
            Assert.That(data[0], Is.EqualTo(0xff));
            Assert.That((data[1] & 0xfe, data[2] & 0xfc), Is.EqualTo((0xfa, 0x10)));
            int size = 144 * 32_000 / 44_100 + ((data[2] >> 1) & 1);
            frames.Add(data[..size].ToArray());
            data = data[size..];
        }
        Assert.That(frames.Count, Is.GreaterThan(30));
        return frames;
    }

    private static List<byte[]> Mp4Chunks(byte[] bytes)
    {
        var media = Box(bytes, 0, bytes.Length, "mdat"u8);
        var movie = Box(bytes, 0, bytes.Length, "moov"u8);
        var track = Box(bytes, movie.Data, movie.End, "trak"u8);
        var info = Box(bytes, track.Data, track.End, "mdia"u8);
        var mediaInfo = Box(bytes, info.Data, info.End, "minf"u8);
        var samples = Box(bytes, mediaInfo.Data, mediaInfo.End, "stbl"u8);
        var offsets = Box(bytes, samples.Data, samples.End, "stco"u8);
        var chunks = new List<byte[]>();
        int count = Int(bytes, offsets.Data + 4);
        Assert.That(count, Is.Positive);
        for (var i = 0; i < count; i++)
        {
            var offset = Int(bytes, offsets.Data + 8 + 4 * i);
            var end = i + 1 == count ? media.End : Int(bytes, offsets.Data + 12 + 4 * i);
            Assert.That(offset, Is.InRange(media.Data, media.End - 1));
            Assert.That(end, Is.InRange(offset + 1, media.End));
            chunks.Add(bytes[offset..end]);
        }
        var timing = Box(bytes, samples.Data, samples.End, "stts"u8);
        chunks.Add(bytes[timing.Data..timing.End]);
        return chunks;
    }

    private static (int Data, int End) Box(byte[] bytes, int start, int end, ReadOnlySpan<byte> type)
    {
        while (start + 8 <= end)
        {
            int size = Int(bytes, start);
            Assert.That(size, Is.InRange(8, end - start));
            if (bytes.AsSpan(start + 4, 4).SequenceEqual(type)) return (start + 8, start + size);
            start += size;
        }
        throw new AssertionException("Required MP4 box was missing.");
    }

    private static int Int(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));

    private static (List<byte[]> Audio, long LastGranule) OggPackets(byte[] bytes)
    {
        var packets = new List<byte[]>();
        var sequence = 0;
        long lastGranule = 0;
        using var packet = new MemoryStream();
        for (int position = 0; position < bytes.Length;)
        {
            var header = bytes.AsSpan(position, 27);
            Assert.That(header.StartsWith("OggS"u8), Is.True);
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(header[18..]), Is.EqualTo(sequence++));
            var granule = BinaryPrimitives.ReadInt64LittleEndian(header[6..]);
            if (granule >= 0)
            {
                Assert.That(granule, Is.GreaterThanOrEqualTo(lastGranule));
                lastGranule = granule;
            }
            var lacing = bytes.AsSpan(position + 27, header[26]);
            position += 27 + lacing.Length;
            foreach (var length in lacing)
            {
                packet.Write(bytes.AsSpan(position, length));
                position += length;
                if (length == 255) continue;
                var data = packet.ToArray();
                if (!data.AsSpan().StartsWith("OpusTags"u8)) packets.Add(data);
                packet.SetLength(0);
            }
        }
        Assert.That(packet.Length, Is.Zero);
        Assert.That(lastGranule, Is.GreaterThan(48_000));
        return (packets, lastGranule);
    }
}
