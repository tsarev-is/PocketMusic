using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// The recommendation and the list a queue entry remembers.
/// </summary>
public sealed class QueueEntryJournalTests
{
    [Test]
    public async Task AQueueEntryKeepsItsRecommendationThroughARestartAndGivesItToTheListen()
    {
        await using var library = await LibraryAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var queue = PlaybackQueue.Empty.Start(new QueueContext(new QueueSource("my_radio"), [1, 2], ExposureIds: [71, 72]), new HashSet<long>(), replace: true, seed: 1);
        await store.SaveAsync(new PlaybackSnapshot(queue, 0), writeQueue: true);

        var saved = (await store.ReadAsync()).Queue;
        Assert.That(saved.Entries.Select(e => e.EffectiveOrigin.ExposureId), Is.EqualTo(new long?[] { 71, 72 }));

        var journal = new ListeningJournal(new PlayEventRepository(library.Writer), library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        journal.SoundStarted(saved.Entries[1], 2, 200_000);
        Play(library, journal, 5);
        journal.Stopped();
        await journal.FlushAsync();
        Assert.That(library.Count("SELECT exposure_id FROM play_event"), Is.EqualTo(72));
    }

    [Test]
    public async Task AQueueEntryKeepsTheEditionAndTheRowOfItsList()
    {
        await using var library = await LibraryAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var queue = PlaybackQueue.Empty.Start(new QueueContext(new QueueSource(PlaybackSurfaces.Playlist, "50"), [1, 2], ListId: "playlist:50:7", ListRows: [4, 6]),
            new HashSet<long>(), replace: true, seed: 1);
        await store.SaveAsync(new PlaybackSnapshot(queue, 0), writeQueue: true);

        var saved = (await store.ReadAsync()).Queue;

        Assert.That(saved.Entries.Select(e => (e.EffectiveOrigin.ListId, e.EffectiveOrigin.ListRow)), Is.EqualTo(new (string?, int?)[] { ("playlist:50:7", 4), ("playlist:50:7", 6) }));
    }

    private static async Task<TempLibrary> LibraryAsync()
    {
        var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= 3; i++)
            {
                c.Execute("INSERT INTO recording (id, title, duration_ms) VALUES (@i, 'Песня', 200000); INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (@i, @i, 'песня', 1)", ("@i", i));
            }
        });
        return library;
    }

    private static void Play(TempLibrary library, ListeningJournal journal, int seconds)
    {
        for (var second = 1; second <= seconds; second++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            journal.Tick(second * 1000L);
        }
    }
}
