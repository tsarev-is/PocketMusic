using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// A downloaded track whose identification finds nothing is still a normal track: it plays, it is found by search, and its download
/// stays complete (the enrichment never turns a miss into a failure).
/// </summary>
public sealed class DownloadEnrichmentIntegrationTests
{
    [Test]
    public async Task DownloadedTrack_ThatMusicBrainzDoesNotKnow_StaysPlayableSearchableAndImported()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        await using var rig = MetadataRig.Over(h.Library);
        rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording", """{"recordings":[]}""");
        var fileId = h.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file LIMIT 1"));
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("pending"), "the download queued the file");

        await rig.RunPortionAsync();

        var job = await h.JobAsync(id);
        var found = await h.Library.Search.QueryAsync("Кукушка", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("not_found"));
            Assert.That(h.Library.Count("SELECT COUNT(*) FROM v_track_visible"), Is.EqualTo(1), "the playback catalogue still has the track");
            Assert.That(found.Tracks, Has.Count.EqualTo(1), "and search finds it");
            Assert.That(job.State, Is.EqualTo(DownloadState.Imported), "the download stays complete");
            Assert.That(job.TrackId, Is.Not.Null);
            Assert.That(File.Exists(h.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)))), Is.True, "the file is untouched");
        });
    }
}
