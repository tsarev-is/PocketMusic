using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.DataSafety;

public sealed class CollectionPathRepairTests
{
    [Test]
    public async Task PublicationUsesTheSpellingOfAnExistingArtistDirectory()
    {
        await using var rig = await DataSafetyFixture.CreateAsync();
        Directory.CreateDirectory(rig.Library.Lib("Монеточка"));
        var result = await rig.Publisher.PublishAsync(rig.Share(rig.Stage("Song", "монеточка", "Album", 1)));

        Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
        Assert.That(result.TargetPath, Does.StartWith(rig.Library.Lib("Монеточка") + Path.DirectorySeparatorChar));
        Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file")), Is.EqualTo(result.TargetPath));
        Assert.That(File.Exists(result.TargetPath), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UpgradeRepairsAStalePathAndDiscardableScanDuplicate(bool scanDuplicate)
    {
        await using var rig = await DataSafetyFixture.CreateAsync();
        var result = await rig.Publisher.PublishAsync(new(PublishKind.Download,
            rig.Stage("Song", "Монеточка", "Album", 1), Staging: true, ProvenanceSourceId: "YouTubeMusic:OldVideo001"));
        var actual = result.TargetPath!;
        var stale = actual.Replace("Монеточка", "монеточка", StringComparison.Ordinal);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET path=@path,publish_state='missing'", ("@path", stale));
            c.Execute("UPDATE publish_job SET target_path=@path", ("@path", stale));
            c.Execute("""
                INSERT INTO file_swap (kind,state,track_id,expected_file_id,expected_sha256,expected_mtime,previous_path,created_at)
                SELECT 'repair','pending',tf.track_id,f.id,f.sha256,f.mtime,f.path,1
                FROM file f JOIN track_file tf ON tf.file_id=f.id WHERE f.path=@path
                """, ("@path", stale));
            if (!scanDuplicate)
                return;
            var artist = c.Insert("INSERT INTO artist (name,name_norm,sort_name,kind) VALUES ('Unknown','unknown','unknown','unknown')");
            var release = c.Insert("INSERT INTO release (title,title_norm,album_artist_id,created_at) VALUES ('Scan Album','scan album',@artist,0)", ("@artist", artist));
            var recording = c.Insert("INSERT INTO recording (title) VALUES ('Scan')");
            var track = c.Insert("INSERT INTO track (recording_id,release_id,title_norm,added_at) VALUES (@recording,@release,'scan',0)",
                ("@recording", recording), ("@release", release));
            var file = c.Insert("""
                INSERT INTO file (path,size,mtime,sha256,container,codec,tags_read_at)
                SELECT @actual,size,mtime,sha256,container,codec,tags_read_at FROM file WHERE path=@stale
                """, ("@actual", actual), ("@stale", stale));
            c.Execute("INSERT INTO track_file (track_id,file_id,is_primary) VALUES (@track,@file,1)", ("@track", track), ("@file", file));
        });

        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            MigrationRunner.LoadEmbedded().Single(m => m.Name == "repair_collection_path_case").Sql));
        await new CollectionPathRepair(rig.Library.Writer, rig.Library.Storage, rig.Files).RunAsync(default);

        Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM v_track_playable_file WHERE track_id=@track", ("@track", result.TrackId))), Is.EqualTo(actual));
        Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT target_path FROM publish_job")), Is.EqualTo(actual));
        Assert.That(rig.Library.Read(c => c.Query("SELECT state,previous_path FROM file_swap",
            r => (r.GetString(0), r.GetString(1))).Single()), Is.EqualTo(("pending", actual)));
        Assert.That(rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        Assert.That(rig.Library.Count("SELECT count(*) FROM release"), Is.EqualTo(1));
        Assert.That(rig.Library.Count("SELECT count(*) FROM file"), Is.EqualTo(1));
        Assert.That(await rig.Library.AppState.IsSetAsync(CollectionPathRepair.Pending), Is.False);
    }
}
