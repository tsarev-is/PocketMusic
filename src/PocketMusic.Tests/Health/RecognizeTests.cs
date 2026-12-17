using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Распознать»: AcoustID first and out of turn, the search by tags only after its outcome, the outcome in the open list.
/// </summary>
public sealed class RecognizeTests
{
    private const string Recording = AcoustIdTests.Recording;
    private TempLibrary _library = null!;
    private ExternalServices _services = null!;
    private AnalysisStore _analysis = null!;
    private AcoustIdWork _work = null!;
    private SecretStore _secrets = null!;
    private PlaybackInUse _playing = null!;
    private Lookup _lookup = null!;
    private Enrichment _enrichment = null!;
    private FakeNetwork _network = null!;
    private HealthFixes _fixes = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _lookup = new();
        _enrichment = new();
        _network = new();
        _services = new(new MemorySettings());
        _services.SetEnabled(OutboundProvider.AcoustID, true);
        _secrets = new(Path.Combine(_library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        _playing = new(new CoordinatorPlayback(1));
        _analysis = new(_library.Writer, _library.Time, _library.Events);
        _work = new(_library.Writer, _lookup, new AcoustIdAccount(_library.Writer, _secrets, new("fixture-app")), _services, _playing, _library.Time,
            _library.Events);
        _enrichment.Library = _library;
        _fixes = new HealthFixes(_library.Writer, _library.Commands, _enrichment, _analysis, _services, _network, _library.Time, _library.Events,
            new HealthSignals(), NullLogger<HealthFixes>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        _fixes.Dispose();
        _playing.Dispose();
        await _library.DisposeAsync();
    }

    [Test]
    public async Task AcoustIdIsAskedFirstAheadOfTheQueueAndTheSearchByTagsWaitsForItsAnswer()
    {
        // Another file waits for AcoustID since long ago: the owner's request goes before it.
        var waiting = await TrackAsync("Waiting", "AQAB");
        await _analysis.RecognizeAsync(waiting.File);
        var asked = await TrackAsync("Asked", "AQAC");

        Assert.That(await _fixes.RecognizeAsync(asked.Track), Is.EqualTo(RecognizeResult.Queued));
        Assert.Multiple(() =>
        {
            Assert.That(_enrichment.Asked, Is.Empty, "MusicBrainz is not asked before AcoustID answered");
            Assert.That(Outcome(asked.File), Is.Null, "the file is not queued for the enrichment yet");
            Assert.That(Note(asked.Track), Is.EqualTo(HealthNote.Recognizing));
        });

        _lookup.Answer = new("confirmed", Recording);
        await _work.RunAsync(CancellationToken.None);
        await _fixes.FollowUpAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_lookup.Asked.First(), Is.EqualTo("AQAC"), "the owner's request goes first");
            Assert.That(_enrichment.Asked, Is.EqualTo(new[] { (asked.Track, (string?)Recording) }),
                "the search starts after AcoustID, with the recording it recognized");
            Assert.That(Outcome(asked.File), Is.EqualTo("pending"));
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT count(*) FROM health_recognize")), Is.Zero);
        });
    }

    [Test]
    public async Task NoCommitLeavesTheRequestWithoutTheAuthorizationOfAcoustId()
    {
        var asked = await TrackAsync("Asked", "AQAC");
        Assert.That(_library.Read(c => c.Scalar<long>("SELECT lookup_requested FROM file_analysis WHERE file_id = @f", ("@f", asked.File))),
            Is.Zero, "nothing asked AcoustID about the file yet");

        // Every commit is a point where the process can die, and where FollowUpAsync can run: a request whose AcoustID lookup is not
        // authorized there is taken for answered, and the search by tags would go out before AcoustID.
        var orphans = new List<long>();
        await using var watched = new LibraryDbWriter(_library.Database, NullLogger<LibraryDbWriter>.Instance,
        [
            c => orphans.AddRange(c.Query(
                "SELECT h.file_id FROM health_recognize h JOIN file_analysis a ON a.file_id = h.file_id WHERE a.lookup_requested = 0",
                r => r.GetInt64(0))),
        ]);
        await watched.MigrateAsync(new MigrationRunner());
        using var fixes = new HealthFixes(watched, _library.Commands, _enrichment, _analysis, _services, _network, _library.Time, _library.Events);

        await fixes.RecognizeAsync(asked.Track);
        await fixes.FollowUpAsync();

        Assert.Multiple(() =>
        {
            Assert.That(orphans, Is.Empty);
            Assert.That(_enrichment.Asked, Is.Empty, "the search by tags waits for AcoustID");
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT lookup_requested FROM file_analysis WHERE file_id = @f", ("@f", asked.File))),
                Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnUnrecognizedSoundGoesOnToTheSearchByTags()
    {
        var asked = await TrackAsync("Asked", "AQAC");
        await _fixes.RecognizeAsync(asked.Track);
        _lookup.Answer = new("unrecognized", null);

        await _work.RunAsync(CancellationToken.None);
        await _fixes.FollowUpAsync();
        Assert.That(_enrichment.Asked, Is.EqualTo(new[] { (asked.Track, (string?)null) }));
    }

    [Test]
    public async Task WithoutANetworkTheRequestWaitsAndSurvivesTheUnloadOfTheProcess()
    {
        var asked = await TrackAsync("Asked", "AQAC");
        _network.IsConnected = false;

        Assert.That(await _fixes.RecognizeAsync(asked.Track), Is.EqualTo(RecognizeResult.Offline));
        await _fixes.FollowUpAsync();
        Assert.That(_enrichment.Asked, Is.Empty, "AcoustID has not answered yet");

        // A new process: the request is still there and goes on once AcoustID answers.
        _fixes.Dispose();
        _fixes = new HealthFixes(_library.Writer, _library.Commands, _enrichment, _analysis, _services, _network, _library.Time, _library.Events);
        _network.IsConnected = true;
        _lookup.Answer = new("unrecognized", null);
        await _work.RunAsync(CancellationToken.None);
        await _fixes.FollowUpAsync();
        Assert.That(_enrichment.Asked.Select(a => a.Track), Is.EqualTo(new[] { asked.Track }));
    }

    [Test]
    public async Task WithoutAFingerprintOrWithAcoustIdOffTheSearchByTagsStartsAtOnce()
    {
        var unmeasured = await TrackAsync("Unmeasured", null);
        await _fixes.RecognizeAsync(unmeasured.Track);
        Assert.That(_enrichment.Asked.Select(a => a.Track), Is.EqualTo(new[] { unmeasured.Track }));

        _services.SetEnabled(OutboundProvider.AcoustID, false);
        var measured = await TrackAsync("Measured", "AQAC");
        await _fixes.RecognizeAsync(measured.Track);
        Assert.Multiple(() =>
        {
            Assert.That(_enrichment.Asked.Select(a => a.Track), Is.EqualTo(new[] { unmeasured.Track, measured.Track }));
            Assert.That(_lookup.Asked, Is.Empty);
            Assert.That(Outcome(measured.File), Is.EqualTo("pending"), "a track scanned before M2 gets its row of the enrichment");
        });
    }

    private async Task<(long Track, long File)> TrackAsync(string title, string? fingerprint)
    {
        // No artist in the tags: the track is in «Без тегов».
        var track = await _library.TrackAsync(title, artist: null);
        if (fingerprint is not null)
        {
            await _analysis.CompleteAsync(track.File, 0, AnalysisWorkTests.Measure(fingerprint: fingerprint), "done", default);
        }

        return track;
    }

    private string? Outcome(long file) => _library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", file)));

    private HealthNote Note(long track) => _library.Queries().ReadItemsAsync(HealthCategory.NoTags).Result.Single(i => i.TrackId == track).Note;

    private sealed class Lookup : IAcoustIdLookup
    {
        public List<string> Asked { get; } = [];

        public LookupResult Answer { get; set; } = new("unrecognized", null);

        public Task<LookupResult> LookupAsync(string fingerprint, long durationMs, string? userKey, CancellationToken token, OutboundIntent? intent = null)
        {
            Asked.Add(fingerprint);
            return Task.FromResult(Answer);
        }
    }

    private sealed class Enrichment : ITrackEnrichment
    {
        public TempLibrary Library { get; set; } = null!;

        public List<(long Track, string? Recording)> Asked { get; } = [];

        public event EventHandler? Changed;

        public Task<EnrichmentStatus?> GetStatusAsync(long trackId) => Task.FromResult<EnrichmentStatus?>(null);

        public Task SearchAgainAsync(long trackId)
        {
            Asked.Add((trackId, Library.Read(c => c.Scalar<string>(
                "SELECT r.mbid FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t", ("@t", trackId)))));
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate) => Task.FromResult(false);

        public Task KeepAsync(long trackId) => Task.CompletedTask;

        public void EnableMusicBrainz()
        {
        }

        public void EnableCoverArt()
        {
        }
    }
}
