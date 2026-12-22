using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// An extractor that ends without a line about an error (the system took its memory) tells nothing about the recording, and an error of one
/// recording nothing about the others.
/// </summary>
public sealed class ExtractorExitTests
{
    [Test]
    public async Task TheDownloadIsTriedAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var job = await h.JobAsync(await h.EnqueueTrackAsync("v1", "Кукушка"));
        var engine = new YtDlpDownloadEngine(new KilledRuntime(), NullLogger<YtDlpDownloadEngine>.Instance);

        var failure = Assert.ThrowsAsync<EngineFailedException>(async () =>
        {
            await foreach (var _ in engine.RunAsync(new DownloadUnit(job, [job]), h.StagingOf(job.Id), "test", default)) { }
        })!;

        Assert.That((failure.Error, failure.Code), Is.EqualTo((EngineError.Other, "exit_137")));
    }

    [Test]
    public async Task AnErrorOfOneTrackOfAListIsNotThatOfTheTracksTheProcessDidNotReach()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Группа крови", "Кукушка", "Звезда", "Война"));
        h.BuildRunner(engine: new YtDlpDownloadEngine(new KilledRuntime(new ExtractorLine(ExtractorStream.Stderr, "ERROR: [youtube] vlist0: Private video")),
            NullLogger<YtDlpDownloadEngine>.Instance));

        await h.RunAsync();

        Assert.That((await h.ChildrenAsync(root)).Select(c => (c.Reason, c.Attempt, c.ErrorDetail)), Is.EqualTo(new[]
        {
            (DownloadReason.Unavailable, 1, "unavailable"), (DownloadReason.Other, 3, "exit_137"), (DownloadReason.Other, 3, "exit_137"),
        }), "the first is private; the others were tried again");
    }

    [Test]
    public async Task AnErrorWithoutAnIdBelongsToTheTrackThatRan()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("list", "Группа крови", "Кукушка", "Звезда", "Война"));
        h.BuildRunner(engine: new YtDlpDownloadEngine(new KilledRuntime(
            new(ExtractorStream.Stdout, "PMMETA\t" + """{"playlist_index":1,"id":"vlist0","format_id":"251","ext":"webm","filesize":3456789,"duration":215,"acodec":"opus","abr":160}"""),
            new(ExtractorStream.Stderr, "ERROR: unable to download video data: HTTP Error 404: Not Found")), NullLogger<YtDlpDownloadEngine>.Instance));

        await h.RunAsync();

        Assert.That((await h.ChildrenAsync(root)).Select(c => (c.Reason, c.Attempt, c.ErrorDetail)), Is.EqualTo(new[]
        {
            (DownloadReason.Unavailable, 1, "unavailable"), (DownloadReason.Other, 3, "exit_137"), (DownloadReason.Other, 3, "exit_137"),
        }), "the process did not reach the others");
    }

    [Test]
    public async Task ABrokenTransferIsReadFromTheTwoLinesItsErrorComesIn()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var job = await h.JobAsync(await h.EnqueueTrackAsync("v1", "Кукушка"));
        // The carriage return in the message ends a line for the reader of the output.
        var engine = new YtDlpDownloadEngine(new KilledRuntime(new(ExtractorStream.Stderr, "ERROR: "),
            new(ExtractorStream.Stderr, "[download] Got error: 1048576 bytes read, 2371584 more expected. Giving up after 10 retries")),
            NullLogger<YtDlpDownloadEngine>.Instance);
        var events = new List<EngineEvent>();

        var failure = Assert.ThrowsAsync<EngineFailedException>(async () =>
        {
            await foreach (var item in engine.RunAsync(new DownloadUnit(job, [job]), h.StagingOf(job.Id), "test", default))
                events.Add(item);
        })!;

        Assert.That((failure.Error, failure.Code), Is.EqualTo((EngineError.Transient, "network")));
        Assert.That(events, Has.Count.EqualTo(1));
    }

    [Test]
    public void AnAttemptYtDlpRepeatsItselfIsNoError() =>
        Assert.That(YtDlpProtocol.Parse("[download] Got error: 10 bytes read, 20 more expected. Retrying (1/10)...", stderr: true), Is.Null);

    [Test]
    public async Task ARecordingBlockedInTheCountryHasNothingForTheLook()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var probe = new UpgradeProbe(new KilledRuntime(new ExtractorLine(ExtractorStream.Stderr,
            "ERROR: [youtube] video000001: Video unavailable. The uploader has blocked it in your country")), h.Safety.Directories, NullLogger<UpgradeProbe>.Instance);

        Assert.That(await probe.LookAsync("video000001", OutboundIntent.FindSelectedCopies, default), Is.Null);
    }

    [Test]
    public async Task TheLookAtACandidateIsNoAnswerAboutIt()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var probe = new UpgradeProbe(new KilledRuntime(), h.Safety.Directories, NullLogger<UpgradeProbe>.Instance);

        var failure = Assert.ThrowsAsync<UpgradeProbeException>(() => probe.LookAsync("video000001", OutboundIntent.FindSelectedCopies, default))!;

        Assert.That(failure.Error, Is.EqualTo(EngineError.Other));
    }

    private sealed class KilledRuntime(params ExtractorLine[] said) : IExtractorRuntime
    {
        public ExtractorVersion ActiveVersion { get; } = new("test", "2026.1", true);

        public ExtractorStatus Status => throw new NotSupportedException();

        public event EventHandler? StatusChanged { add { } remove { } }

        public async IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider, IReadOnlyList<string> args, string stagingDir,
            string version, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ExtractorLine(ExtractorStream.Stderr, "[youtube] video000001: Downloading webpage");
            foreach (var line in said)
                yield return line;
            throw new ExtractorProcessException(137);
        }

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<ExtractorVersion> PinActiveVersionAsync(Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default)
        {
            await persist(ActiveVersion, cancellationToken);
            return ActiveVersion;
        }

        public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void SetChannel(ExtractorChannel channel) => throw new NotSupportedException();

        public void SetAutomaticUpdates(bool enabled) => throw new NotSupportedException();
    }
}
