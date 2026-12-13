using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The tables of the enrichment: an upgrade adds them empty, they are classified for backups, and a file takes its state with it.
/// </summary>
public sealed class MetadataMigrationTests
{
    [Test]
    public async Task Upgrade_AddsEmptyTables_AndNothingOfTheOldCollectionIsQueued()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-md-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), path);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            var files = connection.Scalar<long>("SELECT count(*) FROM file");
            Assert.That(files, Is.GreaterThan(0), "the old collection has files");

            await new MigrationRunner(MigrationRunner.LoadEmbedded()).ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(TableClasses.ListTables(connection), Does.Contain("enrichment_item").And.Contain("metadata_cache"));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM enrichment_item"), Is.Zero, "a file scanned before the update is not queued");
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM file"), Is.EqualTo(files));
                Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
                Assert.That(TableClasses.Classify("enrichment_item"), Is.EqualTo(TableClass.Excluded));
                Assert.That(TableClasses.Classify("metadata_cache"), Is.EqualTo(TableClass.Excluded));
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Test]
    public async Task Outcome_OutsideTheKnownSet_IsRefused_AndAFileTakesItsStateWithIt()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var imported = await rig.ImportAsync("Song", "Artist");

        Assert.That(() => rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET outcome = 'maybe' WHERE file_id = @f", ("@f", imported.FileId))),
            Throws.InstanceOf<SqliteException>());

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM file WHERE id = @f", ("@f", imported.FileId)));
        Assert.That(rig.Library.Count("SELECT COUNT(*) FROM enrichment_item"), Is.Zero);
    }
}
