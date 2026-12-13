using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Follow;

public sealed class FollowDataTests
{
    [Test]
    public async Task ADatabaseOfRelease040KeepsItsSubscriptionsWithTheDefaultsAndTheChannelOfTheTransfer()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-follow-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var connection = Open(path))
            {
                await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)).ApplyAsync(connection, CancellationToken.None);
                connection.Execute("""
                    INSERT INTO artist (id, name, name_norm, sort_name, followed) VALUES (1, 'Radiohead', 'radiohead', 'radiohead', 1),
                        (2, 'Björk', 'bjork', 'bjork', 0);
                    INSERT INTO transfer_follow_channel (artist_id, channel_id) VALUES (1, 'UCradiohead');
                    INSERT INTO external_item (source, source_id, title, created_at, kind, origin) VALUES ('Edition', 'e1', 'OK Computer', 1, 'release', 'discography');
                    """);
            }

            using (var connection = Open(path))
            {
                await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);
                var artist = connection.Query("""
                    SELECT followed, follow_auto_download, follow_types, follow_since_date, follow_source, follow_source_id FROM artist WHERE id = 1
                    """, r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3), r.GetString(4), r.GetString(5))).Single();
                Assert.Multiple(() =>
                {
                    Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(new MigrationRunner().LatestVersion));
                    Assert.That(artist, Is.EqualTo((1L, 0L, 3L, true, "YouTubeMusic", "UCradiohead")), "radar only, albums and EP, the channel kept");
                    Assert.That(connection.Scalar<string>("SELECT follow_source FROM artist WHERE id = 2"), Is.Null);
                    Assert.That(connection.Scalar<string>("SELECT origin FROM external_item"), Is.EqualTo("discography"));
                    Assert.That(() => connection.Execute(
                        "INSERT INTO external_item (source, source_id, title, created_at, kind, origin) VALUES ('Edition', 'e2', 'Kid A', 1, 'release', 'subscription')"),
                        Throws.Nothing, "a wishlist entry «из подписки»");
                    Assert.That(TableClasses.Classify("follow_release"), Is.EqualTo(TableClass.Open));
                });
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Test]
    public async Task TheIndexOfTheReplacementCandidatesIsMadeOnAFreshLibraryAndOnARelease040Library()
    {
        var fresh = Path.Combine(Path.GetTempPath(), "pocketmusic-index-" + Guid.NewGuid().ToString("N") + ".db");
        var upgraded = Path.Combine(Path.GetTempPath(), "pocketmusic-index-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var connection = Open(fresh))
                await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);
            using (var connection = Open(upgraded))
            {
                await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)).ApplyAsync(connection, CancellationToken.None);
                // A library of 0.4.0 lacks the index: its 0030 named it as 0013 had named another one.
                connection.Execute("DROP INDEX IF EXISTS ix_download_job_replacement");
            }

            using (var connection = Open(upgraded))
                await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

            static string[] Indexes(string path)
            {
                using var connection = Open(path);
                return connection.Query("SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='download_job' AND name LIKE 'ix_%' ORDER BY name",
                    r => r.GetString(0)).ToArray();
            }

            Assert.Multiple(() =>
            {
                Assert.That(Indexes(fresh), Does.Contain("ix_download_job_replacement").And.Contain("ix_download_job_target"));
                Assert.That(Indexes(upgraded), Is.EqualTo(Indexes(fresh)));
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(fresh);
            File.Delete(upgraded);
        }
    }

    [Test]
    public async Task SubscriptionsWithTheirModeTypesAndLastKnownReleaseComeBackWithTheOpenPart()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var follows = new ArtistFollows(library.Writer, library.Time);
        var followed = await follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));
        await follows.RememberAsync(followed.Id, [new("group-ok", "OK Computer", "Album", [], "1997-05-21"), new("group-kid", "Kid A", "Album", [], "2000-10-02")]);
        await follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        await follows.SetTypesAsync(followed.Id, ReleaseTypes.Album | ReleaseTypes.Live);

        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var database = Path.Combine(work, "open.db");
        var counts = PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, database);
        var file = Path.Combine(work, "library.pmbak");
        PartBuilder.WriteOpenPart(database, file, "id-1", library.Time.GetUtcNow(), counts, privateExpected: false, work, new Core.Platform.LocalFileSystem());
        var restored = Path.Combine(work, "restored.db");
        PartBuilder.ReadOpenPart(file, restored, new Core.Platform.LocalFileSystem());

        using var connection = Open(restored);
        var artist = connection.Query("""
            SELECT followed, follow_auto_download, follow_types, follow_since_title, follow_since_date, mbid FROM artist
            """, r => (r.GetInt64(0), r.GetInt64(1), (ReleaseTypes)r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5))).Single();
        Assert.Multiple(() =>
        {
            Assert.That(artist, Is.EqualTo((1L, 1L, ReleaseTypes.Album | ReleaseTypes.Live, "Kid A", "2000-10-02", FollowAnswers.Radiohead)));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM follow_release"), Is.EqualTo(2), "the releases already known stay known");
            Assert.That(FollowDates.IsAfter("2000-05-01", artist.Item5), Is.False, "a release out before the last known one is not downloaded");
        });
        SqliteConnection.ClearPool(connection);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
