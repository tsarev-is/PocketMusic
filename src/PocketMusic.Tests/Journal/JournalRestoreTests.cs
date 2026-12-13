using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// A restore replaces <c>library.db</c> under the journal, Continue and ♥: their state is read again from the restored database.
/// </summary>
public sealed class JournalRestoreTests
{
    private const string Password = "correct horse";

    [Test]
    public async Task Restore_ReloadsFavoritesContinueAndJournalSessionFromTheRestoredDatabase()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var events = new PlayEventRepository(library.Writer);
        var resumeRepo = new ResumePointRepository(library.Writer);
        var playlists = new DatabaseContinuePlaylistSource(library.Database);
        var journal = new ListeningJournal(events, library.Time, NullLogger<ListeningJournal>.Instance);
        var resumeStore = new ResumePointStore(resumeRepo, library.Time, NullLogger<ResumePointStore>.Instance, library.Database, playlists);
        using var continueService = new ContinueService(
            library.Database,
            resumeRepo,
            resumeStore,
            library.Events,
            playlists,
            new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem()),
            DispatchProxy.Create<IPlaybackService, NoPlayback>(),
            NullLogger<ContinueService>.Instance);
        using var favorites = new FavoritesService(
            library.Writer, new ReactionSignalService(new FeedbackRepository(library.Writer), library.Time), library.Events);

        // The snapshot: ♥ on track 1 (seeded), album of track 1 in Continue, history ending with track 2 in session seed-s1.
        var releaseId = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = 1"));
        var now = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await resumeRepo.UpsertAsync(new ResumePointRecord(ResumeObjectType.Album, releaseId, 1, 0, 50_000, false, null, now));
        await journal.RecoverAsync();
        await favorites.EnsureLoadedAsync();
        var continueInSnapshot = await continueService.GetRecentAsync();
        Assert.That(continueInSnapshot.Select(i => (i.ObjectType, i.ObjectId)), Does.Contain((ResumeObjectType.Album, releaseId)));
        await fixture.Service.RunNowAsync();

        // After the snapshot: ♥ moves to track 2, Continue is emptied, track 3 is played in the same session.
        await favorites.RemoveAsync(1);
        await favorites.AddAsync(2, PlaybackSurfaces.NowPlaying);
        await library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM resume_point"));
        Assert.That(await continueService.GetRecentAsync(), Is.Empty);
        Play(journal, library.Time, entryId: 1, trackId: 3);
        await journal.FlushAsync();
        Assert.That((await events.GetLatestAsync())!.TrackId, Is.EqualTo(3));

        var status = await CreateRestore(fixture, new JournalRestoreParticipant(journal, resumeStore, continueService, favorites))
            .RestoreAsync(SnapshotCatalog.Preferred(fixture.Catalog.Scan(fixture.BackupDirectory))!, Password, includeHistory: true);
        Assert.That(status, Is.EqualTo(RestoreStatus.Ready));

        // The next play continues the restored history, not the replaced one.
        Play(journal, library.Time, entryId: 2, trackId: 1);
        await journal.FlushAsync();
        var latest = (await events.GetLatestAsync())!;

        Assert.Multiple(() =>
        {
            Assert.That(favorites.IsTrackFavorite(1), Is.True, "♥ of the snapshot");
            Assert.That(favorites.IsTrackFavorite(2), Is.False, "♥ set after the snapshot is gone");
            Assert.That(continueService.Items.Select(i => (i.ObjectType, i.ObjectId)), Does.Contain((ResumeObjectType.Album, releaseId)));
            Assert.That(library.Count("SELECT COUNT(*) FROM listen_stats"), Is.EqualTo(1));
            Assert.That(latest.TrackId, Is.EqualTo(1));
            Assert.That(latest.SessionId, Is.EqualTo("seed-s1"));
            Assert.That(latest.PrevTrackId, Is.EqualTo(2), "the last track of the restored history, not track 3");
        });
    }

    private static void Play(ListeningJournal journal, FakeTimeProvider time, long entryId, long trackId)
    {
        journal.SoundStarted(
            new QueueEntry(entryId, trackId, QueuePart.Source, 0, new QueueOrigin(PlaybackSurfaces.Album, "1", PlaybackInitiator.User)),
            0,
            200_000);
        for (var second = 1; second <= 10; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            journal.Tick(second * 1_000L);
        }

        journal.Stopped();
    }

    private static RestoreService CreateRestore(BackupFixture fixture, IRestoreParticipant participant)
    {
        var data = fixture.Data;
        var builder = new RestoreBuilder(
            data.Library.Database, new MigrationRunner(TestSchema.Migrations()), data.Directories, data.Library.Storage, fixture.Keys,
            new FileBinder(data.Files), data.Library.Time, NullLogger<RestoreBuilder>.Instance, new Core.Platform.LocalFileSystem());
        var switcher = new RestoreSwitcher(
            data.Library.Writer, data.Directories, fixture.Keys, [participant], new NoCrashPoint(), NullLogger<RestoreSwitcher>.Instance);
        return new RestoreService(fixture.Catalog, builder, switcher, data.Library.Storage, data.Directories, data.Files, data.Library.Database);
    }

    /// <summary>
    /// The playback transport is not used: nothing is resumed from Continue here.
    /// </summary>
    public class NoPlayback : DispatchProxy
    {
        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
