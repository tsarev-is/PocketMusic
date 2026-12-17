using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Health;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// «Копия лучше» of a track the collection already has: a replacement with «Вернуть прежний», applied only for «та же версия».
/// </summary>
public sealed class RecheckReplacementTests
{
    private const string Artist = "An artist";

    [Test]
    public async Task ACopyThatReachesTheTargetReplacesTheFile_AndTheOldOneCanComeBack()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        var track = await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [Better()];
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        await rig.RunAsync();

        var job = (await rig.H.Store.GetAllAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.Reason, job.IsReplacement, job.FromRecheck), Is.EqualTo((DownloadState.Imported, DownloadReason.None, true, true)));
            Assert.That(rig.Library.Read(c => c.Query("SELECT kind, state, trash_path IS NOT NULL FROM file_swap WHERE track_id = @t",
                r => (r.GetString(0), r.GetString(1), r.GetBoolean(2)), ("@t", track))), Is.EqualTo(new[] { ("manual", "done", true) }), "«Вернуть прежний» has its file");
            Assert.That((await rig.Budget.TodayAsync()).Items, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnotherRecordingGoesToTheReview()
    {
        await using var rig = await CreateAsync(CopyDecision.DifferentRecording);
        await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [Better()];
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        await rig.RunAsync();

        var job = (await rig.H.Store.GetAllAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.AwaitingReview)));
            Assert.That(await rig.H.SharedSwaps!.GetReviewsAsync(), Has.Count.EqualTo(1));
            Assert.That(await rig.HasAsync("Song"), Is.True);
        });
    }

    [Test]
    public async Task AFileThatIsNotMeasuredAsksNothing()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        await OwnedAsync(rig, kbps: null);

        await rig.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Queries, Is.Empty);
            Assert.That(await rig.HasAsync("Song"), Is.True);
            Assert.That(rig.Wishes.IsOwnedBelowTarget(await rig.ItemAsync("Song")), Is.True);
        });
    }

    [Test]
    public async Task ATrackMarkedForSoulseekIsLeftToItsMark()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        var track = await OwnedAsync(rig, kbps: 64);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO upgrade_mark (track_id, expected_file_id, created_at) SELECT track_id, file_id, 1 FROM track_file WHERE track_id = @t", ("@t", track)));

        await rig.RunAsync();

        Assert.That(rig.Queries, Is.Empty);
    }

    [Test]
    public async Task ACopyThatIsNotBetterIsNotTaken()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "same", "Song", "opus", 70, durationMs: 2_008, artist: Artist)];

        await rig.RunAsync();

        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
    }

    [Test]
    public async Task AFileOnTheTargetEndsTheWish()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        await OwnedAsync(rig, kbps: 320);

        await rig.Wishes.RemoveAcquiredAsync();

        Assert.That(await rig.HasAsync("Song"), Is.False);
    }

    private static Core.Sources.RawResult Better() => RecheckRig.Copy("YouTubeMusic", "better", "Song", "opus", 160, durationMs: 2_008, artist: Artist);

    private static async Task<long> OwnedAsync(RecheckRig rig, int? kbps)
    {
        var track = await ReplacementTargetTests.PublishAsync(rig.H, "Song");
        var file = rig.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)));
        if (kbps is { } measured)
            await rig.Library.AnalysedAsync(file, "aac", measured);
        await rig.WishAsync("Song", WishlistMode.Better, Artist, 2_008);
        return track;
    }

    private static Task<RecheckRig> CreateAsync(CopyDecision decision) => RecheckRig.CreateAsync(prepare: h =>
    {
        var library = h.Library;
        var decoder = new CopyVerificationStorageTests.Decoder();
        var verifier = new CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), library.Time, NullLogger<CopyVerifier>.Instance)
        {
            Calibration = CopyVerdictTests.AllProofs,
            Judge = (_, _, _, _) => new CopyVerification(decision, CopyReason.None, CopyEvidence.SameEdition),
        };
        var swaps = h.Safety.Swaps(verifier: verifier, audio: decoder);
        var rejections = new ReplacementRejections(library.Writer, library.Time);
        h.SharedSwaps = swaps;
        h.Candidates = new BetterCopyOutcomes(library.Writer, swaps, rejections, library.Tags,
            new AlbumReplacement(library.Writer, swaps, h.Store, h.Safety.Directories, rejections, library.Time, library.Log.For<AlbumReplacement>()),
            library.Log.For<BetterCopyOutcomes>(), new Measured());
    });

    private sealed class Measured : IAudioAnalyzer
    {
        public AudioMeasurements Analyze(string path, CancellationToken token) => CopyVerdictTests.Audio() with
        {
            Profile = new AudioFileProfile(160, new NominalAudioProfile("opus", 160)),
        };
    }

    [Test]
    public async Task AReplacementWithoutRoomWaitsForTheNextNight_AlsoAfterARestart()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        var track = await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [Better() with { SizeBytes = 11 * RecheckRig.Mb }];
        await ((Core.Upgrades.IDayTraffic)rig.Budget).AddAsync(42 * RecheckRig.Mb, metered: false);
        await rig.RunAsync();
        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        rig.Build();
        await rig.RunNightAsync(1);

        var job = (await rig.H.Store.GetAllAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.IsReplacement, job.Replacement!.TrackId), Is.EqualTo((DownloadState.Imported, true, track)));
            Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(1), "nothing is searched again");
            Assert.That(rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AKeptReplacementThatIsGoneIsSearchedAgain()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [Better() with { SizeBytes = 11 * RecheckRig.Mb }];
        await ((Core.Upgrades.IDayTraffic)rig.Budget).AddAsync(42 * RecheckRig.Mb, metered: false);
        await rig.RunAsync();
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM metadata_cache"));
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));

        await rig.RunNightAsync(1);

        Assert.That((await rig.H.Store.GetAllAsync()).Single().IsReplacement, Is.True);
        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task UnsureCopiesForAnOwnedTrackAreOffered_AndTheChoiceReplacesTheFile()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        var track = await OwnedAsync(rig, kbps: 64);
        rig.YouTube.Results = _ => [Better() with { Title = "Song (Remix)" }];

        await rig.RunAsync();

        var item = await rig.ItemAsync("Song");
        var option = (await rig.Wishes.OptionsAsync(item)).Single();
        Assert.That((item.SearchState, await rig.H.Store.GetAllAsync()), Is.EqualTo((WishlistSearchState.NeedsChoice, Array.Empty<DownloadJob>())));
        Assert.That(await rig.Wishes.DownloadOptionAsync(item, option), Is.EqualTo(WishlistOutcome.Started));
        var job = (await rig.H.Store.GetAllAsync()).Single();
        Assert.That((job.IsReplacement, job.FromRecheck, job.Replacement!.TrackId), Is.EqualTo((true, false, track)));
    }

    [Test]
    public async Task AConnectedSoulseekIsOfferedForAnOwnedTrack()
    {
        await using var rig = await CreateAsync(CopyDecision.SameVersion);
        await OwnedAsync(rig, kbps: 64);
        rig.Wire.Search = (_, found, _) =>
        {
            found(new Core.Sources.Soulseek.SoulseekHit(new("peer", true, 0, 200_000), new(@"Music\An artist\2003 - An album [MP3 320]\01. An artist - Song.mp3", 80_000, Seconds: 2, Bitrate: 320)));
            return Task.CompletedTask;
        };
        await rig.ConnectSoulseekAsync();

        await rig.RunAsync();

        var options = await rig.Wishes.OptionsAsync(await rig.ItemAsync("Song"));
        Assert.That(options.Select(o => (o.Source, o.Replacement is not null)), Is.EqualTo(new[] { (Core.Sources.SourceIds.Soulseek, true) }));
        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
    }
}
