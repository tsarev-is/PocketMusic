using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

public sealed class InboxStabilityTests
{
    private string _folder = null!;
    private string _file = null!;
    private FakeTimeProvider _time = null!;
    private RecordingRequests _requests = null!;
    private InboxStabilityTracker _tracker = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-inbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _file = Path.Combine(_folder, "track.mp3");
        File.WriteAllText(_file, "first");
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        _requests = new RecordingRequests();
        _tracker = new InboxStabilityTracker(_requests, new LocalFileSystem(), _time, NullLogger<InboxStabilityTracker>.Instance);
    }

    [TearDown]
    public void Dispose()
    {
        _tracker.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public void QuietFile_IsHandedOverAfterTenSecondsWithTheStampItWasSeenWith()
    {
        _tracker.OnInboxFile(_file);

        _time.Advance(TimeSpan.FromSeconds(8));
        Assert.That(_requests.Received, Is.Empty);
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.That(_requests.Received, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(_requests.Received[0].Kind, Is.EqualTo(PublishKind.Inbox));
            Assert.That(_requests.Received[0].RemoveSourceAfterPublish, Is.True);
            Assert.That(_requests.Received[0].ExpectedStamp, Is.EqualTo(new LocalFileSystem().GetStamp(_file)));
        });
    }

    [Test]
    public void ChangeAtTheNinthSecond_RestartsTheQuietPeriod()
    {
        _tracker.OnInboxFile(_file);
        _time.Advance(TimeSpan.FromSeconds(8));
        File.AppendAllText(_file, "more");
        _time.Advance(TimeSpan.FromSeconds(2));

        _time.Advance(TimeSpan.FromSeconds(8));
        Assert.That(_requests.Received, Is.Empty, "ten seconds have passed since the start, but only eight since the change");

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(_requests.Received, Has.Count.EqualTo(1));
    }

    [Test]
    public void FileThatChangedWhileItWaitedForAWorker_ReturnsToWaitingForANewQuietPeriod()
    {
        _requests.Result = new PublishResult(PublishOutcome.SourceChanged, ErrorCode: PublishCodes.SourceChanged);
        _tracker.OnInboxFile(_file);
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(_requests.Received, Has.Count.EqualTo(1));

        _requests.Result = new PublishResult(PublishOutcome.Published);
        _time.Advance(TimeSpan.FromSeconds(8));
        Assert.That(_requests.Received, Has.Count.EqualTo(1), "a fresh quiet period is required");
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(_requests.Received, Has.Count.EqualTo(2));
            Assert.That(_tracker.Waiting, Is.Zero);
        });
    }

    [Test]
    public void VanishedFile_IsDropped()
    {
        _tracker.OnInboxFile(_file);
        File.Delete(_file);

        _time.Advance(TimeSpan.FromSeconds(12));

        Assert.Multiple(() =>
        {
            Assert.That(_requests.Received, Is.Empty);
            Assert.That(_tracker.Waiting, Is.Zero);
        });
    }

    [Test]
    public void InitialProviderErrorRetriesAndSettledFailureStopsPolling()
    {
        var files = new FlakyStamps();
        using var tracker = new InboxStabilityTracker(_requests, files, _time, NullLogger<InboxStabilityTracker>.Instance);
        Assert.DoesNotThrow(() => tracker.OnInboxFile(_file));
        _requests.Result = new PublishResult(PublishOutcome.Failed);
        _time.Advance(InboxStabilityTracker.PollInterval);
        _time.Advance(InboxStabilityTracker.QuietPeriod);
        Assert.That(_requests.Received, Has.Count.EqualTo(1));
        var reads = files.Reads;
        _time.Advance(InboxStabilityTracker.QuietPeriod);
        Assert.That(files.Reads, Is.EqualTo(reads));
    }

    private sealed class FlakyStamps : LocalFileSystem
    {
        public int Reads { get; private set; }

        public override FileStamp? GetStamp(string path) =>
            ++Reads == 1 ? throw new IOException("Provider unavailable.") : base.GetStamp(path);
    }

    private sealed class RecordingRequests : IPublishRequests
    {
        public List<PublishRequest> Received { get; } = [];

        public PublishResult Result { get; set; } = new(PublishOutcome.Published);

        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
        {
            Received.Add(request);
            return Task.FromResult(Result);
        }
    }
}
