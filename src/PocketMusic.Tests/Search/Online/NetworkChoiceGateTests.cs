using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// An unresolved decision of stage 1 is the owner's choice, however many options it has, and two wanted recordings never merge.
/// </summary>
public sealed class NetworkChoiceGateTests
{
    private static NormalizedCopy Copy(string id, string title, string artist, long? duration) =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", id, title, [artist], null, duration, 1.0));

    private static DownloadRequest Choose(string title, string artist, long duration, params NormalizedCopy[] options) =>
        NetworkDownloads.Target(title, artist, null, duration, new TargetDecision(TargetOutcome.Choose, [.. options.Select(c => new TargetOption(c, 0.9, c.Version, true))]))!;

    [Test]
    public async Task ADecisionWithOneOptionStillWaitsForTheChoice()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var request = Choose("Creep", "Radiohead", 239_000, Copy("a", "Creep (Remix)", "Radiohead", 239_000));

        var (id, _) = await h.Store.EnqueueAsync(request);
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(h.Engine.Units, Is.Empty, "nothing downloads before the owner chooses");
        });
    }

    [Test]
    public async Task TwoWantedRecordingsWithOneTitleAreTwoJobs()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = Choose("Creep", "Radiohead", 239_000, Copy("a", "Creep", "Radiohead", 239_000));
        var second = Choose("Creep", "Stone Temple Pilots", 330_000, Copy("b", "Creep", "Stone Temple Pilots", 330_000));

        var (one, _) = await h.Store.EnqueueAsync(first);
        var (two, _) = await h.Store.EnqueueAsync(second);

        Assert.That(two, Is.Not.EqualTo(one));
    }
}
