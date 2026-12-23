using PocketMusic.Core.Library;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// What the app chose passes over a track with «Меньше такого», and only a press on its row plays it.
/// </summary>
public sealed class DislikedPlaybackTests
{
    private static readonly QueueSource Mix = new(RecommendationSurfaces.Mix, "issue:1", "Микс 1");

    private static readonly long[] Tracks = [1, 2, 3, 4, 5];

    private static CoordinatorPlayback Rig(params long[] disliked)
    {
        var rig = new CoordinatorPlayback();
        rig.Catalogue.Disliked.UnionWith(disliked);
        return rig;
    }

    private static long? Current(CoordinatorPlayback rig) => rig.State.Queue.Current?.TrackId;

    private static long[] Window(CoordinatorPlayback rig) => [.. rig.Player.Items.Select(i => i.Entry.TrackId)];

    private static long[] Passed(CoordinatorPlayback rig) => [.. rig.State.Queue.Entries.Where(e => rig.State.PassedOver.Contains(e.EntryId)).Select(e => e.TrackId)];

    private static long Entry(CoordinatorPlayback rig, long track) => rig.State.Queue.Entries.Single(e => e.TrackId == track).EntryId;

    private static void Play(CoordinatorPlayback rig, QueueSource? source = null, int start = 0, bool whole = true, bool shuffle = false, long position = 0) =>
        rig.Engine.PlayContext(new QueueContext(source ?? Mix, Tracks, start, shuffle, position, OriginSurface: PlaybackSurfaces.Playlist) { AsWhole = whole });

    [Test]
    public void AMixPassesOverADislikedTrackInBothDirectionsUntilItIsPressed()
    {
        var rig = Rig(1, 3);
        Play(rig);
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((2L, true)), "the mix begins with the first track it does not pass over");
        Assert.That(Window(rig), Is.EqualTo(new long[] { 2, 4, 5 }), "the player never gets it, and does not come to it by itself");
        Assert.That(Passed(rig), Is.EqualTo(new long[] { 1, 3 }));
        Assert.That(rig.State.Queue.Entries, Has.Length.EqualTo(5), "it stays in the list");

        rig.Engine.Next();
        Assert.That(Current(rig), Is.EqualTo(4));
        rig.Engine.Previous();
        Assert.That(Current(rig), Is.EqualTo(2));

        rig.Engine.JumpTo(Entry(rig, 3));
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((3L, true)), "a press on its row plays it");
        rig.Engine.Next();
        rig.Engine.Previous();
        Assert.That(Current(rig), Is.EqualTo(2), "once");
    }

    [Test]
    public void ARepeatedMixPassesOverItInEveryRound()
    {
        var rig = Rig(1);
        Play(rig, start: 4, whole: false);
        rig.Engine.SetRepeat(RepeatMode.All);

        Assert.That(Window(rig).Skip(rig.Player.CurrentIndex + 1).First(), Is.EqualTo(2), "the player goes on with the second row");
        rig.Engine.Next();
        Assert.That(Current(rig), Is.EqualTo(2));
    }

    [Test]
    public void AMixStartedFromTheRowOfADislikedTrackBeginsWithIt()
    {
        var rig = Rig(3);
        Play(rig, start: 2, whole: false);
        Assert.That(Current(rig), Is.EqualTo(3));

        // Its press holds for this time only, and «Повтор трека» is another wish of the owner.
        rig.Engine.SetRepeat(RepeatMode.All);
        Assert.That(Window(rig)[(rig.Player.CurrentIndex + 1)..], Does.Not.Contain(3));
    }

    [Test]
    public void AShuffledMixNeverBeginsWithIt([Values(1, 2, 3, 4, 5, 6, 7, 8)] int _)
    {
        var rig = Rig(1, 2, 3, 4);
        Play(rig, shuffle: true);
        Assert.That(Current(rig), Is.EqualTo(5));
        Assert.That(Window(rig), Is.EqualTo(new long[] { 5 }));
    }

    [Test]
    public void AMixThatGoesOnFromADislikedTrackBeginsTheNextOneFromItsStart()
    {
        var rig = Rig(3);
        Play(rig, start: 2, position: 90_000);
        Assert.That((Current(rig), rig.State.PositionMs), Is.EqualTo((4L, 0L)));

        rig = Rig(3);
        Play(rig, start: 1, position: 90_000);
        Assert.That((Current(rig), rig.State.PositionMs), Is.EqualTo((2L, 90_000L)));
    }

    [Test]
    public void WhatTheOwnerChosePlaysAsItIs()
    {
        var rig = Rig(1, 3);
        Play(rig, new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"));
        Assert.That(Window(rig), Is.EqualTo(Tracks), "an album");
        Assert.That(Passed(rig), Is.Empty);

        Play(rig);
        rig.Engine.Insert([3], next: true);
        rig.Engine.Next();
        Assert.That(Current(rig), Is.EqualTo(3), "a track the owner put into the queue of a mix");
    }

    [Test]
    public void AnAnswerTakesTheTrackOutOfWhatPlaysNextAndItsUndoBringsItBack()
    {
        var rig = Rig();
        Play(rig);
        var resets = 0;
        rig.Player.Setting = () => resets++;

        rig.Catalogue.Disliked.Add(2);
        rig.Engine.OnTracksAnswered();
        Assert.That(Window(rig)[1], Is.EqualTo(3));
        Assert.That(Passed(rig), Is.EqualTo(new long[] { 2 }));
        Assert.That(resets, Is.Zero, "the track that plays goes on");

        rig.Catalogue.Disliked.Clear();
        rig.Engine.OnTracksAnswered();
        Assert.That((Window(rig)[1], Passed(rig).Length), Is.EqualTo((2L, 0)));
    }

    [Test]
    public void TheTrackThatPlaysGivesWayWhenItsArtistIsExcludedAndAPressPlaysItAgain()
    {
        var rig = Rig();
        Play(rig);
        rig.Catalogue.OfExcluded.UnionWith([1, 3]);
        rig.Engine.OnTracksAnswered();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((2L, true)));
        Assert.That(Window(rig), Does.Not.Contain(3));
        Assert.That(rig.State.Excluded, Is.EquivalentTo(new[] { Entry(rig, 1), Entry(rig, 3) }).And.EquivalentTo(rig.State.PassedOver));

        rig.Engine.JumpTo(Entry(rig, 3));
        rig.Catalogue.OfExcluded.Add(5);
        rig.Engine.OnTracksAnswered();
        Assert.That(Current(rig), Is.EqualTo(3), "a press after the exclusion holds, whoever is excluded next");

        rig.Catalogue.OfExcluded.Clear();
        rig.Engine.OnTracksAnswered();
        Assert.That((rig.State.Excluded.Count, rig.State.PassedOver.Count), Is.EqualTo((0, 0)));
    }

    [Test]
    public void WhatTheOwnerPutOnPlaysToItsEndWhenItsArtistIsExcluded()
    {
        var rig = Rig();
        Play(rig, new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"));
        rig.Catalogue.OfExcluded.Add(1);
        rig.Engine.OnTracksAnswered();
        Assert.That((Current(rig), rig.State.Excluded.Count), Is.EqualTo((1L, 0)));
    }

    [Test]
    public void TheAnswerAboutTheLastTrackEndsTheMusicAndPlayBeginsTheMixAgainWithoutIt()
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Catalogue.Disliked.UnionWith([1, 5]);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));
        Assert.That(rig.State.IsPlaying, Is.False);

        rig.Engine.Play();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((2L, true)));
    }

    [Test]
    public void NothingFollowsWhenOnlyDislikedTracksAreLeft()
    {
        var rig = Rig(4, 5);
        Play(rig, start: 1, whole: false);
        Assert.That(rig.State.CanSkipNext, Is.True);
        rig.Engine.Next();
        Assert.That((Current(rig), rig.State.CanSkipNext), Is.EqualTo((3L, false)));

        rig.Engine.SetRepeat(RepeatMode.All);
        Assert.That(rig.State.CanSkipNext, Is.True, "the mix begins again");
    }

    [Test]
    public void AutoplayPassesOverItAndAnAlbumBeforeItDoesNot()
    {
        var rig = Rig(2, 7);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [1, 2]));
        rig.Engine.SetAutoplay(true);
        var queue = rig.State.Queue;
        rig.Engine.Refill(new QueueRefill(QueuePart.Autoplay, queue.Source, queue.Current!.EntryId,
            [new(7, new QueueOrigin(RecommendationSurfaces.Autoplay, null)), new(8, new QueueOrigin(RecommendationSurfaces.Autoplay, null))], Replace: true));

        Assert.That(Window(rig), Is.EqualTo(new long[] { 1, 2, 8 }));
    }

    [Test]
    public void TheTimerOfTheTrackEndsTheMixWhenOnlyDislikedTracksFollow()
    {
        var rig = Rig(4, 5);
        Play(rig, start: 2, whole: false);
        rig.Engine.SetTimer(SleepChoice.EndOfTrack);
        rig.Engine.OnPauseAtEnd();
        rig.Engine.Play();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((3L, true)), "as after the last track");

        rig = Rig(4);
        Play(rig, start: 2, whole: false);
        rig.Engine.SetTimer(SleepChoice.EndOfTrack);
        rig.Engine.OnPauseAtEnd();
        rig.Engine.Play();
        Assert.That(Current(rig), Is.EqualTo(5));
    }

    [Test]
    public void AListOfNothingButDislikedTracksDoesNotStartAndWhatPlaysGoesOn()
    {
        var rig = Rig([.. Tracks]);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [7, 8]));
        Play(rig);
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((7L, true)));

        Play(rig, start: 3, whole: false);
        Assert.That(Current(rig), Is.EqualTo(4), "its row was pressed");
        rig.Player.PositionMs = 240_000;
        rig.Engine.OnEnded();
        rig.Engine.Play();
        Assert.That(rig.State.IsPlaying, Is.False, "once");
    }

    [Test]
    public void AResumptionByTheSystemDoesNotRepeatTheTrackTheOwnerEndedTheMixWith()
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Catalogue.Disliked.UnionWith([1, 5]);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));

        var window = rig.Engine.PrepareResumption();
        Assert.That(window.Items[window.CurrentIndex].Entry.TrackId, Is.EqualTo(2));

        rig = Rig(3);
        Play(rig, start: 2, whole: false, position: 90_000);
        rig.Engine.Pause();
        window = rig.Engine.PrepareResumption();
        Assert.That(window.Items[window.CurrentIndex].Entry.TrackId, Is.EqualTo(3), "the owner pressed it and it has not ended");
    }

    [Test]
    public void HidingTheTrackThatPlaysDoesNotGiveItsPlaceToADislikedOne()
    {
        var rig = Rig(2);
        Play(rig);
        rig.Engine.OnLibraryChange(new([1], LibraryChangeKind.Hidden));
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((3L, true)));

        rig = Rig(4, 5);
        Play(rig, start: 2, whole: false);
        rig.Engine.OnLibraryChange(new([3], LibraryChangeKind.Hidden));
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((2L, false)), "nothing else follows: the queue has ended");
    }

    [Test]
    public void ADragDoesNotChangeWhoChoseTheTrack()
    {
        var rig = Rig(4, 9);
        Play(rig);
        rig.Engine.Insert([9], next: true);
        rig.Engine.Move(Entry(rig, 9), 3);
        Assert.That(rig.State.Queue.Entries.Single(e => e.TrackId == 9).Part, Is.EqualTo(QueuePart.Source));
        Assert.That(Passed(rig), Is.EqualTo(new long[] { 4 }), "the owner added the other one");

        rig.Engine.Insert([8, 7], next: true);
        rig.Engine.Move(Entry(rig, 4), 1);
        Assert.That(rig.State.Queue.Entries.Single(e => e.TrackId == 4).Part, Is.EqualTo(QueuePart.Manual));
        Assert.That(Passed(rig), Is.EqualTo(new long[] { 4 }), "the app offered it");
    }

    [Test]
    public void TheAnswerStopsARepeatedTrackWhenNothingFollows()
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Engine.SetAutoplay(true);
        rig.Engine.SetRepeat(RepeatMode.One);
        rig.Catalogue.Disliked.Add(5);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));
        Assert.That(rig.State.IsPlaying, Is.False);
    }

    [TestCase(5, true)]
    [TestCase(60, false)]
    public void AfterTheAnswerAboutTheLastTrackTheMusicGoesOnWithWhatComesSoon(int seconds, bool plays)
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Engine.SetAutoplay(true);
        rig.Catalogue.Disliked.Add(5);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));
        Assert.That(rig.State.IsPlaying, Is.False);

        rig.Clock.Advance(TimeSpan.FromSeconds(seconds));
        var queue = rig.State.Queue;
        rig.Engine.Refill(new QueueRefill(QueuePart.Autoplay, queue.Source, queue.Current!.EntryId, [new(8, new QueueOrigin(RecommendationSurfaces.Autoplay, null))], Replace: true));
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((plays ? 8L : 5L, plays)));
    }

    [Test]
    public void ATrackDislikedOutsideTheCollectionStaysSoAfterItsDownload()
    {
        var rig = Rig(-2);
        rig.Engine.PlayContext(new QueueContext(Mix, [1, -2, 3]) { AsWhole = true });
        rig.Catalogue.Disliked.Clear();
        rig.Catalogue.Disliked.Add(9);
        rig.Engine.OnNetworkTrackAdopted(-2, 9);
        Assert.That((Passed(rig), Window(rig)), Is.EqualTo((new long[] { 9 }, new long[] { 1, 3 })));
    }

    [Test]
    public void ADislikedTrackWhoseFileIsGoneIsNotMissed()
    {
        var rig = Rig(2);
        var said = new List<PlaybackMessage>();
        rig.Engine.Message += (_, message) => said.Add(message);
        rig.Catalogue.Missing.Add(2);
        Play(rig);
        rig.Engine.Next();
        Assert.That((Current(rig), said.Count), Is.EqualTo((3L, 0)));
    }

    [Test]
    public void ATrackOutsideTheCollectionIsPassedOverToo()
    {
        var rig = Rig(-2);
        rig.Engine.PlayContext(new QueueContext(Mix, [1, -2, 3]) { AsWhole = true });
        Assert.That(Window(rig), Is.EqualTo(new long[] { 1, 3 }));
        Assert.That(NetworkTrackIds.IsNetwork(rig.State.Queue.Entries[1].TrackId), Is.True);
    }

    [Test]
    public void AMixStartedAsAPlaylistOfTheLibraryPassesOverItToo()
    {
        var rig = Rig(1, 3);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Playlist, "50", "Микс 1"), Tracks, ListId: "playlist:50:7", ListRows: [0, 1, 2, 3, 4]) { AsWhole = true });
        Assert.That((Current(rig), Window(rig)), Is.EqualTo((2L, new long[] { 2, 4, 5 })).Using<(long?, long[])>((a, b) => a.Item1 == b.Item1 && a.Item2.SequenceEqual(b.Item2)));
    }

    [Test]
    public void RepeatOfOneTrackDoesNotHoldATrackTheOwnerDislikes()
    {
        var rig = Rig();
        Play(rig);
        rig.Engine.SetRepeat(RepeatMode.One);
        Assert.That(rig.Player.RepeatOne, Is.True);

        rig.Catalogue.Disliked.Add(1);
        rig.Engine.OnTracksAnswered();
        Assert.That((Current(rig), rig.State.IsPlaying, rig.Player.RepeatOne), Is.EqualTo((1L, true, false)), "it plays to its end");
        rig.Engine.OnEnded();
        Assert.That((Current(rig), rig.Player.RepeatOne), Is.EqualTo((2L, true)), "the next one is repeated");
    }

    [Test]
    public void AnAnswerWhenNothingElseMayPlayEndsTheMusicOnce()
    {
        var rig = Rig(1, 3, 4, 5);
        Play(rig);
        rig.Engine.SetRepeat(RepeatMode.All);
        Assert.That(Current(rig), Is.EqualTo(2));
        var starts = 0;
        rig.Player.Setting = () => starts++;

        rig.Engine.SkipForReaction(Entry(rig, 2));
        Assert.That((Current(rig), rig.State.IsPlaying, starts), Is.EqualTo((2L, false, 0)), "«Не сейчас» does not begin the same track again");
    }

    [Test]
    public void UndoOfAnInsertedTrackDoesNotStartADislikedOne()
    {
        var rig = Rig(2);
        Play(rig);
        PlaybackMessage? said = null;
        rig.Engine.Message += (_, message) => said = message;
        rig.Engine.Insert([9], next: true);
        rig.Engine.Next();
        Assert.That(Current(rig), Is.EqualTo(9));

        rig.Engine.Undo(said!.UndoToken!.Value);
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((3L, true)));
    }

    [Test]
    public void AMixEndedByTheAnswerStaysEndedAfterAStation()
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Catalogue.Disliked.UnionWith([1, 5]);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));

        rig.Engine.StartRadio(new(Core.InternetRadio.RadioSource.RadioBrowser, "1", "Station", "http://s.example/live"));
        rig.Engine.EndRadio();
        Assert.That(rig.State.IsPlaying, Is.False);
        rig.Engine.Play();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((2L, true)), "the disliked track does not begin again");
    }

    [Test]
    public void AnotherLibraryBringsItsOwnFiles()
    {
        var rig = Rig();
        rig.Catalogue.Missing.Add(1);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [1, 2]));
        Assert.That(Current(rig), Is.EqualTo(2));

        rig.Engine.Reset();
        rig.Catalogue.Missing.Clear();
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Другой альбом"), [1, 2]));
        Assert.That(Current(rig), Is.EqualTo(1));
    }

    [Test]
    public void TheOtherCopyOfADownloadedDislikedTrackLeavesTheMixToo()
    {
        var rig = Rig(-9);
        Play(rig);
        rig.Catalogue.Disliked.Clear();
        rig.Catalogue.Disliked.UnionWith([2, 9]);
        rig.Engine.OnNetworkTrackAdopted(-9, 9);
        Assert.That(Window(rig), Is.EqualTo(new long[] { 1, 3, 4, 5 }), "the download is another copy of the second track");
    }

    [Test]
    public void AnAnswerElsewhereDoesNotOpenAnAlbumThatWasStopped()
    {
        var rig = Rig(3);
        Play(rig);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [7, 8]));
        var published = 0;
        rig.Engine.StateChanged += (_, _) => published++;
        var sets = 0;
        rig.Player.Setting = () => sets++;

        rig.Catalogue.Disliked.Add(7);
        rig.Engine.OnTracksAnswered();
        rig.Engine.OnDislikesChanged();
        Assert.That((published, sets), Is.EqualTo((0, 0)), "nothing in an album depends on it");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ATimerThatRunsOutWhileATrackIsAwaitedStartsNothing(bool ticked)
    {
        var rig = Waiting(SleepChoice.Off);
        rig.Engine.SetDebugTimer(TimeSpan.FromSeconds(5));
        rig.Clock.Advance(TimeSpan.FromSeconds(6));
        if (ticked)
            rig.Engine.Tick();
        var plays = 0;
        rig.Player.Setting = () => plays++;
        Bring(rig);
        Assert.That((Current(rig), rig.State.IsPlaying, rig.Engine.NeedsTick), Is.EqualTo((5L, false, false)));
        Assert.That(rig.State.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(new long[] { 8 }), "it is there for the next start");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ATimerOfTheTrackGoesWithTheMusic(bool awaited)
    {
        var rig = awaited ? Waiting(SleepChoice.EndOfTrack) : Rig();
        if (awaited)
        {
            Assert.That(rig.State.Sleep.Choice, Is.EqualTo(SleepChoice.EndOfTrack), "a track may still come");
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            rig.Engine.Tick();
        }
        else
        {
            Play(rig, start: 4, whole: false);
            rig.Engine.SetTimer(SleepChoice.EndOfTrack);
            rig.Catalogue.Disliked.Add(5);
            rig.Engine.OnTracksAnswered();
            rig.Engine.SkipForReaction(Entry(rig, 5));
        }

        Assert.That((rig.State.Sleep.Choice, rig.Engine.NeedsTick), Is.EqualTo((SleepChoice.Off, false)));
    }

    [Test]
    public void ThePreviewThatBeginsDuringTheWaitIsNotStoppedByItsEnd()
    {
        var rig = Waiting(SleepChoice.EndOfTrack);
        rig.Engine.StartPreview(new PreviewItem("ref", "https://s.example/p", new Dictionary<string, string>(), "Проба", "Артист", 30_000));
        Assert.That(rig.Engine.State.IsPlaying, Is.True);
        rig.Clock.Advance(TimeSpan.FromSeconds(16));
        rig.Engine.Tick();
        Assert.That(rig.Engine.State.IsPlaying, Is.True);
    }

    [Test]
    public void AfterAResetNoTrackIsAwaited()
    {
        var rig = Waiting(SleepChoice.Off);
        rig.Engine.Reset();
        Assert.That(rig.Engine.NeedsTick, Is.False);
    }

    [Test]
    public void AShuffledAlbumWithRecommendationsPlaysItsOwnTracksAsTheyAre()
    {
        var rig = Rig(2, 8);
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [1, 2, 8, 3], ListId: "list", ListRows: [-1, -1, 0, -1], Order: QueueOrder.App, Inserts: [2]));
        Assert.That(Passed(rig), Is.EqualTo(new long[] { 8 }), "only what the app added");
    }

    [Test]
    public void UndoOfAnotherQueueDoesNotBringBackTheTrackTheMixEndedWith()
    {
        var rig = Ended();
        PlaybackMessage? said = null;
        rig.Engine.Message += (_, message) => said = message;
        rig.Engine.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Album, "1", "Альбом"), [7, 8]), replace: true);
        rig.Engine.Undo((said?.UndoToken ?? rig.State.UndoToken)!.Value);
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((5L, false)));

        rig.Engine.Play();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((1L, true)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PreviousAfterTheEndDoesNotBringBackTheTrackTheMixEndedWith(bool replaced)
    {
        var rig = Ended(10_000);
        if (replaced)
        {
            rig.Catalogue.FileVersions[5] = ("105", 0);
            rig.Engine.OnLibraryChange(new([5], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        }

        rig.Engine.Previous();
        rig.Engine.Play();
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((1L, true)));
    }

    [Test]
    public void HidingTheLastTrackDuringAStationEndsTheMixToo()
    {
        var rig = Rig(2, 3, 4, 5);
        Play(rig);
        rig.Engine.StartRadio(new(Core.InternetRadio.RadioSource.RadioBrowser, "1", "Station", "http://s.example/live"));
        rig.Engine.OnLibraryChange(new([1], LibraryChangeKind.Hidden));
        rig.Engine.EndRadio();
        rig.Engine.Play();
        Assert.That(rig.State.IsPlaying, Is.False, "nothing but disliked tracks is left");
    }

    // The mix has ended with the answer about its last track, played up to this position.
    private static CoordinatorPlayback Ended(long position = 0)
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Player.PositionMs = position;
        rig.Catalogue.Disliked.Add(5);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));
        Assert.That((Current(rig), rig.State.IsPlaying), Is.EqualTo((5L, false)));
        return rig;
    }

    // The same with «Автопродолжение» on: a track may come soon.
    private static CoordinatorPlayback Waiting(SleepChoice timer)
    {
        var rig = Rig();
        Play(rig, start: 4, whole: false);
        rig.Engine.SetAutoplay(true);
        rig.Engine.SetTimer(timer);
        rig.Catalogue.Disliked.Add(5);
        rig.Engine.OnTracksAnswered();
        rig.Engine.SkipForReaction(Entry(rig, 5));
        Assert.That((rig.State.IsPlaying, rig.Engine.NeedsTick), Is.EqualTo((false, true)));
        return rig;
    }

    private static void Bring(CoordinatorPlayback rig)
    {
        var queue = rig.State.Queue;
        rig.Engine.Refill(new QueueRefill(QueuePart.Autoplay, queue.Source, queue.Current!.EntryId, [new(8, new QueueOrigin(RecommendationSurfaces.Autoplay, null))], Replace: true));
    }
}
