using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// «Не учитывать эту сессию» as the journal applies it, and the recommendation a queue entry remembers.
/// </summary>
public sealed class ExcludedSessionJournalTests
{
    [Test]
    public async Task ListensAreMarkedFromTheSwitchUntilTheStop()
    {
        await using var library = await LibraryAsync();
        using var session = new ExcludedSession(library.Time);
        var repository = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(repository, library.Time, NullLogger<ListeningJournal>.Instance, excluded: session);
        await journal.RecoverAsync();

        // Switched on in the middle of the first track: the whole listen is not counted.
        Start(journal, 1);
        Play(library, journal, 10);
        session.Set(true);
        Play(library, journal, 20, from: 10);
        journal.Transition(Entry(2), JournalTransitionIntent.SkipNext);
        Start(journal, 2);
        Play(library, journal, 10);
        journal.Stopped();
        Assert.That(session.IsActive, Is.False, "a stop ends the mode");

        Start(journal, 3);
        Play(library, journal, 10);
        session.Set(true);
        journal.Transition(null, JournalTransitionIntent.Completed);
        Assert.That(session.IsActive, Is.False, "the end of the queue ends the mode");

        Start(journal, 1);
        Play(library, journal, 10);
        journal.Stopped();
        await journal.FlushAsync();

        Assert.That(library.Read(c => c.Query("SELECT track_id, excluded FROM play_event ORDER BY id", r => (r.GetInt64(0), r.GetBoolean(1)))),
            Is.EqualTo(new[] { (1L, true), (2L, true), (3L, true), (1L, false) }));
    }

    [TestCase(5, true)]
    [TestCase(60, false)]
    public async Task TheModeLastsWhileARadioLooksForTheTrackAfterADislikedOne(int seconds, bool lasts)
    {
        await using var library = await LibraryAsync();
        using var session = new ExcludedSession(library.Time);
        var journal = new ListeningJournal(new PlayEventRepository(library.Writer), library.Time, NullLogger<ListeningJournal>.Instance, excluded: session);
        await journal.RecoverAsync();
        var playback = new CoordinatorPlayback(journal: journal);
        var radio = RadioSeed.MyRadio.ToSource("Моё радио");
        playback.Engine.PlayContext(new QueueContext(radio, [1], Order: QueueOrder.App));
        session.Set(true);

        playback.Engine.SkipForReaction(playback.State.Queue.Current!.EntryId);
        Assert.That((playback.State.IsPlaying, session.IsActive, playback.Engine.NeedsTick), Is.EqualTo((false, true, true)));

        playback.Clock.Advance(TimeSpan.FromSeconds(seconds));
        playback.Engine.Tick();
        var current = playback.State.Queue.Current!;
        playback.Engine.Refill(new QueueRefill(QueuePart.Source, radio, current.EntryId, [new(2, new QueueOrigin(RecommendationSurfaces.MyRadio, null))], Replace: true));
        Assert.That((playback.State.IsPlaying, session.IsActive, playback.State.Queue.Current!.TrackId), Is.EqualTo((lasts, lasts, lasts ? 2L : 1L)));
    }

    [Test]
    public async Task AnotherLibraryEndsTheModeAlsoWhileARadioLooksForATrack()
    {
        await using var library = await LibraryAsync();
        using var session = new ExcludedSession(library.Time);
        var journal = new ListeningJournal(new PlayEventRepository(library.Writer), library.Time, NullLogger<ListeningJournal>.Instance, excluded: session);
        await journal.RecoverAsync();
        var playback = new CoordinatorPlayback(journal: journal);
        playback.Engine.PlayContext(new QueueContext(RadioSeed.MyRadio.ToSource("Моё радио"), [1], Order: QueueOrder.App));
        session.Set(true);
        playback.Engine.SkipForReaction(playback.State.Queue.Current!.EntryId);

        playback.Engine.Reset();
        Assert.That((session.IsActive, playback.Engine.NeedsTick), Is.EqualTo((false, false)));
    }

    [Test]
    public async Task TwoHoursWithoutMusicEndTheMode()
    {
        await using var library = await LibraryAsync();
        using var session = new ExcludedSession(library.Time);
        var journal = new ListeningJournal(new PlayEventRepository(library.Writer), library.Time, NullLogger<ListeningJournal>.Instance, excluded: session);
        await journal.RecoverAsync();
        session.Set(true);
        Start(journal, 1);
        Play(library, journal, 10);
        journal.Paused(PauseReason.User, 10_000);
        library.Time.Advance(TimeSpan.FromHours(2.1));
        Assert.That(session.IsActive, Is.False);

        Start(journal, 2);
        Play(library, journal, 10);
        journal.Stopped();
        await journal.FlushAsync();

        Assert.That(library.Read(c => c.Query("SELECT excluded FROM play_event ORDER BY id", r => r.GetBoolean(0))), Is.EqualTo(new[] { true, false }));
    }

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

    private static QueueEntry Entry(long track) => new(track, track, QueuePart.Source, 0, QueueOrigin.Default);

    private static void Start(ListeningJournal journal, long track) => journal.SoundStarted(Entry(track), track, 200_000);

    private static void Play(TempLibrary library, ListeningJournal journal, int to, int from = 0)
    {
        for (var second = from + 1; second <= to; second++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            journal.Tick(second * 1000L);
        }
    }

    [Test]
    public async Task AModeSwitchedOnDuringATrackSurvivesTheEndOfTheProcess()
    {
        await using var library = await LibraryAsync();
        using var session = new ExcludedSession(library.Time);
        var repository = new PlayEventRepository(library.Writer);
        var journal = new ListeningJournal(repository, library.Time, NullLogger<ListeningJournal>.Instance, excluded: session);
        await journal.RecoverAsync();
        Start(journal, 1);
        Play(library, journal, 100);
        session.Set(true);
        Play(library, journal, 180, from: 100);
        await journal.FlushAsync();

        // The process ends here: nothing closes the listen, and the next start finds it open after its last checkpoint.
        var next = new ListeningJournal(new PlayEventRepository(library.Writer), library.Time, NullLogger<ListeningJournal>.Instance);
        await next.RecoverAsync();

        Assert.That(library.Read(c => c.Query("SELECT end_reason, counted, excluded FROM play_event", r => (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2)))),
            Is.EqualTo(new[] { ("killed", true, true) }));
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
}
