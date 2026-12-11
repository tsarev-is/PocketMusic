using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Discography;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The discography of several sources: the joined catalog, the candidates of an album from every source, the order of the sources, and the
/// task of an album that goes from one candidate to the next.
/// </summary>
public sealed class FederatedAlbumTests
{
    // ---------- The catalog ----------

    private static CatalogRelease Release(string source, string id, string title, string? date, int? tracks) =>
        new(id, title, ReleaseTypes.None, date, PrimaryType: "Album") { Source = source, TrackCount = tracks };

    [Test]
    public void SameReleaseOfThreeCatalogsIsOneEntryThatKnowsItsSources()
    {
        var merged = CatalogMerge.Merge(
        [
            new("YouTubeMusic", [Release("YouTubeMusic", "OLAK1", "In Rainbows", "2007", 10)]),
            new("Bandcamp", [Release("Bandcamp", "Bandcamp:a:1", "In Rainbows", "2008", 10)]),
            new("SoundCloud", [Release("SoundCloud", "sc:1", "in rainbows", "2007", 11)]),
        ]);

        var release = merged.Single();
        Assert.That(release.Id, Is.EqualTo("OLAK1"), "the first source is the face of the entry");
        Assert.That(release.KnownSources, Is.EqualTo(new[] { "YouTubeMusic", "Bandcamp", "SoundCloud" }));
        Assert.That(release.Alternates.Select(a => a.Id), Is.EqualTo(new[] { "Bandcamp:a:1", "sc:1" }));
        Assert.That(release.CheckEdition, Is.False);
    }

    [Test]
    public void YearsOrTrackCountsApartAreTwoEntries()
    {
        var merged = CatalogMerge.Merge(
        [
            new("YouTubeMusic", [Release("YouTubeMusic", "y", "In Rainbows", "2007", 10)]),
            new("Bandcamp", [Release("Bandcamp", "b", "In Rainbows", "2016", 10)]),
            new("SoundCloud", [Release("SoundCloud", "s", "In Rainbows", "2007", 18)]),
        ]);

        Assert.That(merged, Has.Count.EqualTo(3));
    }

    [Test]
    public void TitleEqualOnlyWithoutTheNoteOfTheEditionAsksToCheckTheEdition()
    {
        var merged = CatalogMerge.Merge(
        [
            new("YouTubeMusic", [Release("YouTubeMusic", "y", "OK Computer", "1997", 12)]),
            new("Bandcamp", [Release("Bandcamp", "b", "OK Computer (Deluxe Edition)", "1997", 12)]),
        ]);

        Assert.That(merged, Has.Count.EqualTo(2));
        Assert.That(merged.All(r => r.CheckEdition), Is.True, "both are marked «Проверьте издание»");
    }

    [Test]
    public void TwoEditionsOfOneSourceAreNotJoined()
    {
        var merged = CatalogMerge.Merge(
        [
            new("YouTubeMusic", [Release("YouTubeMusic", "y1", "OK Computer", "1997", 12), Release("YouTubeMusic", "y2", "OK Computer", "1997", 12)]),
        ]);

        Assert.That(merged, Has.Count.EqualTo(2));
        Assert.That(merged.Any(r => r.CheckEdition), Is.False);
    }

    [Test]
    public void CatalogLineNamesTheSources()
    {
        var single = new ArtistCatalog(null, [Release("YouTubeMusic", "y", "In Rainbows", "2007", 10) with { KnownSources = ["YouTubeMusic"] }], 1, []);
        var bandcamp = new ArtistCatalog(null, [Release("Bandcamp", "b", "In Rainbows", "2007", 10) with { KnownSources = ["Bandcamp"] }], 1, []);
        var three = new ArtistCatalog("Radiohead",
        [
            Release("YouTubeMusic", "y", "In Rainbows", "2007", 10) with { KnownSources = ["YouTubeMusic", "Bandcamp"] },
            Release("SoundCloud", "s", "Live", "2008", 3) with { KnownSources = ["SoundCloud"] },
        ], 2, []);

        Assert.That(DiscographyText.CatalogLine(single), Is.EqualTo("Каталог по YouTube Music, может быть неполным"));
        Assert.That(DiscographyText.CatalogLine(bandcamp), Is.EqualTo("Каталог Bandcamp"));
        Assert.That(DiscographyText.CatalogLine(three), Is.EqualTo("Каталоги YouTube Music, Bandcamp и SoundCloud"));
        Assert.That(DiscographyText.PartialCatalog("Bandcamp"), Is.EqualTo("Bandcamp недоступен, показана часть каталога"));
    }

    // ---------- The candidates of an album ----------

    private static AlbumCopy Folder(DiscographyEdition edition, string id, int count, Func<int, AudioFormat> format, PeerState? peer = null,
        bool durations = true) =>
        new(id, edition.Title, edition.Artist,
            edition.Tracks.Take(count).Select((t, i) => new AlbumCopyTrack(i + 1, id + "_" + t.Position, $"{t.Number:00} - {t.Title}", durations ? t.DurationMs : null)
                { Format = format(i), Size = 8_000_000 }).ToList(),
            Officiality.TaggedFile, null, "Soulseek", peer is null ? 1 : CopyAvailability.Of(peer), false) { Peer = peer is null ? null : new Core.Sources.Soulseek.SoulseekPeer("peer", peer.FreeSlot, peer.QueueLength, (int)(peer.SpeedKBps * 1024)), Files = true };

    [Test]
    public void FolderWithElevenOfTwelveTracksIsACandidate()
    {
        var edition = Edition();
        var candidates = DiscographyMatching.Rank(edition, [Folder(edition, "f", 11, _ => new AudioFormat("mp3", 320))]);

        var candidate = candidates.Single();
        Assert.That(candidate.Matches, Has.Count.EqualTo(11));
        Assert.That(candidate.Total, Is.EqualTo(12));
        Assert.That(candidate.DurationsMatched, Is.EqualTo(11));
        Assert.That(candidate.Format, Is.EqualTo(new AudioFormat("mp3", 320)));
        Assert.That(candidate.Size, Is.EqualTo(11 * 8_000_000L), "the sizes of the files, not an estimate");
    }

    [Test]
    public void FolderWithEightOfTwelveTracksIsNotACandidate()
    {
        var edition = Edition();

        Assert.That(DiscographyMatching.Rank(edition, [Folder(edition, "f", 8, _ => new AudioFormat("mp3", 320))]), Is.Empty);
    }

    [Test]
    public void FolderOfFlacAndMp3IsNotACandidate()
    {
        var edition = Edition();
        var mixed = Folder(edition, "f", 12, i => i < 6 ? new AudioFormat("flac", null) : new AudioFormat("mp3", 320));

        Assert.That(AlbumFormats.Mixed(mixed), Is.True);
        Assert.That(DiscographyMatching.Rank(edition, [mixed]), Is.Empty);
    }

    [Test]
    public void FilesWithoutDurationsStillMatchByTitle()
    {
        var edition = Edition();

        var candidate = DiscographyMatching.Rank(edition, [Folder(edition, "f", 12, _ => new AudioFormat("flac", null), durations: false)]).Single();

        Assert.That(candidate.Matches, Has.Count.EqualTo(12));
        Assert.That(candidate.DurationsMatched, Is.Zero);
    }

    [Test]
    public void OfficialPriorityPutsTheOfficialSourcesFirst()
    {
        var edition = Edition();
        var youTube = Copy(edition, "OLAK5");
        var flac = Folder(edition, "flac", 12, _ => new AudioFormat("flac", null), new PeerState(true, 0, 500));
        var mp3 = Folder(edition, "mp3", 12, _ => new AudioFormat("mp3", 320), new PeerState(true, 0, 500));

        var official = DiscographyMatching.Rank(edition, [flac, mp3, youTube], AlbumSourcePriority.Official);
        var quality = DiscographyMatching.Rank(edition, [flac, mp3, youTube], AlbumSourcePriority.Quality);

        Assert.That(official[0].Copy.Id, Is.EqualTo("OLAK5"));
        Assert.That(quality.Select(c => c.Copy.Id), Is.EqualTo(new[] { "mp3", "OLAK5", "flac" }),
            "by the quality profile: MP3 320 (score 1.0), then Opus 160, then FLAC");
    }

    [Test]
    public void PlaqueOfTheChosenSourceTellsSourceFormatAndFullness()
    {
        var edition = Edition();
        var official = DiscographyMatching.Rank(edition, [Folder(edition, "mp3", 11, _ => new AudioFormat("mp3", 320)), Copy(edition, "OLAK5")]);

        Assert.That(DiscographyText.Source(official[0]), Is.EqualTo("YouTube Music · Opus 160 · 12/12"), "official first by default");
        Assert.That(DiscographyText.Source(official[1]), Is.EqualTo("Soulseek · MP3 320 · 11/12"));
        Assert.That(DiscographyText.Review, Is.EqualTo("Проверьте издание"));
    }

    [Test]
    public void ChangedPriorityLeavesARunningAlbumWithItsCandidates()
    {
        var edition = Edition();
        var settings = new MemorySettings();
        var copies = new[] { Copy(edition, "OLAK5"), Folder(edition, "mp3", 12, _ => new AudioFormat("mp3", 320)) };
        var running = DiscographyMatching.Rank(edition, copies, AlbumSourcePolicy.Read(settings));
        var task = new AlbumTask(Twelve, running, long.MaxValue);

        AlbumSourcePolicy.Write(settings, AlbumSourcePriority.Quality);
        var next = DiscographyMatching.Rank(edition, copies, AlbumSourcePolicy.Read(settings));

        Assert.That(running[0].Copy.Id, Is.EqualTo("OLAK5"));
        Assert.That(next[0].Copy.Id, Is.EqualTo("mp3"), "the new order is for the next choices");
        Assert.That(task.Current, Is.Null);
    }

    [Test]
    public void OrderOfTheSourcesIsYouTubeBandcampSoulseekSoundCloudTelegram()
    {
        var order = new[] { "Telegram", "SoundCloud", "Soulseek", "Bandcamp", "YouTubeMusic" }.OrderBy(AlbumSourcePolicy.RankOf).ToArray();

        Assert.That(order, Is.EqualTo(new[] { "YouTubeMusic", "Bandcamp", "Soulseek", "SoundCloud", "Telegram" }));
    }

    [Test]
    public void PriorityIsKeptInTheSettings()
    {
        var settings = new MemorySettings();

        Assert.That(AlbumSourcePolicy.Read(settings), Is.EqualTo(AlbumSourcePriority.Official), "official first by default");
        AlbumSourcePolicy.Write(settings, AlbumSourcePriority.Quality);
        Assert.That(AlbumSourcePolicy.Read(settings), Is.EqualTo(AlbumSourcePriority.Quality));
        Assert.That(AlbumSourcePolicy.Read(null), Is.EqualTo(AlbumSourcePriority.Official));
    }

    [Test]
    public void CandidateLineTellsSourceFormatSizeTracksDurationsAndThePeer()
    {
        var edition = Edition();
        var candidate = DiscographyMatching.Rank(edition, [Folder(edition, "f", 11, _ => new AudioFormat("mp3", 320), new PeerState(false, 3, 1200))]).Single();

        var line = DiscographyText.CandidateLine(AlbumCandidateFacts.Of(candidate, "Soulseek"));

        Assert.That(line, Does.StartWith("Soulseek · MP3 320 · "));
        Assert.That(line, Does.Contain("треки 11/12"));
        Assert.That(line, Does.Contain("длительности 11/11"));
        Assert.That(line, Does.Not.Contain("—"));
    }

    // ---------- The task of an album ----------

    private sealed class FakeDownloader : IAlbumTrackDownloader
    {
        public List<(string Candidate, int Position)> Calls { get; } = [];

        public Func<AlbumCandidate, int, AlbumTrackAttempt> Answer { get; set; } = (_, _) => AlbumTrackAttempt.Published;

        public Task<AlbumTrackAttempt> DownloadAsync(AlbumCandidate candidate, int position, CancellationToken token)
        {
            Calls.Add((candidate.Copy.Id, position));
            return Task.FromResult(Answer(candidate, position));
        }
    }

    private static readonly int[] Twelve = Enumerable.Range(1, 12).ToArray();

    private static IReadOnlyList<AlbumCandidate> Candidates(DiscographyEdition edition, params AlbumCopy[] copies) =>
        DiscographyMatching.Rank(edition, copies, AlbumSourcePriority.Quality);

    [Test]
    public async Task PeerThatLeavesAfterSixTracksHandsTheRestToTheNextCandidateOfTheSameFormat()
    {
        var edition = Edition();
        var candidates = Candidates(edition,
            Folder(edition, "a", 12, _ => new AudioFormat("mp3", 320), new PeerState(true, 0, 900)),
            Folder(edition, "flac", 12, _ => new AudioFormat("flac", null), new PeerState(true, 0, 900)),
            Folder(edition, "b", 12, _ => new AudioFormat("mp3", 320), new PeerState(false, 5, 200)));
        var downloader = new FakeDownloader
        {
            Answer = (c, p) => c.Copy.Id == "a" && p > 6 ? AlbumTrackAttempt.CandidateFailed : AlbumTrackAttempt.Published,
        };
        var task = new AlbumTask(Twelve, candidates, long.MaxValue);

        var result = await task.RunAsync(downloader, CancellationToken.None);

        Assert.That(result.State, Is.EqualTo(AlbumTaskState.Done));
        Assert.That(result.Published.Where(p => p.Key <= 6).Select(p => p.Value), Is.All.EqualTo("a"));
        Assert.That(result.Published.Where(p => p.Key > 6).Select(p => p.Value), Is.All.EqualTo("b"), "the same format before FLAC");
        Assert.That(downloader.Calls.Count(c => c.Candidate == "b"), Is.EqualTo(6), "tracks that are done are not downloaded again");
        Assert.That(downloader.Calls.Any(c => c.Candidate == "flac"), Is.False);
    }

    [Test]
    public async Task CandidatesThatRunOutLeaveAnIncompleteAlbumWithASummary()
    {
        var edition = Edition();
        var candidates = Candidates(edition,
            Folder(edition, "a", 12, _ => new AudioFormat("mp3", 320)),
            Folder(edition, "b", 11, _ => new AudioFormat("mp3", 320)));
        var downloader = new FakeDownloader { Answer = (_, p) => p is 11 or 12 ? AlbumTrackAttempt.FileRejected : AlbumTrackAttempt.Published };
        var task = new AlbumTask(Twelve, candidates, long.MaxValue);

        var result = await task.RunAsync(downloader, CancellationToken.None);

        Assert.That(result.State, Is.EqualTo(AlbumTaskState.Incomplete));
        Assert.That(result.Published, Has.Count.EqualTo(10));
        Assert.That(result.Missing, Is.EqualTo(2));
        Assert.That(DiscographyText.AlbumTaskSummary(result), Is.EqualTo("Скачано 10 из 12 · не найдено 2"));
        Assert.That(DiscographyText.RetryAlbum, Is.EqualTo("Повторить альбом"));
        Assert.That(DiscographyText.ToWishlist, Is.EqualTo("В желаемое"));
    }

    [Test]
    public async Task RetryGoesOverTheCandidatesAgainForWhatIsMissing()
    {
        var edition = Edition();
        var candidates = Candidates(edition, Folder(edition, "a", 12, _ => new AudioFormat("mp3", 320)));
        var fail = true;
        var downloader = new FakeDownloader { Answer = (_, p) => fail && p > 10 ? AlbumTrackAttempt.CandidateFailed : AlbumTrackAttempt.Published };
        var task = new AlbumTask(Twelve, candidates, long.MaxValue);
        var first = await task.RunAsync(downloader, CancellationToken.None);
        Assert.That(first.State, Is.EqualTo(AlbumTaskState.Incomplete));
        Assert.That(first.Failed, Is.EqualTo(new[] { "a" }));

        fail = false;
        task.Retry();
        downloader.Calls.Clear();
        var second = await task.RunAsync(downloader, CancellationToken.None);

        Assert.That(second.State, Is.EqualTo(AlbumTaskState.Done));
        Assert.That(downloader.Calls.Select(c => c.Position), Is.EqualTo(new[] { 11, 12 }));
    }

    [Test]
    public async Task TracksTheCollectionHasAreNotDownloaded()
    {
        var edition = Edition();
        var candidates = Candidates(edition, Folder(edition, "a", 12, _ => new AudioFormat("mp3", 320)));
        var downloader = new FakeDownloader();
        var task = new AlbumTask(Twelve, candidates, long.MaxValue, published: [1, 2, 3]);

        var result = await task.RunAsync(downloader, CancellationToken.None);

        Assert.That(result.State, Is.EqualTo(AlbumTaskState.Done));
        Assert.That(downloader.Calls.Select(c => c.Position), Is.EqualTo(Enumerable.Range(4, 9)));
    }

    [Test]
    public async Task FlacOverTheBudgetIsPassedOverAndNothingFitsMeansWaitingForSpace()
    {
        var edition = Edition();
        var flac = Folder(edition, "flac", 12, _ => new AudioFormat("flac", null)) with
        {
            Tracks = Folder(edition, "flac", 12, _ => new AudioFormat("flac", null)).Tracks.Select(t => t with { Size = 40_000_000 }).ToList(),
        };
        var mp3 = Folder(edition, "mp3", 12, _ => new AudioFormat("mp3", 320));
        var downloader = new FakeDownloader();

        var fits = await new AlbumTask(Twelve, DiscographyMatching.Rank(edition, [flac, mp3]), 200_000_000).RunAsync(downloader, CancellationToken.None);
        var none = await new AlbumTask(Twelve, DiscographyMatching.Rank(edition, [flac]), 200_000_000).RunAsync(new FakeDownloader(), CancellationToken.None);

        Assert.That(fits.State, Is.EqualTo(AlbumTaskState.Done));
        Assert.That(fits.Published.Values, Is.All.EqualTo("mp3"));
        Assert.That(none.State, Is.EqualTo(AlbumTaskState.WaitingForSpace));
        Assert.That(DiscographyText.FreeSpace, Is.EqualTo("Освободить место"));
    }
    // ---------- A release of Bandcamp and SoundCloud ----------

    [TestCase(AlbumSourcePriority.Official)]
    [TestCase(AlbumSourcePriority.Quality)]
    public async Task ReleaseOfBandcampAndSoundCloudOffersBothCopiesUnderEitherPriority(AlbumSourcePriority priority)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var settings = new MemorySettings();
        AlbumSourcePolicy.Write(settings, priority);
        rig.UseSettings(settings);
        var tracks = new[] { ("Stargazing", 241_000L), ("Take Off!", 198_000L) };
        var bandcamp = new DiscographyEdition("Bandcamp:a:7", "Bandcamp:a:7", "Stargazing/Take Off!", "A.L.I.S.O.N", "2016", null, true,
            tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, i + 1, t.Item1, t.Item2, VideoId: "bc" + i)
            {
                StreamAvailable = true, SourceUrl = "https://alison.bandcamp.com/track/" + i,
            }).ToList())
        {
            Source = SourceIds.Bandcamp, SourcePageId = "70", SourceType = "a", SourceId = "7", SourceUrl = "https://alison.bandcamp.com/album/7",
        };
        var soundCloudEdition = new DiscographyEdition("soundcloud:9", "soundcloud:9", "Stargazing/Take Off!", "A.L.I.S.O.N", "2016", null, true,
            tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, i + 1, t.Item1, t.Item2 + 400, VideoId: "90" + i)
            {
                SoundCloudCopy = new RawResult(RawKind.Track, "SoundCloud", "90" + i, t.Item1, ["A.L.I.S.O.N"], null, t.Item2 + 400, Officiality.ArtistAccount)
                    { Format = new AudioFormat("aac", 160) },
            }).ToList())
        {
            Source = "SoundCloud",
        };
        var edition = bandcamp with { OtherCopies = [DiscographyCatalog.CopyOf(soundCloudEdition)!] };

        var prepared = await rig.Downloads.PrepareAsync(edition, missingSingles: false, default);

        Assert.That(prepared.Candidates.Select(c => c.Copy.Source), Is.EquivalentTo(new[] { SourceIds.Bandcamp, "SoundCloud" }));
        Assert.That(prepared.Candidates.Single(c => c.Copy.Source == SourceIds.Bandcamp).DurationsMatched, Is.EqualTo(2),
            "the page of Bandcamp is the edition itself: its durations are its own");
        Assert.That(prepared.Candidates[0].Copy.Source, Is.EqualTo(priority == AlbumSourcePriority.Quality ? "SoundCloud" : SourceIds.Bandcamp),
            "«качество» puts AAC 160 of SoundCloud before MP3 128 of Bandcamp; «официальные» puts Bandcamp first");
        Assert.That(prepared.Candidates.Single(c => c.Copy.Source == "SoundCloud").Format, Is.EqualTo(new AudioFormat("aac", 160)));
        var soundCloud = prepared with { Selected = prepared.Candidates.ToList().FindIndex(c => c.Copy.Source == "SoundCloud") };
        var request = DiscographyDownloads.Request(soundCloud, false);
        Assert.That(request.Children!.Select(c => c.Item.Source), Is.All.EqualTo("SoundCloud"), "the chosen copy of SoundCloud is downloaded from SoundCloud");
        Assert.That(request.Children!.Select(c => c.Item.SourceId), Is.EqualTo(new[] { "900", "901" }));
    }
}
