using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The table <c>download_job</c>: the migration from an M1 database and the hierarchy written and read back.
/// </summary>
[Category("Smoke")]
public sealed class DownloadStoreTests
{
    private string _directory = null!;

    [SetUp]
    public void Create()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pm-acquisition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void Delete()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task Migration_FromM1Database_AddsTheJobTableAndKeepsTheLibrary()
    {
        var path = Path.Combine(_directory, "library.db");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), path);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        var all = MigrationRunner.LoadEmbedded();
        var acquisition = all.Single(m => m.Name == "acquisition").Version;
        await new MigrationRunner(all.Where(m => m.Version < acquisition)).ApplyAsync(connection, CancellationToken.None);
        var tracksBefore = connection.Scalar<long>("SELECT count(*) FROM track");

        await new MigrationRunner(all).ApplyAsync(connection, CancellationToken.None);

        var columns = connection.Query("PRAGMA table_info(download_job)", r => r.GetString(1));
        Assert.Multiple(() =>
        {
            Assert.That(acquisition, Is.EqualTo(13));
            Assert.That(TableClasses.ListTables(connection), Does.Contain("download_job"));
            Assert.That(columns, Is.SupersetOf(new[]
            {
                "parent_id", "kind", "state", "reason", "stop_kind", "wifi_only", "candidate_ref", "expected_duration_ms", "expected_size",
                "staging_path", "staged_file", "publish_job_id", "track_id",
            }));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM track"), Is.EqualTo(tracksBefore));
            Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
            Assert.That(TableClasses.Classify("download_job"), Is.EqualTo(TableClass.Excluded));
        });
    }

    [Test]
    public async Task Hierarchy_DiscographyAlbumsAndTracks_IsWrittenAndReadBack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var discography = new DownloadRequest(DownloadKind.Discography, new DownloadItem("YouTubeMusic", "artist1", null, "Кино"),
            [DownloadHarness.Album("A", "Группа крови", "Группа крови", "Закрой за мной дверь"), DownloadHarness.Album("B", "Звезда по имени Солнце", "Песня без слов")]);

        var (root, created) = await h.Store.EnqueueAsync(discography);

        var jobs = await h.Store.GetAllAsync();
        var albums = jobs.Where(j => j.ParentId == root).OrderBy(j => j.Id).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(jobs, Has.Count.EqualTo(6));
            Assert.That(albums.Select(a => a.Kind), Is.All.EqualTo(DownloadKind.Album));
            Assert.That(jobs.Where(j => j.ParentId == albums[0].Id).Select(j => j.Title), Is.EqualTo(new[] { "Группа крови", "Закрой за мной дверь" }));
            Assert.That(jobs.Where(j => j.ParentId == albums[0].Id).Select(j => j.ItemIndex), Is.EqualTo(new int?[] { 1, 2 }));
            Assert.That(jobs.Where(j => j.Kind == DownloadKind.Track), Has.All.Matches<DownloadJob>(j => j.State == DownloadState.Queued));
            Assert.That(jobs.Single(j => j.Id == root).State, Is.EqualTo(DownloadState.Queued));
        });
    }

    [Test]
    public async Task PlaylistLink_ExpandsIntoAlbumWithTrackChildren()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (link, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Link,
            new DownloadItem("YouTube", null, "https://youtube.com/playlist?list=PL1", "https://youtube.com/playlist?list=PL1"), WifiOnly: true));

        await h.Store.ExpandAsync(link, DownloadKind.Album, new DownloadItem("YouTube", "PL1", null, "Плейлист", "Кино"),
            [DownloadHarness.Item("a", "Раз", 1), DownloadHarness.Item("b", "Два", 2)]);

        var root = await h.JobAsync(link);
        var children = await h.ChildrenAsync(link);
        Assert.Multiple(() =>
        {
            Assert.That(root.Kind, Is.EqualTo(DownloadKind.Album));
            Assert.That(root.Title, Is.EqualTo("Плейлист"));
            Assert.That(root.Url, Is.EqualTo("https://youtube.com/playlist?list=PL1"), "the address of the link stays");
            Assert.That(children.Select(c => c.Title), Is.EqualTo(new[] { "Раз", "Два" }));
            Assert.That(children, Has.All.Matches<DownloadJob>(c => c.WifiOnly), "children follow the Wi-Fi rule of the link");
        });
    }

    [Test]
    public async Task Jobs_SurviveARestartOfTheStore()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var first = (await h.ChildrenAsync(root))[0];
        await h.Store.ApplyAsync(first.Id, DownloadTrigger.Pause);

        var reopened = new DownloadJobStore(h.Library.Writer, h.Library.Time, h.Library.Log.For<DownloadJobStore>());
        var again = await reopened.GetAsync(first.Id);

        Assert.Multiple(() =>
        {
            Assert.That(again!.State, Is.EqualTo(DownloadState.Paused));
            Assert.That(again.StopKind, Is.EqualTo(StopKind.UserPause));
            Assert.That(again.ParentId, Is.EqualTo(root));
        });
    }

    [Test]
    public async Task Enqueue_SameUnfinishedItem_ReusesTheJob()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var request = new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Кукушка"));

        var (first, created) = await h.Store.EnqueueAsync(request);
        var (second, createdAgain) = await h.Store.EnqueueAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(createdAgain, Is.False);
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [Test]
    public async Task Remove_DeletesTheJobWithItsChildren()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));

        await h.Store.RemoveAsync([root]);

        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
    }

    [Test]
    public async Task UnfinishedJobs_KeepTheirExtractorVersion()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.UpdateAsync(id, j => j with { EngineVersion = "2026.10.01" });
        var done = await h.EnqueueTrackAsync("v2", "Звезда");
        await h.Store.UpdateAsync(done, j => j with { EngineVersion = "2026.09.01" });
        await h.Store.ApplyAsync(done, DownloadTrigger.Cancel);

        var versions = await h.Store.GetUnfinishedVersionsAsync(CancellationToken.None);

        Assert.That(versions, Is.EquivalentTo(new[] { "2026.10.01" }));
    }
}
