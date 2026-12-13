using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Settings;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Settings;

public sealed class StorageSettingsTests
{
    [Test]
    public async Task CountsPublishedFilesAndTracksAndReadsTrashAndHiddenItems()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        await library.IndexAsync(library.Lib("track.mp3"), new Core.Library.Tags.TagSnapshot { Title = "Track", Album = "Album" });
        await library.IndexAsync(library.Lib("missing.mp3"), new Core.Library.Tags.TagSnapshot { Title = "Missing" });
        await library.Writer.ExecuteAsync(db =>
        {
            db.Execute("UPDATE file SET size = 42100000000 WHERE path LIKE '%track.mp3'");
            db.Execute("UPDATE file SET publish_state = 'missing' WHERE path LIKE '%missing.mp3'");
        });
        var cache = new SettingsCache(Path.Combine(library.Root, "cache"), library.Thumbnails, () => { }, library.Log.For<SettingsCache>());
        var storage = new StorageSettings(library.Writer, library.Storage, new LocalFileSystem(), library.Purger, cache);

        var usage = await storage.ReadUsageAsync();
        Assert.That(usage.TotalBytes, Is.GreaterThanOrEqualTo(usage.FreeBytes).And.GreaterThan(0), "the size of the volume");
        Assert.That(SettingsText.Usage(usage.CollectionBytes, usage.TrackCount), Is.EqualTo("42,1 ГБ · 1 трек"));
        Assert.That(SettingsText.Usage(42_100_000_000, 5120), Is.EqualTo("42,1 ГБ · 5\u00a0120 треков"));
        Assert.That(SettingsText.Size(18_300_000_000), Is.EqualTo("18,3 ГБ"));

        await library.Commands.HideTracksAsync([1]);
        var release = library.Count("SELECT release_id FROM track WHERE id = 1");
        await library.Commands.HideReleaseAsync(release);
        var hidden = await storage.ReadItemsAsync(trash: false);
        Assert.Multiple(() =>
        {
            Assert.That(hidden.Tracks.Single().Title, Is.EqualTo("Track"));
            Assert.That(hidden.Albums.Single().Title, Is.EqualTo("Album"));
        });
        await library.Commands.TrashTracksAsync([1]);
        var trashed = await storage.ReadItemsAsync(trash: true);
        Assert.That(trashed.Tracks.Single().TrashedAt, Is.EqualTo(library.Time.GetUtcNow()));
        Assert.That((await storage.ReadUsageAsync()).TrashBytes, Is.EqualTo(42_100_000_000L));
        library.Storage.HasCollectionAccess = false;
        Assert.That((await storage.ReadUsageAsync()).HasAccess, Is.False);
    }

    [Test]
    public async Task ClearingCacheKeepsDatabaseBackupsAndImportStaging()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var root = Path.Combine(library.Root, "cache");
        var thumbnail = Put(library.Thumbnails.Directory, "cover.jpg", 11);
        var stream = Put(Path.Combine(root, "media"), "stream", 19);
        var staging = Put(fixture.Directories.StagingDirectory, "incoming.mp3", 29);
        var backup = Put(Path.Combine(library.CollectionRoot, ".backup"), "library.pmbak", 39);

        var resets = 0;
        var cache = new SettingsCache(root, library.Thumbnails, () => resets++, library.Log.For<SettingsCache>());
        Assert.That(await cache.ReadAsync(), Is.EqualTo(30));
        Assert.That(await cache.ClearAsync(), Is.EqualTo(30));
        Assert.That(await cache.ReadAsync(), Is.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(resets, Is.EqualTo(1));
            Assert.That(library.Thumbnails.Generation, Is.EqualTo(1));
            Assert.That(File.Exists(thumbnail) || File.Exists(stream), Is.False);
            Assert.That(File.Exists(staging) && File.Exists(backup) && File.Exists(library.Database.Path), Is.True);
        });

    }

    [Test]
    public async Task CacheCleanupCountsBothDirectoriesWhenMediaDeletionPartiallyFails()
    {
        await using var fixture = await DataSafetyFixture.CreateAsync();
        var library = fixture.Library;
        var root = Path.Combine(library.Root, "cache");
        var media = Path.Combine(root, "media");
        Put(library.Thumbnails.Directory, "cover.jpg", 11);
        var firstStream = Put(media, "first", 19);
        var secondStream = Put(media, "second", 23);
        var resets = 0;
        var cache = new SettingsCache(root, library.Thumbnails, () => resets++, library.Log.For<SettingsCache>(), directory =>
        {
            if (directory != media)
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            File.Delete(firstStream);
            throw new UnauthorizedAccessException("Injected failure while clearing the second file.");
        });

        Assert.That(await cache.ClearAsync(), Is.EqualTo(30));
        Assert.That(await cache.ReadAsync(), Is.EqualTo(23));
        Assert.That(resets, Is.EqualTo(1));
        Assert.That(File.Exists(secondStream), Is.True);
    }

    [Test]
    public async Task UndoRestorePreservesTheOriginalTrashDateAndDoesNotResetAnAlreadyTrashedTrack()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.IndexAsync(library.Lib("track.mp3"), new Core.Library.Tags.TagSnapshot { Title = "Track" });
        var original = library.Time.GetUtcNow();
        await library.Commands.TrashTracksAsync([1]);

        library.Time.Advance(TimeSpan.FromDays(16));
        await library.Commands.RestoreTracksAsync([1]);
        await library.Commands.UndoRestoreTrackAsync(1, original);
        Assert.That(library.Count("SELECT trashed_at FROM track WHERE id = 1 AND state = 'trashed'"),
            Is.EqualTo(original.ToUnixTimeMilliseconds()));

        await library.Commands.RestoreTracksAsync([1]);
        await library.Commands.TrashTracksAsync([1]);
        await library.Commands.UndoRestoreTrackAsync(1, original);
        Assert.That(library.Count("SELECT trashed_at FROM track WHERE id = 1 AND state = 'trashed'"),
            Is.EqualTo(library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    private static string Put(string directory, string name, int bytes)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }
}
