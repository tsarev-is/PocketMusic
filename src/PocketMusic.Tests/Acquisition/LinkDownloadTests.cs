using System.Runtime.CompilerServices;
using System.Text.Json;
using ATL;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

public class LinkDownloadTests
{
    private static string Fixture(string file) => Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "links", file);

    [TestCase("https://m.youtube.com/watch?v=abc&list=PLabc", LinkType.Track, "abc")]
    [TestCase("https://youtu.be/abc?si=token", LinkType.Track, "abc")]
    [TestCase("https://www.youtube.com/shorts/abc", LinkType.Track, "abc")]
    [TestCase("https://music.youtube.com/browse/MPREb_123", LinkType.Album, "MPREb_123")]
    [TestCase("https://music.youtube.com/playlist?list=OLAK5uy_ab", LinkType.Album, "OLAK5uy_ab")]
    [TestCase("https://www.youtube.com/playlist?list=PLabc", LinkType.Playlist, "PLabc")]
    [TestCase("https://music.youtube.com/browse/UCabc", LinkType.MusicService, "UCabc")]
    [TestCase("https://youtube.com/@Artist/releases", LinkType.Channel, null)]
    public void IdentifiesTheTargetWithoutResolvingIt(string url, LinkType type, string? id)
    {
        var link = DownloadLinks.Extract(url).Single();
        Assert.That((link.Type, link.Id), Is.EqualTo((type, id)));
    }

    [Test]
    public void SharedTextDeduplicatesNormalizedUrlsAndKeepsTheSites()
    {
        var links = DownloadLinks.Extract("Вот: https://youtu.be/abc?si=test и https://youtu.be/abc?feature=share, https://soundcloud.com/user/song?utm_medium=x.");
        Assert.That(links.Select(l => (l.Source, l.Url)), Is.EqualTo(new[] { ("YouTube", "https://youtu.be/abc"), ("SoundCloud", "https://soundcloud.com/user/song") }));
        Assert.That(DownloadLinks.Extract("Просто текст без ссылки"), Is.Empty);
        Assert.That(DownloadLinks.Parse("https://youtube.com.example.org/video")!.Source, Is.EqualTo("youtube.com.example.org"));
    }

    [TestCase("https://artist.bandcamp.com/track/test", DownloadReason.Bandcamp, DownloadAction.Remove)]
    [TestCase("https://www.youtube.com/browse/UCabc", DownloadReason.Channel, DownloadAction.FindArtist)]
    public async Task LocallyTerminalLinksNeverScheduleAnExtractor(string url, DownloadReason reason, DownloadAction action)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse(url)!.Request(true));
        var job = await h.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Failed, reason)));
        Assert.That(DownloadActions.For(job).First(), Is.EqualTo(action));
        Assert.That(h.Work.Scheduled, Is.Empty);
    }

    [Test]
    public async Task DisabledYouTubeWaitsForConsentAndThenForTheNetwork()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Network.IsConnected = false;
        await h.Coordinator.SetYouTubeAsync(false);
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/abc")!.Request(h.Coordinator.YouTubeEnabled));
        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.SourceDisabled));
        Assert.That(h.Work.Scheduled, Is.Empty);
        await h.Coordinator.SetYouTubeAsync(true);
        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.NoNetwork));
        h.Network.IsConnected = true;
        await h.RunAsync();
        var job = await h.JobAsync(id);
        Assert.That((job.Kind, job.State), Is.EqualTo((DownloadKind.Track, DownloadState.Imported)));
        var repeat = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/abc?si=again")!.Request(true));
        Assert.That((await h.JobAsync(repeat)).Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
        Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
    }

    [Test]
    public void CorpusErrorsKeepUnsupportedSitesOutOfExtractorRollback()
    {
        var expected = new Dictionary<string, EngineError>
        {
            ["e01"] = EngineError.Unavailable, ["e02"] = EngineError.Protected, ["e03"] = EngineError.AgeRestricted,
            ["e04"] = EngineError.RegionRestricted, ["bc01"] = EngineError.Unsupported, ["e05"] = EngineError.Unavailable,
            ["bot-check"] = EngineError.Blocked, ["fmt-missing"] = EngineError.FormatUnsupported, ["unsupported2"] = EngineError.Unsupported,
        };
        foreach (var line in File.ReadLines(Fixture("errors.tsv")))
        {
            var fields = line.Split('\t');
            Assert.That(YtDlpProtocol.Classify(fields[1]).Error, Is.EqualTo(expected[fields[0]]), fields[0]);
        }
        Assert.That(YtDlpProtocol.Classify("ERROR: DRM protected").Error, Is.EqualTo(EngineError.Protected));
        Assert.That(YtDlpProtocol.Classify("ERROR: nsig extraction failed").Error, Is.EqualTo(EngineError.ExtractorBroken));
    }

    [Test]
    public void UnknownExtractorErrorShowsItsRedactedMessageInDetails()
    {
        var failed = (ItemFailed)YtDlpProtocol.Parse("ERROR: [youtube] abc: Unexpected response at https://example.org/a?token=secret", true)!;
        Assert.That(failed.Error, Is.EqualTo(EngineError.Unavailable));
        Assert.That(failed.Code, Does.Contain("Unexpected response").And.Not.Contain("secret"));
        var job = new DownloadJob { State = DownloadState.Failed, Reason = DownloadReason.Unavailable, Link = new(LinkType.Track), ErrorDetail = failed.Code };
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Недоступно"));
        Assert.That(string.Join("\n", DownloadTexts.DetailLines(job)), Does.Contain("Unexpected response"));
    }

    [Test]
    public void AlbumResponseReadsEditionFieldsFromItsHeaderAndTrackShelf()
    {
        using var album = JsonDocument.Parse("""
            {"musicResponsiveHeaderRenderer":{"title":{"runs":[{"text":"A Moon Shaped Pool"}]},
              "subtitle":{"runs":[{"text":"2016"},{"text":"Radiohead","navigationEndpoint":{"browseId":"UCartist"}}]}},
             "musicShelfRenderer":{"contents":[{"musicResponsiveListItemRenderer":{"videoId":"qIm0fsMo0Rg","text":"3:41"}}]},
             "suggestions":{"musicShelfRenderer":{"contents":[{"musicResponsiveListItemRenderer":{"videoId":"other","text":"6:00"}}]}}}
            """);
        var edition = YouTubeAlbums.Parse(album.RootElement);
        Assert.That((edition.Title, edition.Artist, edition.Year), Is.EqualTo(("A Moon Shaped Pool", "Radiohead", 2016)));
        Assert.That(edition.Tracks, Is.EqualTo(new[] { new EditionTrack("qIm0fsMo0Rg", 221000) }));
    }

    [TestCase("https://soundcloud.com/artist")]
    [TestCase("https://soundcloud.com/artist/tracks")]
    [TestCase("https://soundcloud.com/artist/albums")]
    [TestCase("https://soundcloud.com/artist/reposts")]
    [TestCase("https://soundcloud.com/artist/likes")]
    public void SoundCloudArtistPagesNeverExpand(string url)
    {
        var link = DownloadLinks.Parse(url)!;
        Assert.That((link.Type, link.Artist, link.Request(true).Item.InitialReason),
            Is.EqualTo((LinkType.Channel, "artist", DownloadReason.Channel)));
    }

    [TestCase("https://youtube.com/feed/trending")]
    [TestCase("https://youtube.com/results?search_query=concert")]
    public void YouTubeDiscoveryPagesDoNotStartAnExtractor(string url) =>
        Assert.That(DownloadLinks.Parse(url)!.Request(true).Item.InitialReason, Is.EqualTo(DownloadReason.Unsupported));

    [Test]
    public void UnknownCollectionsOverTheDiscoveryLimitCreateNoTracks()
    {
        var json = JsonSerializer.Serialize(new { entries = Enumerable.Repeat(new { id = "x" }, LinkOutput.DiscoveryLimit + 1) });
        var error = Assert.Throws<EngineFailedException>(() => LinkOutput.Collection(json,
            new() { Url = "https://example.test/profile", Link = new(LinkType.Unknown) }, null));
        Assert.That(error!.Error, Is.EqualTo(EngineError.Unsupported));
    }

    private static async IAsyncEnumerable<EngineEvent> Report(EngineEvent item)
    {
        await Task.Yield();
        yield return item;
    }

    [Test]
    public async Task ConnectionLossDuringResolutionWaitsThenResolvesTheSameLinkAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/abc")!.Request(true));
        var error = YtDlpProtocol.Parse("ERROR: [youtube] abc: Unable to download webpage: Connection reset", true)!;
        // The first extractor error precedes Android's network notification.
        h.Engine.Scripts.Enqueue((_, _, _) => Report(error));
        h.Engine.Scripts.Enqueue((_, _, _) =>
        {
            h.Network.IsConnected = false;
            return Report(error);
        });
        await h.RunAsync();
        var waiting = await h.JobAsync(id);
        Assert.That((waiting.State, waiting.Reason, waiting.Attempt), Is.EqualTo((DownloadState.WaitingForNetwork, DownloadReason.NoNetwork, 2)));
        h.Network.IsConnected = true;
        await h.Coordinator.RecheckAsync();
        await h.RunAsync();
        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(h.Engine.Units.Select(u => u.Owner.Id), Is.EqualTo(new[] { id, id, id }));
    }

    [TestCase("Connection reset", DownloadReason.Blocked)]
    [TestCase("HTTP Error 429", DownloadReason.Other)]
    [TestCase("Unable to download webpage: HTTP Error 503", DownloadReason.Other)]
    public async Task YouTubeRetriesTransientFailuresBeforeChoosingTheFinalReason(string message, DownloadReason reason)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/abc")!.Request(true));
        for (var i = 0; i < DownloadHarness.Fast.MaxAttempts; i++)
            h.Engine.Scripts.Enqueue((_, _, _) => Report(YtDlpProtocol.Parse("ERROR: " + message, true)!));
        await h.RunAsync();
        var job = await h.JobAsync(id);
        Assert.That((job.State, job.Reason, job.Attempt), Is.EqualTo((DownloadState.Failed, reason, DownloadHarness.Fast.MaxAttempts)));
    }

    [TestCase("This live event will begin in 3 hours")]
    [TestCase("Premieres in 12 minutes")]
    public async Task PremiereWithoutPreprocessOutputCanBeRetriedLater(string message)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/premiere")!.Request(true));
        h.Engine.Scripts.Enqueue((_, _, _) => Report(YtDlpProtocol.Parse("ERROR: [youtube] premiere: " + message, true)!));
        await h.RunAsync();
        var job = await h.JobAsync(id);
        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.Live, "is_upcoming")));
        Assert.That(DownloadTexts.Status(job), Does.Contain("премьера"));
        Assert.That(DownloadActions.For(job).First(), Is.EqualTo(DownloadAction.RetryLater));
        Assert.That(DownloadTexts.ActionLabel(DownloadAction.RetryLater), Is.EqualTo("Повторить позже"));
        await h.Coordinator.RetryAsync(id);
        await h.RunAsync();
        Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task DiscoveredCollectionIsResolvedBeforeIndividualFilesArePublished()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://example.test/set")!.Request(true));
        h.Engine.Scripts.Enqueue((_, _, _) => Report(new PlaylistDiscovered()));
        h.Engine.Scripts.Enqueue((unit, _, _) => Report(LinkOutput.Collection(
            """{"title":"Set","entries":[{"id":"one","title":"One"},{"id":"two","title":"Two"}]}""", unit.Owner, null)));
        await h.RunAsync();
        Assert.That(h.Engine.Units.Select(u => u.Owner.Link!.Type), Is.EqualTo(new[] { LinkType.Unknown, LinkType.Playlist, LinkType.Playlist }));
        Assert.That((await h.ChildrenAsync(id)).Select(t => t.State), Is.All.EqualTo(DownloadState.Imported));
        Assert.That(h.Safety.LibraryFiles(), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AlbumFilesPublishTogetherInEditionOrderWithTrackNumbers()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var release = DownloadLinks.Parse("https://music.youtube.com/playlist?list=OLAK5uy_test")!;
        var id = await h.Coordinator.EnqueueAsync(release.Request(true));
        const int count = 12;
        var entries = Enumerable.Range(1, count).Select(i => new { title = $"Song {i}", id = $"v{i}", artist = "Band" });
        var json = JsonSerializer.Serialize(new { title = "Edition", entries });
        h.Engine.Scripts.Enqueue((unit, _, _) => Report(LinkOutput.Collection(json, unit.Owner, new("Edition", "Band", 2007, []))));
        await h.RunAsync();
        var jobs = await h.ChildrenAsync(id);
        Assert.That(jobs, Has.Count.EqualTo(count));
        foreach (var job in jobs)
        {
            var info = await new ShellQueries(h.Library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
            Assert.That(info!.Path, Does.EndWith($"Band/2007 - Edition/{job.ItemIndex:00} - Song {job.ItemIndex}.mp3"));
            Assert.That(new Track(info.Path).TrackNumber, Is.EqualTo(job.ItemIndex));
        }
    }

    [TestCase(DownloadReason.Private, DownloadReason.Protected)]
    [TestCase(DownloadReason.Protected, DownloadReason.Protected)]
    public void TerminalPlaylistEntriesKeepThePartialLabelAndHaveNoAlbumRetry(DownloadReason first, DownloadReason second)
    {
        var parent = new DownloadJob { Kind = DownloadKind.Album, Link = new(LinkType.Playlist, Available: 0, Total: 2) };
        DownloadJob Failed(DownloadReason reason) => new() { Kind = DownloadKind.Track, State = DownloadState.Failed, Reason = reason };
        var children = new List<DownloadJob> { Failed(first), Failed(second) };
        Assert.That(DownloadAggregation.StateOf(parent, children).Reason, Is.EqualTo(DownloadReason.EmptyPlaylist));
        children.Add(new() { Kind = DownloadKind.Track, State = DownloadState.Imported });
        var (state, reason, _) = DownloadAggregation.StateOf(parent, children);
        parent = parent with { State = state, Reason = reason, Link = new(LinkType.Playlist, Available: 1, Total: 3) };
        Assert.That(state, Is.EqualTo(DownloadState.Imported));
        Assert.That(DownloadTexts.Status(parent), Is.EqualTo("Частичный плейлист: 1 из 3 доступны"));
        Assert.That(DownloadActions.For(parent, hasRetryableTracks: DownloadAggregation.MissingOf(children).Count > 0),
            Is.EqualTo(new[] { DownloadAction.Open }));
    }

    [Test]
    public void MissingTransferMeasurementsStayUnknown()
    {
        var progress = (ItemProgress)YtDlpProtocol.Parse("PMTRANSFER\t2\tx\t{\"downloaded_bytes\":450,\"speed\":NaN,\"eta\":NaN}")!;
        Assert.That((progress.Index, progress.SourceId, progress.BytesDone), Is.EqualTo((2, "x", 450L)));
        Assert.That(progress.Speed, Is.Null);
        Assert.That(progress.Eta, Is.Null);
        Assert.That(progress.BytesTotal, Is.Null);
        var job = new DownloadJob { Link = new(LinkType.Track, Bitrate: 160), ExpectedDurationMs = 240000 };
        Assert.That(SpacePolicy.ExpectedSize(job), Is.EqualTo(4800000));
        Assert.That(SpacePolicy.Required(SpacePolicy.ExpectedSize(job with { ExpectedDurationMs = null })), Is.EqualTo(SpacePolicy.MinimumReserve));
    }

    [TestCase("is_live", "[]", EngineError.Live)]
    [TestCase("is_upcoming", "[]", EngineError.Live)]
    [TestCase("not_live", """[{"acodec":"none","vcodec":"vp9"}]""", EngineError.NoAudio)]
    [TestCase("not_live", """[{"acodec":"opus","vcodec":"vp9"}]""", EngineError.MuxedOnly)]
    [TestCase("not_live", """[{"acodec":"none","vcodec":"none"},{"acodec":"aac","vcodec":"avc1"}]""", EngineError.MuxedOnly)]
    public void DistinguishesUnplayableFormatsInTheDownloadRun(string live, string formats, EngineError expected)
    {
        using var doc = JsonDocument.Parse($$"""{"live_status":"{{live}}","formats":{{formats}}}""");
        Assert.That(LinkOutput.FormatProblem(doc.RootElement), Is.EqualTo(expected));
    }

    [Test]
    public void AlbumListingKeepsOrderAndComparesWithTheIndependentEditionDuration()
    {
        var owner = new DownloadJob { Kind = DownloadKind.Link, Source = "YouTubeMusic", Link = new(LinkType.Album) };
        var listing = LinkOutput.Collection(File.ReadAllText(Fixture("in-rainbows.json")), owner, null);
        Assert.That(listing.Parent.Title, Is.EqualTo("Radiohead · In Rainbows"));
        Assert.That(listing.Tracks.Select(t => t.Index), Is.EqualTo(Enumerable.Range(1, 10)));
        var mismatch = LinkOutput.Collection("""
            {"title":"Album - A Moon Shaped Pool","entries":[{"id":"yI2oS2hoL0k","channel":"Radiohead","title":"Burn The Witch","duration":240}]}
            """, owner, new("A Moon Shaped Pool", "Radiohead", 2016, [new("qIm0fsMo0Rg", 221000)]));
        var clip = mismatch.Tracks.Single();
        Assert.That(clip.Link!.EditionMismatch, Is.True);
        Assert.That(clip.ExpectedDurationMs, Is.EqualTo(240000));
        Assert.That(DownloadTexts.SourceLine(new() { Link = clip.Link }), Does.Contain("Расхождение с изданием"));
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.m4a")]
    [TestCase("plain.opus")]
    public async Task VerifiedFilesReceiveSourceTags(string file)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var dir = h.StagingOf(1);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, file);
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "audio", file), path);
        var job = new DownloadJob { Title = "15 Step", Album = "In Rainbows", Artist = "Radiohead",
            Link = new(LinkType.Track, "Radiohead", 2007, 1) };
        Assert.That(h.Files.WriteSourceTags(path, job), Is.True);
        var tags = new Track(path);
        Assert.That((tags.Title, tags.Artist, tags.Album, tags.Year, tags.TrackNumber), Is.EqualTo(("15 Step", "Radiohead", "In Rainbows", 2007, 1)));
    }

    [Test]
    public async Task RollingHealthDropsOldOperationsAndDistinguishesBlockedAndBroken()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var health = new YouTubeHealth(h.Library.Writer, h.Library.Time);
        await health.RecordAsync(EngineError.Blocked);
        Assert.That((await health.ReadAsync()).Blocked, Is.True);
        h.Library.Time.Advance(TimeSpan.FromHours(25));
        for (var i = 0; i < 50; i++) await health.RecordAsync(i < 3 ? EngineError.ExtractorBroken : null);
        var day = await health.ReadAsync();
        Assert.That((day.Total, day.SuccessPercent, day.ExtractionErrors), Is.EqualTo((50, 94, false)));
        h.Library.Time.Advance(TimeSpan.FromHours(25));
        for (var i = 0; i < 3; i++) await health.RecordAsync(EngineError.ExtractorBroken);
        Assert.That((await health.ReadAsync()).ExtractionErrors, Is.True);
    }

    [TestCase(18, 20)]
    [TestCase(0, 3)]
    public async Task UnavailablePlaylistRowsStayVisibleAndOutOfTheTransfer(int available, int total)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var link = DownloadLinks.Parse("https://youtube.com/playlist?list=PLx")!;
        var id = await h.Coordinator.EnqueueAsync(link.Request(true));
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        var entries = Enumerable.Range(1, total).Select(i => new { id = "vid" + i, title = i <= available ? "Track" : "[Deleted video]" });
        var collection = LinkOutput.Collection(JsonSerializer.Serialize(new { title = "Mix", entries }), await h.JobAsync(id), null);
        await h.Store.ExpandAsync(id, DownloadKind.Album, collection.Parent, collection.Tracks);
        var parent = await h.JobAsync(id);
        var jobs = await h.Store.GetAllAsync();
        Assert.That(DownloadPlanner.Plan(jobs).SelectMany(u => u.Indexes), Is.EqualTo(Enumerable.Range(1, available)));
        Assert.That(jobs.Count(j => j.ParentId == id && j.Reason == DownloadReason.Private), Is.EqualTo(total - available));
        Assert.That(DownloadTexts.Status(parent), Is.EqualTo(available == 0 ? "Ни один элемент плейлиста не доступен" : "Частичный плейлист: 18 из 20 доступны"));
        if (available == 0) Assert.That(DownloadActions.For(parent).First(), Is.EqualTo(DownloadAction.Remove));
    }

    [TestCase("YouTubeMusic", "music_track", "Song", "Artist", "Opus 160")]
    [TestCase("YouTube", "video", "Video title", "Channel", "AAC 128")]
    public async Task DownloadMetadataReachesPublishedFileAndSurvivesClearingJobs(string source, string official, string title, string artist, string quality)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var music = source == "YouTubeMusic";
        var url = music ? "https://music.youtube.com/watch?v=abc" : "https://youtu.be/abc";
        async IAsyncEnumerable<EngineEvent> Transfer(DownloadUnit unit, string folder, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            var extension = music ? "webm" : "m4a";
            var metadata = JsonSerializer.Serialize(new { id = "abc", title = "Video title", channel = "Channel",
                track = music ? "Song" : null, artist = music ? "Artist" : null, album = music ? "Release" : null,
                track_number = music ? 2 : 0, release_year = music ? 2007 : 0, ext = extension, format_id = "chosen",
                acodec = music ? "opus" : "mp4a.40.2", abr = music ? 160 : 128.5 });
            yield return LinkOutput.Started(metadata, unit.Owner);
            var file = Path.Combine(folder, "abc.fchosen." + extension);
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "audio", music ? "webm-opus.webm" : "plain.m4a"), file);
            yield return new ItemFinished(file, "chosen") { SourceId = "abc" };
        }
        h.Engine.Scripts.Enqueue(Transfer);
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse(url)!.Request(true));
        await h.RunAsync();
        var job = await h.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That((job.Title, job.Artist, job.Quality), Is.EqualTo((title, artist, quality)));
        await h.Coordinator.ClearDoneAsync();
        var details = await new ShellQueries(h.Library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
        Assert.That((details!.OriginId, details.OriginUrl, details.Quality, details.Officiality), Is.EqualTo((source + ":abc", url, quality, official)));
        Assert.That(await h.Library.Database.ReadAsync(c => c.Scalar<string>("SELECT engine_version FROM provenance WHERE source='download'")),
            Is.EqualTo(h.Engine.ActiveVersion));
        if (music) Assert.That(details.Path, Does.Contain("Artist/2007 - Release/02 - Song.webm"));
        Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RepeatedPlaylistAddsOnlyNewTracksInTheirSourceOrder()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var link = DownloadLinks.Parse("https://music.youtube.com/playlist?list=PLtest")!;
        var titles = new List<string> { "One", "Three" };
        async IAsyncEnumerable<EngineEvent> Listing(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            var entries = titles.Select(name => new { id = name, title = name, artist = "Artist" });
            yield return LinkOutput.Collection(JsonSerializer.Serialize(new { title = "Вечер", entries }), unit.Owner, null);
        }
        foreach (var repeat in new[] { false, true })
        {
            if (repeat)
            {
                titles.Insert(1, "Two");
                link = DownloadLinks.Parse("https://youtube.com/playlist?list=PLtest")!;
            }
            h.Engine.Scripts.Enqueue(Listing);
            var id = await h.Coordinator.EnqueueAsync(link.Request(true));
            var alternate = DownloadLinks.Parse("https://www.youtube.com/playlist?list=PLtest")!;
            Assert.That(await h.Coordinator.EnqueueAsync(alternate.Request(true)), Is.EqualTo(id));
            await h.RunAsync();
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        }
        Assert.That(h.Engine.Units.Where(u => u.IsPlaylist).SelectMany(u => u.Tracks).Select(t => t.Title),
            Is.EqualTo(new[] { "One", "Three", "Two" }));
        var order = await h.Library.Database.ReadAsync(c => c.Query("""
            SELECT j.title FROM playlist p JOIN playlist_item i ON i.playlist_id=p.id
            JOIN download_job j ON j.id=(SELECT min(id) FROM download_job WHERE track_id=i.track_id)
            WHERE p.kind='imported' AND p.name='Вечер' ORDER BY i.pos
            """, r => r.GetString(0)));
        Assert.That(order, Is.EqualTo(titles));
        Assert.That(await h.Library.Database.ReadAsync(c => c.Scalar<int>("SELECT count(*) FROM playlist")), Is.EqualTo(1));
    }
}
