using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Shell;
using PocketMusic.Tests.Search;
using PocketMusic.DesignSystem;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The search of «Найти копию лучше»: which copies of the sources are the track's recording, the order of the rows while sources answer,
/// the sheet without a network, and the sound of a clip learnt from the search.
/// </summary>
public sealed class BetterCopySearchTests
{
    [Test]
    public async Task OnlyCopiesOfTheRecordingAreWeighed_InTheOrderTheyCame()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: false);
        rig.Source.Results = _ =>
        [
            Raw("a", "Кукушка", "opus", 160),
            Raw("b", "Другая песня", "opus", 160),
            Raw("c", "Кукушка", "opus", 160, durationMs: 300_000),
            Raw("d", "Кукушка", "opus", 150),
            Raw("e", "Кукушка (Live)", "opus", 160),
        ];

        var last = await rig.LastAsync(track);

        Assert.Multiple(() =>
        {
            Assert.That(last.Searching, Is.False);
            Assert.That(last.Copies.Keys, Is.EqualTo(new[] { "YouTubeMusic:a", "YouTubeMusic:d", "YouTubeMusic:e" }),
                "another title or another duration is another recording");
            Assert.That(last.Choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "YouTubeMusic:d", "YouTubeMusic:a" }),
                "a live version is not offered for the original; of the copies that reach the goal the smaller first");
            Assert.That(last.Choices.Offered[0].Decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
        });
    }

    [Test]
    public async Task ARefusedCandidateIsFoldedUnderRejected()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: false);
        rig.Source.Results = _ => [Raw("a", "Кукушка", "opus", 160), Raw("d", "Кукушка", "opus", 150)];
        var facts = (await rig.Search.ReadTrackAsync(track))!;
        await rig.Rejections.RecordAsync(CandidateRef.FromSource("YouTubeMusic", "a"), track, new FileSwapVersion(facts.FileId, facts.Sha256!),
            RejectionReason.Owner);

        var last = await rig.LastAsync(track);

        Assert.Multiple(() =>
        {
            Assert.That(last.Choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "YouTubeMusic:d" }));
            Assert.That(last.Choices.Rejected.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "YouTubeMusic:a" }));
        });
    }

    [Test]
    public async Task WithoutANetworkTheSheetSaysSoAndAsksNothing()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: false);
        rig.H.Network.IsConnected = false;

        var last = await rig.LastAsync(track);

        Assert.Multiple(() =>
        {
            Assert.That(last.Offline, Is.True);
            Assert.That(rig.Source.Calls, Is.Empty);
        });
    }

    [Test]
    public async Task TheAlbumTrackOfAClipIsRememberedForTheReport()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: true);
        rig.Source.Results = _ => [Raw("album-track", "Кукушка", null, null)];

        var last = await rig.LastAsync(track);

        Assert.Multiple(() =>
        {
            Assert.That(rig.H.Library.Read(c => c.Scalar<string?>("SELECT album_video_id FROM clip_counterpart")), Is.EqualTo("album-track"),
                "«Ниже цели качества» lists the file with «звук из клипа»");
            Assert.That(last.Choices.Offered.Single().Decision.Outcome, Is.EqualTo(ReplacementOutcome.SourceFix));
            Assert.That(last.Choices.Offered.Single().Decision.Reason, Is.EqualTo(Replacement.AlbumInsteadOfClip));
        });
    }

    [Test]
    public void ASongOfYouTubeMusicAsItsParserReadsItIsAnOpusUpgradeOfAnMp3_128()
    {
        using var document = Sources.InnerTubeSearchParserTests.Fixture("radiohead-songs.json");
        var raw = Core.Sources.YouTube.InnerTubeSearchParser.Parse(document.RootElement)[0];
        var track = new TrackCopyFacts(1, "Creep", ["Radiohead"], "Pablo Honey", null, 239_000, null,
            new QualityFacts("mp3", 128) { Evidence = QualityEvidence.Measured }, 1, "sha", false);
        var copy = Core.Search.Online.ResultNormalizer.Normalize(raw);

        var candidate = BetterCopySearch.Candidate(copy, track, "YouTube Music");
        var choices = BetterCopyChoices.Choose(track.Quality, track.Version, [candidate], new HashSet<string>());

        Assert.Multiple(() =>
        {
            Assert.That(raw.Format, Is.Null, "the search page names no format");
            Assert.That(BetterCopySearch.Matches(track, copy), Is.True);
            Assert.That((candidate.Quality.Codec, candidate.Quality.Kbps), Is.EqualTo(("opus", (double?)160)), "what its downloads are");
            Assert.That(choices.Offered.Select(choice => choice.Decision.Outcome), Is.EqualTo(new[] { ReplacementOutcome.Gain }));
        });
    }

    [Test]
    public async Task AnOfficialLiveDoesNotMakeTheFileTheSoundOfAClip()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: true);
        rig.Source.Results = _ => [Raw("live-track", "Кукушка (Live)", null, null)];

        await rig.LastAsync(track);
        Assert.That(rig.H.Library.Count("SELECT count(*) FROM clip_counterpart"), Is.Zero, "a live is another recording, not the album track");

        rig.Source.Results = _ => [Raw("live-track", "Кукушка (Live)", null, null), Raw("album-track", "Кукушка", null, null)];
        await rig.LastAsync(track);
        Assert.That(rig.H.Library.Read(c => c.Scalar<string?>("SELECT album_video_id FROM clip_counterpart")), Is.EqualTo("album-track"),
            "the album track of the same version is the one remembered");
    }

    [Test]
    public async Task ACopyIsQueuedOnceAgainstTheVersionOfTheFile()
    {
        await using var rig = await Rig.CreateAsync();
        var track = await rig.PublishAsync(clip: false);
        rig.Source.Results = _ => [Raw("a", "Кукушка", "opus", 160)];
        var facts = (await rig.Search.ReadTrackAsync(track))!;
        var last = await rig.LastAsync(track);
        var choice = last.Choices.Offered.Single();

        var first = await rig.Search.ReplaceAsync(facts, choice, last.Copies[choice.Candidate.Ref.Key]);
        var second = await rig.Search.ReplaceAsync(facts, choice, last.Copies[choice.Candidate.Ref.Key]);
        var changed = await rig.Search.ReplaceAsync(facts with { Sha256 = new string('0', 64) }, choice, last.Copies[choice.Candidate.Ref.Key]);

        Assert.Multiple(() =>
        {
            Assert.That((first, second, changed), Is.EqualTo((BetterCopyStart.Queued, BetterCopyStart.AlreadyQueued, BetterCopyStart.Changed)));
            Assert.That(rig.H.Library.Count("SELECT count(*) FROM better_copy_job WHERE codec = 'opus' AND kbps = 160"), Is.EqualTo(1),
                "the declared quality is kept for the check after the download");
        });
    }

    [AvaloniaTest]
    public async Task TheSearchOfTheSheetEndsWhenAndroidDetachesItsHost()
    {
        CancellationToken asked = default;
        var source = new FakeSource
        {
            Gate = new TaskCompletionSource(),
            Prepare = token =>
            {
                asked = token;
                return Task.CompletedTask;
            },
        };
        await using var rig = await Rig.CreateAsync(source);
        var track = await rig.PublishAsync(clip: false);
        var sheets = new SheetPresenter();
        var host = new SheetHost { Page = new Border() };
        sheets.Attach(host);
        var window = DesignTestApp.Show(host);
        try
        {
            await rig.Flow(sheets).OpenAsync(track);
            await UntilAsync(() => host.Current is not null && source.Calls.Count > 0, "the sheet searches");
            Assert.That(asked.IsCancellationRequested, Is.False);

            // The activity is recreated: the old host leaves the window without closing its sheet, a new host takes the shell.
            window.Content = null;
            sheets.Attach(new SheetHost { Page = new Border() });
            await UntilAsync(() => asked.IsCancellationRequested, "the search of the detached sheet is cancelled");
        }
        finally { window.Close(); }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), what);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    private static RawResult Raw(string id, string title, string? codec, int? kbps, long durationMs = 2_008) =>
        Raws.Track(id, title, "An artist", durationMs: durationMs) with { Format = codec is null ? null : new AudioFormat(codec, kbps) };

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(DownloadHarness h, FakeSource? source)
        {
            H = h;
            Source = source ?? new FakeSource();
            Rejections = new ReplacementRejections(h.Library.Writer, h.Library.Time);
            Search = new BetterCopySearch(h.Library.Writer, OnlineRig.Create(h.Library, Source, h.Network), Rejections, h.Swaps(), h.Coordinator,
                h.Library.Time, h.Library.Log.For<BetterCopySearch>());
        }

        public DownloadHarness H { get; }

        public FakeSource Source { get; }

        public ReplacementRejections Rejections { get; }

        public BetterCopySearch Search { get; }

        public static async Task<Rig> CreateAsync(FakeSource? source = null) => new(await DownloadHarness.CreateAsync(), source);

        public BetterCopyFlow Flow(SheetPresenter sheets)
        {
            var swaps = H.Swaps();
            var albums = new AlbumReplacement(H.Library.Writer, swaps, H.Store, H.Safety.Directories, Rejections, H.Library.Time,
                H.Library.Log.For<AlbumReplacement>());
            var outcomes = new BetterCopyOutcomes(H.Library.Writer, swaps, Rejections, H.Library.Tags, albums, H.Library.Log.For<BetterCopyOutcomes>());
            return new BetterCopyFlow(Search, outcomes, sheets, new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout()),
                new WishlistStore(H.Library.Writer, H.Library.Time), swaps, new ServiceCollection().BuildServiceProvider(), H.Library.Time,
                NullLogger<BetterCopyFlow>.Instance);
        }

        public async Task<long> PublishAsync(bool clip)
        {
            var track = await ReplacementTargetTests.PublishAsync(H, "Кукушка");
            await H.Library.Writer.ExecuteAsync(c =>
            {
                c.Execute("UPDATE file SET codec = 'mp3', bitrate = 128 WHERE id = (SELECT file_id FROM track_file WHERE track_id = @t)", ("@t", track));
                c.Execute("UPDATE provenance SET officiality = @o", ("@o", clip ? "video" : "music_track"));
            });
            return track;
        }

        public async Task<BetterCopySnapshot> LastAsync(long track)
        {
            var facts = (await Search.ReadTrackAsync(track))!;
            BetterCopySnapshot? last = null;
            await foreach (var snapshot in Search.SearchAsync(facts, CancellationToken.None))
                last = snapshot;
            return last!;
        }

        public async ValueTask DisposeAsync() => await H.DisposeAsync();
    }
}
