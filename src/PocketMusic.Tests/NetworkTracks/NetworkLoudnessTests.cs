using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

public sealed class NetworkLoudnessTests
{
    private const string Copy = "YouTubeMusic:abc";

    // The beginning of a WebM file: the copy out of the cache is known by it.
    private static readonly byte[] Webm = [0x1A, 0x45, 0xDF, 0xA3, .. new byte[96]];

    [Test]
    public async Task AWholeStreamIsMeasuredOnceAndItsTrackIsLeveledAsAFile()
    {
        await using var rig = await Rig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);

        rig.Loudness.Watch(Copy, null);
        await rig.LookAsync();

        Assert.That(rig.Analyzer.Paths, Has.Count.EqualTo(1));
        Assert.That(rig.Analyzer.Paths[0], Does.EndWith(".webm"), "the analysis gets the file under its container");
        Assert.That(Directory.EnumerateFiles(rig.Folder), Is.Empty, "the copy is deleted after it");
        Assert.That(rig.Measured, Is.EqualTo(new[] { network }));
        var catalogue = new LibraryPlaybackCatalogue(rig.Taste.Library.Database, rig.Taste.Library.Storage, rig.Taste.Library.Scanner,
            new Core.Platform.LocalFileSystem());
        Assert.That(catalogue.GetTracks([network])[network].Gain, Is.EqualTo(new ReplayGainTags(-18 - -8.8, .95, null, null)));

        rig.Loudness.Watch(Copy, null);
        await rig.LookAsync();
        Assert.That(rig.Analyzer.Paths, Has.Count.EqualTo(1), "a copy is measured once");
    }

    [Test]
    public async Task AStreamIsMeasuredWhenItBecomesWholeAndALeftOneIsForgotten()
    {
        await using var rig = await Rig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await rig.Taste.NetworkTrackAsync("Другая", "Другой", id: "left");
        rig.Cache.Tracks[Copy] = (Webm[..40], Webm.Length);
        rig.Cache.Tracks["YouTubeMusic:left"] = (Webm[..40], Webm.Length);

        rig.Loudness.Watch(Copy, "YouTubeMusic:left");
        await rig.LookAsync();
        Assert.That(rig.Analyzer.Paths, Is.Empty, "a stream that is still coming waits");

        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);
        await rig.LookAsync();
        Assert.That(rig.Measured, Is.EqualTo(new[] { network }));

        rig.Clock.Advance(TimeSpan.FromMinutes(25));
        rig.Cache.Tracks["YouTubeMusic:left"] = (Webm, Webm.Length);
        await rig.LookAsync();
        Assert.That(rig.Analyzer.Paths, Has.Count.EqualTo(1), "a track left long ago is not looked at any more");
    }

    [Test]
    public async Task ADownloadedTrackAndAStreamThatCannotBeMeasuredAreLeftAlone()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await rig.Taste.NetworkTrackAsync("Своя", "Чужой", id: "own");
        await rig.Taste.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET owned_track_id = 1 WHERE id = 'YouTubeMusic:own'"));
        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);
        rig.Cache.Tracks["YouTubeMusic:own"] = (Webm, Webm.Length);
        rig.Analyzer.Fails = true;

        rig.Loudness.Watch(Copy, "YouTubeMusic:own");
        await rig.LookAsync();
        await rig.LookAsync();
        await rig.LookAsync();

        Assert.That(rig.Analyzer.Paths, Has.Count.EqualTo(2), "two tries of the stream, none of the downloaded track");
        Assert.That(rig.Measured, Is.Empty);
        Assert.That(rig.Taste.Library.Count("SELECT count(*) FROM network_track WHERE loudness_at IS NOT NULL"), Is.Zero);
    }

    [Test]
    public async Task AStreamTheAppEndedOnIsNeverDecodedAgain()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);
        rig.Analyzer.Held = true;

        rig.Loudness.Watch(Copy, null);
        await rig.LookAsync();
        using var again = new NetworkLoudness(new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance), rig.Analyzer,
            rig.Taste.Library.Writer, rig.Folder, rig.Clock, NullLogger<NetworkLoudness>.Instance);
        again.Watch(Copy, null);
        rig.Clock.Advance(NetworkLoudness.Poll);
        await again.Pending;

        Assert.That(rig.Analyzer.Paths, Has.Count.EqualTo(1), "after the next start of the app too");
        Assert.That(rig.Measured, Is.Empty, "the track stays estimated");
        Assert.That(rig.Taste.Library.Count("SELECT count(*) FROM network_track WHERE loudness_at IS NOT NULL AND loudness_lufs IS NULL"), Is.EqualTo(1));
    }

    [Test]
    public async Task WhatAnEndedAppLeftInTheFolderGoesWithTheNextStream()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);
        Directory.CreateDirectory(rig.Folder);
        await File.WriteAllBytesAsync(Path.Combine(rig.Folder, "other.cache.webm"), Webm);
        await File.WriteAllBytesAsync(Path.Combine(rig.Folder, "third.cache.part"), Webm);

        rig.Loudness.Watch(Copy, null);
        await rig.LookAsync();

        Assert.That(rig.Measured, Has.Count.EqualTo(1));
        Assert.That(Directory.EnumerateFiles(rig.Folder), Is.Empty);
    }

    [Test]
    public async Task AStreamTheAppEndedOnIsHeldBackUntilThatIsWrittenDownForItsTrack()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await rig.Taste.NetworkTrackAsync("Другая", "Другой", id: "other");
        rig.Cache.Tracks[Copy] = (Webm, Webm.Length);
        rig.Cache.Tracks["YouTubeMusic:other"] = (Webm, Webm.Length);
        var marks = Path.Combine(rig.Taste.Library.Root, "decode-guard");
        DecodeGuard Start() => new(marks, NullLogger<DecodeGuard>.Instance, path => File.Exists(path));
        async Task<string[]> RunAsync(DecodeGuard guard, string id)
        {
            var analyzer = new Measurer { Guard = guard };
            using var loudness = new NetworkLoudness(new NetworkTrackFiles(rig.Cache, NullLogger<NetworkTrackFiles>.Instance), analyzer,
                rig.Taste.Library.Writer, rig.Folder, rig.Clock, NullLogger<NetworkLoudness>.Instance, guard: guard);
            loudness.Watch(id, null);
            rig.Clock.Advance(NetworkLoudness.Poll);
            await loudness.Pending;
            return [.. analyzer.Paths.Select(path => Path.GetFileName(path))];
        }

        // The first process dies in the decoder: the file and its mark stay.
        Directory.CreateDirectory(rig.Folder);
        var file = Path.Combine(rig.Folder, "abc.cache.webm");
        await File.WriteAllBytesAsync(file, Webm);
        _ = Start().Enter("analysis", file);

        // The second one measures another stream and ends before it comes to this one.
        Assert.That(await RunAsync(Start(), "YouTubeMusic:other"), Is.EqualTo(new[] { "other.cache.webm" }));

        var third = Start();
        Assert.That(third.Held, Is.EqualTo(new[] { file }));
        Assert.That(await RunAsync(third, Copy), Is.Empty, "it is not decoded again");
        Assert.That(rig.Taste.Library.Count("SELECT count(*) FROM network_track WHERE id = 'YouTubeMusic:abc' AND loudness_at IS NOT NULL AND loudness_lufs IS NULL"), Is.EqualTo(1));
        Assert.That(Directory.EnumerateFiles(rig.Folder), Is.Empty);

        var fourth = Start();
        Assert.That(fourth.Held, Is.Empty);
        Assert.That(await RunAsync(fourth, Copy), Is.Empty);
    }

    [Test]
    public void AnUnmeasuredNetworkTrackIsTakenAsALoudMaster()
    {
        var estimated = LoudnessPlanner.Plan(LoudnessMode.Auto, true, null, null, null, null, preampDb: 1, estimate: true);

        Assert.That(estimated, Is.EqualTo(new LoudnessInfo(LoudnessBasis.Estimated, -14 - -9 + 1)));
        Assert.That(LoudnessPlanner.Plan(LoudnessMode.Auto, true, null, null, null, null).Basis, Is.EqualTo(LoudnessBasis.NoData),
            "a file waits for its analysis instead");
        Assert.That(LoudnessPlanner.Plan(LoudnessMode.Off, true, null, null, null, null, estimate: true).Basis, Is.EqualTo(LoudnessBasis.Off));
        Assert.That(LoudnessPlanner.Plan(LoudnessMode.Auto, false, null, null, null, null, estimate: true).Basis, Is.EqualTo(LoudnessBasis.Unavailable));
    }

    [Test]
    public void AMeasuredTrackPlaysAtMinusFourteenLufs()
    {
        // A master at -8.8 LUFS has the gain -9.2 dB toward -18 LUFS, the reference of ReplayGain.
        var loud = LoudnessPlanner.Plan(LoudnessMode.Auto, true, new(-9.2, .99, null, null), null, null, null);
        var quiet = LoudnessPlanner.Plan(LoudnessMode.Auto, true, new(2, .9, null, null), null, null, null);

        Assert.That(loud.GainDb, Is.EqualTo(-5.2).Within(1e-9));
        Assert.That(quiet.GainDb, Is.EqualTo(6).Within(1e-9), "a master at -20 LUFS is raised");
        Assert.That(quiet.RequiresLimiter, Is.True, "its peaks are held under full scale");
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(TasteRig taste)
        {
            Taste = taste;
            Folder = Path.Combine(taste.Library.Root, "network-loudness");
            Loudness = new(new NetworkTrackFiles(Cache, NullLogger<NetworkTrackFiles>.Instance), Analyzer, taste.Library.Writer, Folder, Clock,
                NullLogger<NetworkLoudness>.Instance);
            Loudness.Measured += Measured.AddRange;
        }

        internal TasteRig Taste { get; }

        internal FakeStreamCache Cache { get; } = new();

        internal Measurer Analyzer { get; } = new();

        internal FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 16, 1, 0, 0, TimeSpan.Zero));

        internal string Folder { get; }

        internal NetworkLoudness Loudness { get; }

        internal List<long> Measured { get; } = [];

        internal static async Task<Rig> CreateAsync() => new(await TasteRig.CreateAsync());

        /// <summary>
        /// Lets the next look happen and waits for it.
        /// </summary>
        internal async Task LookAsync()
        {
            Clock.Advance(NetworkLoudness.Poll);
            await Loudness.Pending;
        }

        public async ValueTask DisposeAsync()
        {
            Loudness.Dispose();
            await Taste.DisposeAsync();
        }
    }

    private sealed class Measurer : IAudioAnalyzer
    {
        internal List<string> Paths { get; } = [];

        internal bool Fails { get; set; }

        /// <summary>
        /// The decode guard holds the file back: the app ended while it decoded it.
        /// </summary>
        internal bool Held { get; set; }

        /// <summary>
        /// The real guard, as the decoder of the phone asks it.
        /// </summary>
        internal DecodeGuard? Guard { get; init; }

        public AudioMeasurements Analyze(string path, CancellationToken token)
        {
            Assert.That(File.Exists(path), Is.True);
            using var mark = Guard?.Enter("analysis", path);
            Paths.Add(path);
            if (Fails)
                throw new InvalidDataException("No audio track.");
            if (Held)
                throw new InvalidDataException("Held back.", new DecodeInterruptedException(path));
            return new(-8.8, .95, null, null, 200_000, []);
        }
    }
}
