using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Найти обложки» and «Найти тексты»: only by a press, with progress, waiting for the network, going on after the process was unloaded.
/// </summary>
public sealed class HealthBatchTests
{
    [Test]
    public async Task FindCoversFollowsTheSwitchesOfTheOneCoverPolicy()
    {
        await using var rig = await MetadataRig.CreateAsync();
        using var batch = new HealthBatch(rig.Library.Writer, rig.CoverPolicy, null, new FakeNetwork(), new HealthSignals(), rig.Library.Time,
            NullLogger<HealthBatch>.Instance);

        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        await rig.Services.SetCoverFromSourcesAsync(true);
        Assert.That(batch.CoversEnabled, Is.True, "Cover Art Archive off and the sources on: the search goes to YouTube Music");

        await rig.Services.SetCoverFromSourcesAsync(false);
        Assert.That(batch.CoversEnabled, Is.False, "both off: «Поиск обложек выключен в настройках»");

        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        Assert.That(batch.CoversEnabled, Is.True);
    }

    [Test]
    public async Task FindLyricsWaitsForTheNetworkAndGoesOnFromWhereTheUnloadedProcessStopped()
    {
        await using var library = await TempLibrary.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            tracks.Add((await library.TrackAsync("Song " + i)).Track);
        }

        var network = new FakeNetwork { IsConnected = false };
        var finder = new FakeLyrics { [tracks[1]] = LyricsFindResult.NotFound };
        var signals = new HealthSignals();
        using (var batch = new HealthBatch(library.Writer, null, finder, network, signals, library.Time, NullLogger<HealthBatch>.Instance))
        {
            await batch.StartAsync(HealthBatchKind.Lyrics, tracks);
            await batch.WhenIdleAsync();
            Assert.That(await batch.ProgressAsync(HealthBatchKind.Lyrics), Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 0, 4, 0, true)),
                "«Ждёт сети»");
            Assert.That(finder.Asked, Is.Empty);

            network.IsConnected = true;
            finder.StopAfter = 2;
            network.Raise();
            await batch.WhenIdleAsync();
            Assert.That(finder.Asked, Is.EqualTo(tracks.Take(2)));
        }

        // The process was unloaded after two tracks: the next start asks only for the rest.
        finder.StopAfter = null;
        finder.Asked.Clear();
        HealthBatchProgress? finished = null;
        using (var batch = new HealthBatch(library.Writer, null, finder, network, signals, library.Time, NullLogger<HealthBatch>.Instance))
        {
            batch.Finished += progress => finished = progress;
            batch.Resume();
            await batch.WhenIdleAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(finder.Asked, Is.EqualTo(tracks.Skip(2)), "found lyrics are not asked for again");
            Assert.That(finished, Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 4, 4, 3, false)));
            Assert.That(finished!.NotFound, Is.EqualTo(1), "«Текста нет в LRCLIB» stays for one");
        });
    }

    [TestCase(true, TestName = "ABatchStartedWhileTheWorkerStopsIsRunByIt")]
    [TestCase(false, TestName = "ABatchStartedRightAfterTheWorkerStoppedStartsANewOne")]
    public async Task ABatchStartedAroundTheStopOfTheWorkerIsNotLeftPending(bool beforeStop)
    {
        await using var library = await TempLibrary.CreateAsync();
        var first = (await library.TrackAsync("First")).Track;
        var second = (await library.TrackAsync("Second")).Track;
        var finder = new FakeLyrics();
        using var batch = new HealthBatch(library.Writer, null, finder, new FakeNetwork(), new HealthSignals(), library.Time,
            NullLogger<HealthBatch>.Instance);
        var started = false;
        batch.BeforeStop = async _ =>
        {
            // The queue was found empty: exactly here the owner presses «Найти тексты» for another track.
            if (beforeStop && !started)
            {
                started = true;
                await batch.StartAsync(HealthBatchKind.Lyrics, [second]);
            }
        };

        await batch.StartAsync(HealthBatchKind.Lyrics, [first]);
        await batch.WhenIdleAsync();
        if (!beforeStop)
        {
            await batch.StartAsync(HealthBatchKind.Lyrics, [second]);
        }

        await batch.WhenIdleAsync();
        var progress = await batch.ProgressAsync(HealthBatchKind.Lyrics);
        Assert.Multiple(() =>
        {
            Assert.That(finder.Asked, Is.EqualTo(new[] { first, second }));
            Assert.That(progress!.Finished, Is.True, "nothing stays pending");
        });
    }

    [Test]
    public async Task RetryingOneOfTwoFailedItemsKeepsTheOutcomeOfTheOther()
    {
        await using var library = await TempLibrary.CreateAsync();
        var first = (await library.TrackAsync("First")).Track;
        var second = (await library.TrackAsync("Second")).Track;
        var finder = new FakeLyrics { [first] = LyricsFindResult.Unavailable, [second] = LyricsFindResult.Unavailable };
        using var batch = new HealthBatch(library.Writer, null, finder, new FakeNetwork(), new HealthSignals(), library.Time,
            NullLogger<HealthBatch>.Instance);
        await batch.StartAsync(HealthBatchKind.Lyrics, [first, second]);
        await batch.WhenIdleAsync();

        finder[first] = LyricsFindResult.Found;
        await batch.StartAsync(HealthBatchKind.Lyrics, [first]);
        await batch.WhenIdleAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(library.Read(c => c.Query("SELECT subject_id, state FROM health_batch_item ORDER BY subject_id",
                r => (r.GetInt64(0), r.GetString(1)))), Is.EqualTo(new[] { (first, "found"), (second, "failed") }),
                "only the retried item starts again");
            Assert.That(await batch.ProgressAsync(HealthBatchKind.Lyrics),
                Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 1, 1, 1, false)), "the counts are of the new batch");
        });
    }

    [Test]
    public async Task ATrackWhoseSearchFailedBecauseTheNetworkDroppedStaysPending()
    {
        await using var library = await TempLibrary.CreateAsync();
        var track = (await library.TrackAsync("Song")).Track;
        var network = new FakeNetwork();
        var finder = new FakeLyrics { [track] = LyricsFindResult.Unavailable };
        finder.BeforeAnswer = () => network.IsConnected = false;
        using var batch = new HealthBatch(library.Writer, null, finder, network, new HealthSignals(), library.Time, NullLogger<HealthBatch>.Instance);

        await batch.StartAsync(HealthBatchKind.Lyrics, [track]);
        await batch.WhenIdleAsync();
        Assert.That(await batch.ProgressAsync(HealthBatchKind.Lyrics), Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 0, 1, 0, true)),
            "not «не найдено»: the track is asked again when the phone is online");

        finder.BeforeAnswer = null;
        finder[track] = LyricsFindResult.Found;
        network.IsConnected = true;
        network.Raise();
        await batch.WhenIdleAsync();
        Assert.That(await batch.ProgressAsync(HealthBatchKind.Lyrics), Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 1, 1, 1, false)));
    }

    private sealed class FakeLyrics : Dictionary<long, LyricsFindResult>, ILyricsFinder
    {
        public List<long> Asked { get; } = [];

        public int? StopAfter { get; set; }

        public Action? BeforeAnswer { get; set; }

        public bool IsEnabled => true;

        public void Enable()
        {
        }

        public Task<LyricsFindResult> FindAsync(long trackId, CancellationToken cancellationToken = default)
        {
            if (StopAfter is { } stop && Asked.Count >= stop)
            {
                return Task.FromResult(LyricsFindResult.Offline);
            }

            Asked.Add(trackId);
            BeforeAnswer?.Invoke();
            return Task.FromResult(TryGetValue(trackId, out var result) ? result : LyricsFindResult.Found);
        }
    }
}
