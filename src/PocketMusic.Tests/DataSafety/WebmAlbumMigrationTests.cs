using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

public sealed class WebmAlbumMigrationTests
{
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    public async Task UpgradeOfCopiedVersion19DatabaseRestoresOnlyTheRepairSplit(bool lostAlbumArtist, bool originalPinned, bool identifiedDuringDownload)
    {
        await using var folder = await TempLibrary.CreateAsync();
        var old = new LibraryDatabase(Path.Combine(folder.Root, "legacy.db"));
        var copy = new LibraryDatabase(Path.Combine(folder.Root, "upgrade.db"));
        var migrations = new MigrationRunner();
        using var upgraded = copy.OpenConnection();
        using (var original = old.OpenConnection())
        {
            await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= (identifiedDuringDownload ? 24 : 19))).ApplyAsync(original, default);
            original.Execute("""
                INSERT INTO artist(id,name,name_norm,sort_name,kind) VALUES
                    (1,'Example Artist','example artist','example artist','normal'),(2,'Unknown','unknown','unknown','unknown');
                INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (10,'cover','folder','/Library/Example Artist/Album/cover.png','image/png');
                INSERT INTO release_group(id,title,local_key) VALUES (1,'Album','original'),(2,'Album','split');
                INSERT INTO release(id,release_group_id,title,title_norm,album_artist_id,created_at,artwork_id) VALUES
                    (1,1,'Album','album',1,10,10),(2,2,'Album','album',@artist,31,NULL),(3,NULL,'Album','album',1,35,NULL);
                WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<25)
                INSERT INTO recording(id,title) SELECT n,'Track ' || n FROM numbers;
                INSERT INTO track(id,recording_id,release_id,track_no,title_norm,added_at)
                    SELECT id,id,CASE WHEN id IN (6,9,23) THEN 2 WHEN id=25 THEN 3 ELSE 1 END,id,'track ' || id,11 FROM recording;
                INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at)
                    SELECT id,CASE WHEN id=25 THEN '/Library/Owned/Album/' ELSE '/Library/Example Artist/Album/' END || id || '.webm',
                           300,40,'webm','opus',11 FROM track;
                INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM track;
                INSERT INTO provenance(file_id,source,fetched_at) SELECT id,CASE WHEN id=25 THEN 'local_scan' ELSE 'download' END,10 FROM file;
                INSERT INTO download_job(kind,target_ref,title,artist,album,state,track_id,created_at,updated_at)
                    SELECT 'track','pocketmusic-repair:' || id || ':' || lower(hex(zeroblob(32))),title,'Example Artist','Album','imported',id,30,40
                    FROM recording WHERE id IN (6,9,23);
                INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id) VALUES
                    ('recording',6,'like',17,'tracks',6),('release_group',2,'like',17,'album',NULL);
                INSERT INTO pin(position,target_type,target_id,tap_action) VALUES (0,'release',2,'play'),(1,'release',3,'open');
                INSERT INTO pin(position,target_type,target_id,tap_action) SELECT 2,'release',1,'open' WHERE @originalPinned;
                INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,surface_type,initiated_by,route,last_checkpoint_at_utc)
                    VALUES(6,6,'session',17,0,'album','user','speaker',17);
                INSERT INTO playlist(id,name) VALUES(99,'Playlist');
                INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(99,4,6);
                INSERT INTO resume_point(object_type,object_id,track_id,source_index,position_ms,source_track_ids,updated_at_utc)
                    VALUES('album',1,8,6,800,'[1,2,3,4,5,7,8]',18),('album',2,9,1,900,'[6,9,23]',19);
                """, ("@artist", lostAlbumArtist ? 2 : 1), ("@originalPinned", originalPinned));
            if (identifiedDuringDownload)
            {
                original.Execute("""
                    UPDATE release SET mbid='aaaaaaaa-0000-4000-8000-000000000001',date='2026-10-30',created_at=100 WHERE id=1;
                    UPDATE release SET date='2026',created_at=105,artwork_id=10,release_group_id=1 WHERE id=2;
                    UPDATE release SET mbid='aaaaaaaa-0000-4000-8000-000000000002',date='2026-11-05' WHERE id=3;
                    UPDATE provenance SET source='download' WHERE file_id=25;
                    DELETE FROM download_job;
                    UPDATE recording SET title=title || ' (feat. Guest)' WHERE id IN (6,9);
                    UPDATE track SET added_at=110 WHERE id IN (6,9);
                    UPDATE track SET added_at=220 WHERE id=23;
                    UPDATE feedback SET target_id=1 WHERE target_type='release_group';
                    DELETE FROM release_group WHERE id=2;
                    """);
            }
            original.BackupDatabase(upgraded);
        }

        await migrations.ApplyAsync(upgraded, default);
        await migrations.ApplyAsync(upgraded, default);
        Assert.Multiple(() =>
        {
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM track WHERE release_id=1"), Is.EqualTo(24));
            Assert.That(upgraded.Scalar<long>("SELECT artwork_id FROM release WHERE id=1"), Is.EqualTo(10));
            if (identifiedDuringDownload)
            {
                Assert.That(upgraded.Scalar<string>("SELECT date FROM release WHERE id=1"), Is.EqualTo("2026-10-30"));
                Assert.That(upgraded.Scalar<string>("SELECT mbid FROM release WHERE id=3"),
                    Is.EqualTo("aaaaaaaa-0000-4000-8000-000000000002"));
            }
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM release WHERE id=2"), Is.Zero);
            Assert.That(upgraded.Scalar<long>("SELECT release_id FROM track WHERE id=25"), Is.EqualTo(3));
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM feedback WHERE kind='like' AND target_type='recording' AND target_id=6"), Is.EqualTo(1));
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM feedback WHERE kind='like' AND target_type='release_group' AND target_id=1"), Is.EqualTo(1));
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM feedback WHERE target_type='release_group' AND target_id=2"), Is.Zero);
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM release_group WHERE id=2"), Is.Zero);
            Assert.That(upgraded.Query("SELECT target_id,tap_action FROM pin ORDER BY position",
                r => (r.GetInt32(0), r.GetString(1))),
                Is.EqualTo(originalPinned ? new[] { (3, "open"), (1, "open") } : new[] { (1, "play"), (3, "open") }));
            Assert.That(upgraded.Scalar<long>("SELECT count(*) FROM play_event WHERE track_id=6 AND recording_id=6"), Is.EqualTo(1));
            Assert.That(upgraded.Scalar<long>("SELECT track_id FROM playlist_item WHERE playlist_id=99 AND pos=4"), Is.EqualTo(6));
            Assert.That(upgraded.Query("SELECT object_id,track_id,source_index,position_ms,source_track_ids FROM resume_point",
                r => (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetStringOrNull(4))),
                Is.EqualTo(new[] { (1, 9, 8, 900, (string?)null) }));
        });
        Assert.That(old.Read(c => c.Scalar<long>("SELECT count(*) FROM track WHERE release_id=2")), Is.EqualTo(3));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoredAlbumInheritsThePublishedCoverAndItsProvenance(bool downloadArtworkAlreadyApplied)
    {
        await using var folder = await TempLibrary.CreateAsync();
        var database = new LibraryDatabase(Path.Combine(folder.Root, "split.db"));
        using var connection = database.OpenConnection();
        var scripts = MigrationRunner.LoadEmbedded();
        var previous = scripts.Where(m => m.Version <= 25);
        if (downloadArtworkAlreadyApplied)
            previous = previous.Append(scripts.Single(m => m.Name == "download_artwork") with { Version = 26 });
        await new MigrationRunner(previous).ApplyAsync(connection, default);
        var provider = downloadArtworkAlreadyApplied ? "download-release" : "ytmusic";
        var reference = downloadArtworkAlreadyApplied ? "YouTubeMusic:MPREb_split" : "MPREb_split";
        connection.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(1,'Artist','artist','artist');
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (10,'cover','folder','/covers/album.jpg','image/jpeg');
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at,date,artwork_id) VALUES
                (1,'Album','album',1,10,'2026-10-30',NULL),(2,'Album','album',1,11,'2026',10);
            INSERT INTO cover_origin(release_id,artwork_id,provider,ref,sha256,app_managed) VALUES(2,10,@provider,@ref,'cover',1);
            INSERT INTO recording(id,title) VALUES (1,'First'),(2,'Second');
            INSERT INTO track(id,recording_id,release_id,title_norm,added_at) VALUES (1,1,1,'first',10),(2,2,2,'second',11);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at)
                VALUES (1,'/Library/Artist/Album/first.webm',300,10,'webm','opus',10),
                       (2,'/Library/Artist/Album/second.webm',300,11,'webm','opus',11);
            INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM track;
            INSERT INTO provenance(file_id,source,fetched_at) SELECT id,'download',10 FROM file;
            """, ("@provider", provider), ("@ref", reference));

        var merged = new MigrationRunner();
        Assert.That(merged.GetPending(connection).Any(m => m.Name == "download_artwork"), Is.EqualTo(!downloadArtworkAlreadyApplied));
        await merged.ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Scalar<int>($"SELECT version FROM {MigrationRunner.RecordTable} WHERE name='download_artwork'"),
                Is.EqualTo(31));
            Assert.That(connection.Query("SELECT release_id FROM track ORDER BY id", row => row.GetInt64(0)), Is.EqualTo(new long[] { 1, 1 }));
            Assert.That(connection.Scalar<long>("SELECT artwork_id FROM release WHERE id=1"), Is.EqualTo(10));
            Assert.That(connection.Query("SELECT release_id,artwork_id,provider,ref,app_managed FROM cover_origin",
                row => (row.GetInt64(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.GetBoolean(4))),
                Is.EqualTo(new[] { (1L, 10L, provider, reference, true) }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UpgradeOfTheSourceEditionSchemaPreservesExplicitEditions(bool distinctEditions)
    {
        await using var folder = await TempLibrary.CreateAsync();
        var database = new LibraryDatabase(Path.Combine(folder.Root, "editions.db"));
        using var connection = database.OpenConnection();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 25)).ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name,kind) VALUES(1,'Example Artist','example artist','example artist','normal');
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (10,'cover','folder','/Library/Artist/Album/cover.png','image/png');
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at,date,source_edition,edition_artwork_id) VALUES
                (1,'Album','album',1,10,'2026-10-30',@firstEdition,NULL),
                (2,'Album','album',1,11,'2026','YouTubeMusic:edition-two',10);
            INSERT INTO recording(id,title) VALUES (1,'First'),(2,'Second');
            INSERT INTO track(id,recording_id,release_id,title_norm,added_at) VALUES (1,1,1,'first',10),(2,2,2,'second',11);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at)
                VALUES (1,'/Library/Artist/Album/first.webm',300,10,'webm','opus',10),
                       (2,'/Library/Artist/Album/second.webm',300,11,'webm','opus',11);
            INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM track;
            INSERT INTO provenance(file_id,source,fetched_at) SELECT id,'download',10 FROM file;
            """, ("@firstEdition", distinctEditions ? "YouTubeMusic:edition-one" : null));

        await new MigrationRunner().ApplyAsync(connection, default);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT release_id FROM track ORDER BY id", row => row.GetInt64(0)),
                Is.EqualTo(distinctEditions ? new long[] { 1, 2 } : [1, 1]));
            Assert.That(connection.Query("SELECT source_edition FROM release ORDER BY id", row => row.GetString(0)),
                Is.EqualTo(distinctEditions ? new[] { "YouTubeMusic:edition-one", "YouTubeMusic:edition-two" } : ["YouTubeMusic:edition-two"]));
            Assert.That(connection.Scalar<long>("SELECT edition_artwork_id FROM release WHERE source_edition='YouTubeMusic:edition-two'"), Is.EqualTo(10));
        });
    }
}
