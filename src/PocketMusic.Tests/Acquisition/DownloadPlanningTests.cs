using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The progress and state of parents, the processes of albums, «Повторить альбом» and the output of an album's process.
/// </summary>
[Category("Smoke")]
public sealed class DownloadPlanningTests
{
    private static DownloadJob Album(long id = 1, DownloadKind kind = DownloadKind.Album) =>
        new() { Id = id, Kind = kind, State = DownloadState.Queued, Url = "https://music.youtube.com/playlist?list=A", Title = "Группа крови" };

    private static DownloadJob Track(long id, long parent, int index, DownloadState state = DownloadState.Queued,
        DownloadReason reason = DownloadReason.None) =>
        new() { Id = id, ParentId = parent, Kind = DownloadKind.Track, ItemIndex = index, SourceId = "v" + id, State = state, Reason = reason, Title = "Трек " + index };

    [Test]
    public void PartialAlbum_FailsWithPartialReasonAndKeepsTheImportedTracks()
    {
        var children = new[]
        {
            Track(2, 1, 1, DownloadState.Imported), Track(3, 1, 2, DownloadState.Failed, DownloadReason.Unavailable),
            Track(4, 1, 3, DownloadState.Imported),
        };

        var (state, reason, _) = DownloadAggregation.StateOf(Album(), children);
        var progress = DownloadAggregation.ProgressOf(children);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(DownloadState.Failed));
            Assert.That(reason, Is.EqualTo(DownloadReason.PartialAlbum));
            Assert.That((progress.Imported, progress.Total), Is.EqualTo((2, 3)));
        });
    }

    [Test]
    public void AlbumWithOneCommonError_TellsThatError()
    {
        var children = new[] { Track(2, 1, 1, DownloadState.Failed, DownloadReason.Blocked), Track(3, 1, 2, DownloadState.Failed, DownloadReason.Blocked) };

        Assert.That(DownloadAggregation.StateOf(Album(), children).Reason, Is.EqualTo(DownloadReason.Blocked));
    }

    [Test]
    public void PartialDiscography_CountsAlbumsAndTracks()
    {
        var discography = Album(1, DownloadKind.Discography);
        var albums = new[]
        {
            Album(2) with { ParentId = 1, State = DownloadState.Imported },
            Album(3) with { ParentId = 1, State = DownloadState.Failed, Reason = DownloadReason.PartialAlbum },
        };
        var tracks = new[]
        {
            Track(4, 2, 1, DownloadState.Imported), Track(5, 3, 1, DownloadState.Imported), Track(6, 3, 2, DownloadState.Failed, DownloadReason.Other),
        };

        var (state, reason, _) = DownloadAggregation.StateOf(discography, albums);
        var progress = DownloadAggregation.ProgressOf(tracks, albums);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(DownloadState.Failed));
            Assert.That(reason, Is.EqualTo(DownloadReason.PartialAlbum));
            Assert.That((progress.AlbumsDone, progress.Albums), Is.EqualTo((1, 2)));
            Assert.That((progress.Imported, progress.Total), Is.EqualTo((2, 3)));
        });
    }

    [Test]
    public void ParentState_FollowsTheMostUrgentChild()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadAggregation.StateOf(Album(), [Track(2, 1, 1, DownloadState.Downloading), Track(3, 1, 2, DownloadState.Failed)]).State,
                Is.EqualTo(DownloadState.Downloading));
            Assert.That(DownloadAggregation.StateOf(Album(), [Track(2, 1, 1, DownloadState.WaitingForUser, DownloadReason.LowSpace), Track(3, 1, 2)]),
                Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace, StopKind.None)));
            Assert.That(DownloadAggregation.StateOf(Album(), [Track(2, 1, 1, DownloadState.Imported), Track(3, 1, 2, DownloadState.Cancelled)]).State,
                Is.EqualTo(DownloadState.Imported));
            Assert.That(DownloadAggregation.StateOf(Album(), [Track(2, 1, 1, DownloadState.Cancelled)]).State, Is.EqualTo(DownloadState.Cancelled));
        });
    }

    [TestCase(DownloadState.Failed, DownloadReason.Blocked, 1)]
    [TestCase(DownloadState.WaitingForUser, DownloadReason.ChoiceRequired, 1)]
    [TestCase(DownloadState.WaitingForUser, DownloadReason.SignInRequired, 1)]
    [TestCase(DownloadState.WaitingForUser, DownloadReason.FileAccessRequired, 1)]
    [TestCase(DownloadState.WaitingForUser, DownloadReason.LowSpace, 1)]
    [TestCase(DownloadState.WaitingForUser, DownloadReason.RecheckMismatch, 1)]
    [TestCase(DownloadState.WaitingForNetwork, DownloadReason.WifiRequired, 0)]
    [TestCase(DownloadState.WaitingForNetwork, DownloadReason.NoNetwork, 0)]
    [TestCase(DownloadState.Queued, DownloadReason.None, 0)]
    [TestCase(DownloadState.Downloading, DownloadReason.PeerQueued, 0)]
    [TestCase(DownloadState.Verifying, DownloadReason.None, 0)]
    [TestCase(DownloadState.Paused, DownloadReason.None, 0)]
    [TestCase(DownloadState.Imported, DownloadReason.None, 0)]
    [TestCase(DownloadState.Cancelled, DownloadReason.None, 0)]
    public void OnlyWhatTheOwnerHasToSolveIsCounted(DownloadState state, DownloadReason reason, int count)
    {
        Assert.That(DownloadAggregation.CountForOwner([Track(1, 0, 1, state, reason) with { ParentId = null }]), Is.EqualTo(count));
    }

    [Test]
    public void AnAlbumWithAProblemIsOneAndTheChoicesOfItsTracksAreCountedApart()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadAggregation.CountForOwner([Album() with { State = DownloadState.Failed, Reason = DownloadReason.PartialAlbum },
                Track(2, 1, 1, DownloadState.Imported), Track(3, 1, 2, DownloadState.Failed), Track(4, 1, 3, DownloadState.Failed)]), Is.EqualTo(1));
            Assert.That(DownloadAggregation.CountForOwner([Album() with { State = DownloadState.Downloading }, Track(2, 1, 1, DownloadState.Downloading),
                Track(3, 1, 2, DownloadState.Failed)]), Is.Zero, "the album is not ended yet");
            Assert.That(DownloadAggregation.CountForOwner([Album() with { State = DownloadState.WaitingForUser },
                Track(2, 1, 1, DownloadState.WaitingForUser, DownloadReason.SignInRequired),
                Track(3, 1, 2, DownloadState.WaitingForUser, DownloadReason.SignInRequired)]), Is.EqualTo(1), "one sign-in for all the tracks");
            Assert.That(DownloadAggregation.CountForOwner([Album() with { State = DownloadState.Downloading }, Track(2, 1, 1, DownloadState.Downloading),
                Track(3, 1, 2, DownloadState.WaitingForUser, DownloadReason.ChoiceRequired),
                Track(4, 1, 3, DownloadState.WaitingForUser, DownloadReason.ChoiceRequired)]), Is.EqualTo(2));
        });
    }

    [Test]
    public void ADiscographyIsTheSumOfItsAlbumsWithoutTheSettledOnes()
    {
        DownloadJob Part(long id, bool handled) => Album(id) with
        {
            ParentId = 1, State = DownloadState.Failed, Reason = DownloadReason.PartialAlbum, Discography = new() { Handled = handled },
        };
        var discography = Album(1, DownloadKind.Discography) with { State = DownloadState.Failed, Discography = new() };
        DownloadJob[] jobs = [discography, Part(2, false), Part(3, false), Part(4, true), Track(5, 2, 1, DownloadState.Failed)];

        Assert.Multiple(() =>
        {
            Assert.That(DownloadAggregation.CountForOwner(jobs), Is.EqualTo(2));
            Assert.That(DownloadAggregation.CountForOwner([discography]), Is.EqualTo(1), "its albums were never found");
            Assert.That(DownloadAggregation.CountForOwner([discography with { State = DownloadState.Cancelled }, .. jobs[1..]]), Is.Zero,
                "a cancelled one is not on the screen");
        });
    }

    [Test]
    public void ProgressWithAnUnknownSize_HasNoTotalBytes()
    {
        var progress = DownloadAggregation.ProgressOf([Track(2, 1, 1) with { BytesDone = 10, BytesTotal = 100 }, Track(3, 1, 2) with { BytesDone = 5 }]);

        Assert.Multiple(() =>
        {
            Assert.That(progress.BytesDone, Is.EqualTo(15));
            Assert.That(progress.BytesTotal, Is.Null);
        });
    }

    [Test]
    public void AlbumJob_GivesOneProcessWithTheListOfItems()
    {
        var jobs = new[] { Album(), Track(2, 1, 1), Track(3, 1, 2), Track(4, 1, 3) };

        var units = DownloadPlanner.Plan(jobs);
        var args = YtDlpProtocol.Arguments(units[0], "/staging/downloads/1");

        Assert.Multiple(() =>
        {
            Assert.That(units, Has.Count.EqualTo(1));
            Assert.That(units[0].Owner.Id, Is.EqualTo(1));
            Assert.That(units[0].Indexes, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(args, Does.Contain("-I"));
            Assert.That(args[args.ToList().IndexOf("-I") + 1], Is.EqualTo("1,2,3"));
            Assert.That(args[^1], Is.EqualTo("https://music.youtube.com/playlist?list=A"));
            Assert.That(args, Does.Contain("--continue"));
        });
    }

    [Test]
    public void RetryAlbum_IsOneProcessWithOnlyTheMissingIndexes()
    {
        var jobs = new[]
        {
            Album() with { State = DownloadState.Failed, Reason = DownloadReason.PartialAlbum },
            Track(2, 1, 1, DownloadState.Imported), Track(3, 1, 2, DownloadState.Failed, DownloadReason.Other), Track(4, 1, 3, DownloadState.Imported),
            Track(5, 1, 4, DownloadState.Failed, DownloadReason.Blocked), Track(6, 1, 5, DownloadState.Failed, DownloadReason.Protected),
        };
        var missing = DownloadAggregation.MissingOf(jobs.Skip(1)).Select(j => j.Id).ToHashSet();
        var retried = jobs.Select(j => missing.Contains(j.Id) ? DownloadStateMachine.Apply(j, DownloadTrigger.RetryChild, DownloadReason.None, DateTimeOffset.UnixEpoch).Job : j).ToList();

        var units = DownloadPlanner.Plan(retried);

        Assert.Multiple(() =>
        {
            Assert.That(units, Has.Count.EqualTo(1));
            Assert.That(units[0].Indexes, Is.EqualTo(new[] { 2, 4 }), "imported tracks and the protected one are left out");
            Assert.That(YtDlpProtocol.Arguments(units[0], "/s")[YtDlpProtocol.Arguments(units[0], "/s").ToList().IndexOf("-I") + 1], Is.EqualTo("2,4"));
        });
    }

    [Test]
    public void SingleTrack_HasItsOwnProcess()
    {
        var track = new DownloadJob { Id = 9, Kind = DownloadKind.Track, State = DownloadState.Queued, Url = "https://youtu.be/x", SourceId = "x" };

        var units = DownloadPlanner.Plan([track, Album(), Track(2, 1, 1)]);
        var args = YtDlpProtocol.Arguments(units.Single(u => u.Owner.Id == 9), "/s");

        Assert.Multiple(() =>
        {
            Assert.That(units, Has.Count.EqualTo(2));
            Assert.That(args, Does.Contain("--no-playlist"));
            Assert.That(args[^1], Is.EqualTo("https://youtu.be/x"));
        });
    }

    [Test]
    public void LinkTemplatesEmitArtworkAndSourceAddresses()
    {
        var link = new DownloadJob { Kind = DownloadKind.Link, Url = "https://youtu.be/x", Link = new(LinkType.Unknown) };
        var args = YtDlpProtocol.Arguments(new DownloadUnit(link, [link]), "/s");
        var fields = new[] { "webpage_url", "original_url", "url", "thumbnail", "thumbnails" };

        foreach (var prefix in new[] { "before_dl:PMMETA", "playlist:PMPLAYLIST" })
        {
            var template = args.Single(arg => arg.StartsWith(prefix, StringComparison.Ordinal));
            Assert.That(template.Split(',', '{', '}'), Is.SupersetOf(fields), prefix);
        }
    }

    [Test]
    public void ProcessOutput_UpdatesTheRightChild()
    {
        var unit = DownloadPlanner.Plan([Album(), Track(2, 1, 1), Track(3, 1, 2), Track(4, 1, 3)])[0];

        var started = YtDlpProtocol.Parse("PMMETA\t" + """{"playlist_index":2,"id":"v3","format_id":"251","ext":"webm","filesize":3456789,"duration":215,"acodec":"opus","abr":160}""", owner: unit.Owner)!;
        var progress = YtDlpProtocol.Parse("PMTRANSFER\t3\tv4\t{\"downloaded_bytes\":1000,\"total_bytes\":5000,\"speed\":250,\"eta\":16}")!;
        var finished = YtDlpProtocol.Parse("PMDONE\t2\tv3\t251\t/staging/downloads/1/2/v3.f251.webm")!;
        var byIndexOnly = YtDlpProtocol.Parse("PMTRANSFER\t1\tNA\t{\"downloaded_bytes\":10}")!;

        Assert.Multiple(() =>
        {
            Assert.That(unit.Match(started.Index, started.SourceId)!.Id, Is.EqualTo(3));
            Assert.That(started, Is.EqualTo(new ItemStarted("251", "webm", 3456789, 215000, "Opus 160") { Index = 2, SourceId = "v3" }));
            Assert.That(unit.Match(progress.Index, progress.SourceId)!.Id, Is.EqualTo(4));
            Assert.That(((ItemProgress)progress).BytesDone, Is.EqualTo(1000));
            Assert.That(((ItemProgress)progress).BytesTotal, Is.EqualTo(5000));
            Assert.That(unit.Match(finished.Index, finished.SourceId)!.Id, Is.EqualTo(3));
            Assert.That(((ItemFinished)finished).FilePath, Is.EqualTo("/staging/downloads/1/2/v3.f251.webm"));
            Assert.That(unit.Match(byIndexOnly.Index, byIndexOnly.SourceId)!.Id, Is.EqualTo(2));
            Assert.That(((ItemProgress)byIndexOnly).BytesTotal, Is.Null, "an unknown size stays unknown");
        });
    }

    [TestCase("ERROR: [youtube] abc: Sign in to confirm your age. This video may be inappropriate", EngineError.AgeRestricted)]
    [TestCase("ERROR: [youtube] abc: Video unavailable", EngineError.Unavailable)]
    [TestCase("ERROR: unable to download video data: HTTP Error 403: Forbidden", EngineError.ExpiredLink)]
    [TestCase("ERROR: [youtube] abc: This video is DRM protected", EngineError.Protected)]
    [TestCase("ERROR: [Errno 28] No space left on device", EngineError.InsufficientStorage)]
    [TestCase("ERROR: [youtube] abc: Video unavailable. The uploader has blocked it in your country on copyright grounds", EngineError.RegionRestricted)]
    [TestCase("ERROR: [youtube] abc: The uploader has not made this video available in your country", EngineError.RegionRestricted)]
    public void Errors_AreClassified(string line, EngineError error)
    {
        Assert.That(YtDlpProtocol.Classify(line).Error, Is.EqualTo(error));
    }

    [Test]
    public void TheIdOfARecordingIsNoPartOfItsError()
    {
        var failed = (ItemFailed)YtDlpProtocol.Parse("ERROR: [youtube] aDRMb-12345: Unable to download webpage: timed out", stderr: true)!;

        Assert.That((failed.SourceId, failed.Error), Is.EqualTo(("aDRMb-12345", EngineError.Transient)));
    }

    [Test]
    public void Quality_IsReadable()
    {
        Assert.Multiple(() =>
        {
            Assert.That(YtDlpProtocol.QualityLabel("opus", 160), Is.EqualTo("Opus 160"));
            Assert.That(YtDlpProtocol.QualityLabel("mp4a.40.2", 128), Is.EqualTo("AAC 128"));
        });
    }

    [Test]
    public void OutboundIntentFollowsTheTracksKeptInTheUnit()
    {
        var wifi = Track(2, 1, 1) with { WifiOnly = true };
        var cellular = Track(3, 1, 2) with { WifiOnly = false };
        var unit = new DownloadUnit(Album(), [wifi, cellular]);
        var intent = unit.Intent;

        var reduced = unit with { Tracks = [wifi] };

        Assert.That(intent.WifiOnly, Is.False);
        Assert.That(reduced.Intent.WifiOnly, Is.True);
        var reducedIntent = reduced.Intent;
        Assert.That(reduced.Intent, Is.SameAs(reducedIntent));
        Assert.That(unit.Intent, Is.SameAs(intent));
    }

    [Test]
    public void OutputLine_IsMatchedByPositionAndConfirmedById()
    {
        var unit = new DownloadUnit(Album(), [Track(2, 1, 1), Track(3, 1, 2), Track(4, 1, 3) with { SourceId = "v2" }]);

        Assert.Multiple(() =>
        {
            Assert.That(unit.Match(2, "v3")?.Id, Is.EqualTo(3));
            Assert.That(unit.Match(3, "v2")?.Id, Is.EqualTo(4), "a recording listed twice: the position tells the rows apart");
            Assert.That(unit.Match(1, "v3")?.Id, Is.Null, "the list changed: another recording at this position is not this row");
            Assert.That(unit.MismatchAt(1, "v9")?.Id, Is.EqualTo(2));
            Assert.That(unit.MismatchAt(1, "v2"), Is.Null);
            Assert.That(unit.Match(null, "v3")?.Id, Is.EqualTo(3), "without a position a unique ID is enough");
            Assert.That(unit.Match(null, "v2"), Is.Null, "an ID listed twice without a position is ambiguous");
        });
    }

    [Test]
    public void SameRecordingInTwoAlbums_IsTransferredOnce()
    {
        var first = Album(1);
        var second = Album(10) with { Url = "https://music.youtube.com/playlist?list=B" };
        var jobs = new[]
        {
            first, second,
            Track(2, 1, 1) with { Source = "YouTubeMusic", SourceId = "same" },
            Track(11, 10, 1) with { Source = "YouTubeMusic", SourceId = "same" },
            Track(12, 10, 2) with { Source = "YouTubeMusic", SourceId = "other" },
        };

        var units = DownloadPlanner.Plan(jobs);
        var whileBusy = DownloadPlanner.Plan(jobs, new HashSet<long> { 2 });

        Assert.Multiple(() =>
        {
            Assert.That(units.SelectMany(u => u.Tracks).Select(t => t.Id), Is.EquivalentTo(new long[] { 2, 12 }));
            Assert.That(whileBusy.SelectMany(u => u.Tracks).Select(t => t.Id), Is.EqualTo(new long[] { 12 }));
        });
    }

    [Test]
    public void SoulseekFallbackUsesItsOwnEngineAlongsideTheExistingAlbumUnit()
    {
        var album = Album() with { Url = null, Source = "MusicBrainz", Discography = new() };
        var first = Track(2, 1, 1) with { Source = "YouTubeMusic", Url = "https://music.youtube.com/watch?v=first" };
        var second = Track(3, 1, 2) with { Source = SourceIds.Soulseek, Url = "slsk://peer/file" };
        var third = Track(4, 1, 3) with { Source = "YouTube", Url = "https://youtube.com/watch?v=third" };

        var units = DownloadPlanner.Plan([album, first, second, third]);

        Assert.That(units.Select(unit => unit.Owner), Is.EqualTo(new[] { album, second }));
        Assert.That(units[0].Tracks, Is.EqualTo(new[] { first, third }));
        Assert.That(units[1].Tracks, Is.EqualTo(new[] { second }));
    }

    [Test]
    public void ChosenCopyOfAnAlbumTrack_IsItsOwnProcess()
    {
        var chosen = Track(3, 1, 2) with { CandidateRef = "https://youtube.com/watch?v=c2", Url = "https://youtube.com/watch?v=c2", Source = "YouTube" };

        var units = DownloadPlanner.Plan([Album(), Track(2, 1, 1), chosen]);

        Assert.Multiple(() =>
        {
            Assert.That(units, Has.Count.EqualTo(2));
            Assert.That(units.Single(u => u.Tracks.Contains(chosen)).IsPlaylist, Is.False);
            Assert.That(YtDlpProtocol.Arguments(units.Single(u => u.Tracks.Contains(chosen)), "/s")[^1], Is.EqualTo("https://youtube.com/watch?v=c2"));
        });
    }

    [Test]
    public void TracksOfOneAlbumWithDifferentExtractorVersions_AreSeparateProcesses()
    {
        var units = DownloadPlanner.Plan([Album(), Track(2, 1, 1) with { EngineVersion = "2026.11.01" }, Track(3, 1, 2), Track(4, 1, 3) with { EngineVersion = "2026.11.01" }]);

        Assert.Multiple(() =>
        {
            Assert.That(units, Has.Count.EqualTo(2));
            Assert.That(units.Select(u => u.Indexes), Is.EquivalentTo(new[] { new[] { 1, 3 }, new[] { 2 } }));
        });
    }

    [Test]
    public void AlbumWithCancelledTracks_IsDoneButOffersTheMissingOnes()
    {
        var children = new[] { Track(2, 1, 1, DownloadState.Imported), Track(3, 1, 2, DownloadState.Cancelled) };

        var (state, reason, _) = DownloadAggregation.StateOf(Album(), children);
        var album = Album() with { State = state, Reason = reason };

        Assert.Multiple(() =>
        {
            Assert.That((state, reason), Is.EqualTo((DownloadState.Imported, DownloadReason.PartialAlbum)));
            Assert.That(DownloadActions.For(album, hasRetryableTracks: true), Is.EqualTo(new[] { DownloadAction.Open, DownloadAction.RetryAlbum }));
            Assert.That(DownloadAggregation.StateOf(Album(), [Track(2, 1, 1, DownloadState.Imported)]).Reason, Is.EqualTo(DownloadReason.None));
        });
    }

    [Test]
    public void TrackOfAnAlbumThatNeedsAChoice_IsListedUnderNeedsAction()
    {
        var now = DateTimeOffset.UnixEpoch;
        var waiting = Track(3, 1, 2, DownloadState.WaitingForUser, DownloadReason.ChoiceRequired);
        var album = Album() with { State = DownloadState.Downloading };

        var sections = DownloadActions.Group([album, Track(2, 1, 1, DownloadState.Downloading), waiting], now);

        Assert.Multiple(() =>
        {
            Assert.That(sections.Single(s => s.Section == DownloadSection.NeedsAction).Jobs, Is.EqualTo(new[] { waiting }));
            Assert.That(sections.Single(s => s.Section == DownloadSection.Active).Jobs, Is.EqualTo(new[] { album }));
        });
    }

    [Test]
    public void ADownloadThatSearchesOrWaitsAtThePeerStaysUnderWaiting()
    {
        // «Продолжить» passes through the search and the queue at the peer: the row stays where it was until a file comes.
        DownloadJob Single(DownloadState state, DownloadReason reason = DownloadReason.None) => Album() with { Id = 7, Kind = DownloadKind.Track, State = state, Reason = reason };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Paused)), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Queued)), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Resolving)), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Downloading, DownloadReason.PeerQueued)), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Downloading)), Is.EqualTo(DownloadSection.Active));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Verifying)), Is.EqualTo(DownloadSection.Active));
            Assert.That(DownloadActions.SectionOf(Single(DownloadState.Publishing)), Is.EqualTo(DownloadSection.Active));
        });
    }

    [Test]
    public void PublishingJob_OffersNothingAndOthersCanAlwaysBeStopped()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.For(Track(2, 1, 1, DownloadState.Publishing)), Is.Empty);
            Assert.That(DownloadActions.For(Track(2, 1, 1, DownloadState.WaitingForUser, DownloadReason.ChoiceRequired)),
                Does.Contain(DownloadAction.Pause).And.Contain(DownloadAction.Cancel));
        });
    }

    [Test]
    public void LowSpaceOnEitherVolume_StopsTheTransfer()
    {
        const long gigabyte = 1024L * 1024 * 1024;

        Assert.Multiple(() =>
        {
            Assert.That(SpacePolicy.MustStop(10_000_000, 10 * gigabyte, 10 * gigabyte), Is.False);
            Assert.That(SpacePolicy.MustStop(10_000_000, 1024, 10 * gigabyte), Is.True);
            Assert.That(SpacePolicy.MustStop(10_000_000, 10 * gigabyte, 1024), Is.True, "the collection must still take the copy");
        });
    }

    [Test]
    public void CandidateReference_GivesTheSourceId()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadCandidates.SourceIdOf(new DownloadCandidate("YouTube:c2", "", null, null, "YouTube", null, null)), Is.EqualTo("c2"));
            Assert.That(DownloadCandidates.SourceIdOf(new DownloadCandidate("c2", "", null, null, "YouTube", null, null)), Is.EqualTo("c2"));
            Assert.That(DownloadCandidates.SourceIdOf(new DownloadCandidate("https://youtube.com/watch?v=c2", "", null, null, "YouTube", null, null)), Is.Null);
        });
    }
}
