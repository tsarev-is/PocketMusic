using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// Tracks outside the collection in the queue: the music never stops because of them.
/// </summary>
public sealed class NetworkPlaybackTests
{
    [Test]
    public void TheAddressOfATrackIsWantedOnlyWhenItIsTheNextOne()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3, -4);

        Assert.That(rig.Network.Followed[^1], Is.EqualTo(((string?)null, (string?)Net(2))));
        rig.Finish();
        Assert.That(rig.Network.Followed[^1], Is.EqualTo(((string?)Net(2), (string?)null)), "the next one is a file, the network track after it waits");
        rig.Finish();
        Assert.That(rig.Network.Followed[^1], Is.EqualTo(((string?)null, (string?)Net(4))));
        rig.Playback.Engine.Pause();
        Assert.That(rig.Network.Followed[^1].Next, Is.Null, "nothing is asked for while the music stands");
    }

    [Test]
    public void TheBeginningOfTheNextTrackComesThirtySecondsBeforeTheEnd()
    {
        var rig = new Rig();
        rig.Start(1, -2);
        rig.At(100_000);
        Assert.That(rig.Network.Prefetched, Is.Empty);

        rig.At(211_000);

        Assert.That(rig.Network.Prefetched, Is.EqualTo(new[] { Net(2) }));
        Assert.That(rig.Playback.Player.Items[1].Track.Path, Is.EqualTo("pmnet://track/YouTubeMusic%3A2"), "the player gets the ID and no address");
    }

    [Test]
    public void WithoutANetworkTheTracksOfTheCollectionPlayInTheirOrder()
    {
        var rig = new Rig();
        rig.Access.Set(NetworkTrackRefusal.NoNetwork);

        rig.Start(-1, 2, -3, -4, 5);

        Assert.That((rig.Current, rig.Playing), Is.EqualTo((2L, true)));
        rig.Finish();
        Assert.That((rig.Current, rig.Playing), Is.EqualTo((5L, true)));
        Assert.That(rig.Notices, Is.EqualTo(1));
        Assert.That(rig.Playback.State.Unavailable.Values, Is.All.EqualTo(PlaybackIssue.NetworkUnavailable));
        Assert.That(rig.Playback.State.QueueFilesMissing, Is.False);
    }

    [Test]
    public void AnEditionOfNothingElseEndsQuietlyAndPlaysAgainWithTheNetwork()
    {
        var rig = new Rig();
        rig.Access.Set(NetworkTrackRefusal.NoNetwork);
        rig.Start(-1, -2);

        Assert.That((rig.Playing, rig.Playback.State.QueueFilesMissing), Is.EqualTo((false, false)), "no file is missing, there is nothing to look for");

        rig.Access.Set(NetworkTrackRefusal.None);
        rig.Playback.Engine.Play();
        Assert.That((rig.Current, rig.Playing), Is.EqualTo((-1L, true)));
    }

    [Test]
    public void ALostNetworkLetsTheCurrentTrackEndAndPassesOverTheNextOne()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3, -4, 5);

        rig.Access.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That((rig.Current, rig.Playing), Is.EqualTo((1L, true)));
        Assert.That(rig.Playback.Player.Items.Select(i => i.Entry.TrackId), Is.EqualTo(new long[] { 1, 3, 5 }));
        rig.Finish();
        rig.Access.Set(NetworkTrackRefusal.None);
        rig.Access.Set(NetworkTrackRefusal.NoNetwork);
        rig.Finish();

        Assert.That((rig.Current, rig.Playing), Is.EqualTo((5L, true)));
        Assert.That(rig.Notices, Is.EqualTo(1), "once while the music goes on");
    }

    [Test]
    public void ARadioWithoutANetworkDoesNotGoBackToATrackTheOwnerDislikes()
    {
        var rig = Disliked();
        rig.Playback.Engine.Play();
        Assert.That((rig.Current, rig.Playing), Is.Not.EqualTo((1L, true)));

        rig = Disliked();
        rig.Playback.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Playback.Engine.Tick();
        var queue = rig.Playback.State.Queue;
        rig.Playback.Engine.Refill(new QueueRefill(QueuePart.Source, queue.Source, queue.Current!.EntryId, [new(4, new QueueOrigin(RecommendationSurfaces.MyRadio, null))], Replace: true));
        Assert.That(rig.Playing, Is.False, "a track that comes much later starts nothing by itself");

        // «Следующий» while the app still waits for a track does not end the wait.
        rig = Disliked();
        rig.Playback.Engine.Next();
        queue = rig.Playback.State.Queue;
        rig.Playback.Engine.Refill(new QueueRefill(QueuePart.Source, queue.Source, queue.Current!.EntryId, [new(4, new QueueOrigin(RecommendationSurfaces.MyRadio, null))], Replace: true));
        Assert.That((rig.Current, rig.Playing), Is.EqualTo((4L, true)));

        rig = Disliked();
        rig.Playback.Engine.Next();
        Assert.That(rig.Playback.Engine.NeedsTick, Is.True);
        rig.Playback.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Playback.Engine.Tick();
        Assert.That(rig.Playback.Engine.NeedsTick, Is.False, "nor does it make the wait longer");

        static Rig Disliked()
        {
            var rig = new Rig();
            rig.Playback.Engine.PlayContext(new QueueContext(RadioSeed.MyRadio.ToSource("Моё радио"), [1, -2, -3], Order: QueueOrder.App));
            rig.Access.Set(NetworkTrackRefusal.NoNetwork);
            rig.Playback.Catalogue.Disliked.Add(1);
            rig.Playback.Engine.OnTracksAnswered();
            rig.Playback.Engine.SkipForReaction(rig.Playback.State.Queue.Current!.EntryId);
            Assert.That(rig.Playing, Is.False);
            return rig;
        }
    }

    [Test]
    public void SwitchingTheTracksOffSaysNothing()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);
        rig.Access.Set(NetworkTrackRefusal.Off);
        rig.Finish();

        Assert.That((rig.Current, rig.Notices), Is.EqualTo((3L, 0)));
    }

    [Test]
    public void AStreamThatBreaksIsPassedOverAndTheMusicGoesOn()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);
        rig.Finish();
        var entry = rig.Playback.State.Queue.Current!.EntryId;

        rig.Playback.Engine.OnPlayerError(PlaybackIssue.DecodeFailed, entry, true);

        Assert.That((rig.Current, rig.Playing), Is.EqualTo((3L, true)));
        Assert.That(rig.Network.Broken, Is.EqualTo(new[] { Net(2) }));
        Assert.That(rig.Playback.State.Unavailable[entry], Is.EqualTo(PlaybackIssue.NetworkUnavailable));
        Assert.That(rig.Messages, Is.Empty, "the source is to blame, not the network: no message");
    }

    [Test]
    public void AStreamThatIsSilentForTenSecondsIsPassedOver()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);
        rig.Finish();
        rig.Playback.Player.IsPlaying = false;
        rig.Playback.Engine.Tick();
        rig.Playback.Clock.Advance(TimeSpan.FromSeconds(9));
        rig.Playback.Engine.Tick();
        Assert.That(rig.Current, Is.EqualTo(-2));

        // Bytes come again: the patience begins anew.
        rig.Playback.Player.IsPlaying = true;
        rig.Playback.Engine.Tick();
        rig.Playback.Player.IsPlaying = false;
        rig.Playback.Engine.Tick();
        rig.Playback.Clock.Advance(TimeSpan.FromSeconds(9));
        rig.Playback.Engine.Tick();
        Assert.That(rig.Current, Is.EqualTo(-2));

        rig.Playback.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Playback.Engine.Tick();
        Assert.That((rig.Current, rig.Playing), Is.EqualTo((3L, true)));
    }

    [Test]
    public void APressedTrackWaitsThirtySecondsForItsFirstSound()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;
        rig.Start(-2, 1);
        rig.Playback.Engine.Tick();

        // Its address may have to be found first: yt-dlp takes ten to twenty seconds on a phone.
        rig.Playback.Clock.Advance(TimeSpan.FromSeconds(29));
        rig.Playback.Engine.Tick();
        Assert.That((rig.Current, rig.Playback.State.IsLoading), Is.EqualTo((-2L, true)), "it shows that it loads all the while");

        rig.Playback.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Playback.Engine.Tick();
        Assert.That(rig.Current, Is.EqualTo(1));
        Assert.That(rig.Network.Broken, Is.EqualTo(new[] { Net(2) }));
    }

    [Test]
    public void ARefusedTrackIsPassedOverInTheQueueAndComesBackWithTheUndo()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);

        rig.Playback.Catalogue.Refused.Add(-2);
        rig.Playback.Engine.OnTracksAnswered();
        Assert.That(rig.Playback.Player.Items.Select(i => i.Entry.TrackId), Is.EqualTo(new long[] { 1, 3 }));

        rig.Playback.Catalogue.Refused.Clear();
        rig.Playback.Engine.OnTracksAnswered();
        Assert.That(rig.Playback.Player.Items.Select(i => i.Entry.TrackId), Is.EqualTo(new long[] { 1, -2, 3 }));
    }

    [Test]
    public void ATrackWithoutAStreamLeavesTheWindowBeforeItsTurn()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);

        rig.Network.Lose(Net(2));

        Assert.That(rig.Playback.Player.Items.Select(i => i.Entry.TrackId), Is.EqualTo(new long[] { 1, 3 }));
        Assert.That(rig.Playback.State.Queue.Entries, Has.Length.EqualTo(3), "its row stays with its mark");
    }

    [Test]
    public void ADownloadedTrackKeepsItsPlaceInTheQueueAndGoesOnPlaying()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);
        rig.Finish();
        rig.At(60_000);
        var entries = rig.Playback.State.Queue.Entries.Select(e => e.EntryId).ToArray();

        rig.Playback.Engine.OnNetworkTrackAdopted(-2, 9);

        Assert.That((rig.Current, rig.Playing, rig.Playback.PositionMs), Is.EqualTo((9L, true, 60_000L)));
        Assert.That(rig.Playback.State.Queue.Entries.Select(e => e.EntryId), Is.EqualTo(entries));
        rig.Finish();
        Assert.That(rig.Current, Is.EqualTo(3));
    }

    [Test]
    public async Task ASavedQueueKeepsOnlyTheTracksOfTheCollection()
    {
        var rig = new Rig();
        rig.Start(1, -2, 3);

        await rig.Playback.Engine.SaveQueueAsPlaylist("Очередь");

        Assert.That(rig.Playback.Playlists.Saved.Single().Tracks, Is.EqualTo(new long[] { 1, 3 }));
    }

    [Test]
    public void FromThePressOnATrackFromTheNetworkThePlayerLoadsUntilItsFirstSound()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;

        rig.Start(-2, 1);

        Assert.That(rig.Playback.State.IsLoading, Is.True, "«Загружается» from the press");
        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2) }));
        rig.Playback.Player.IsPlaying = true;
        rig.Playback.Engine.ObservePlayer(false);
        Assert.That(rig.Playback.State.IsLoading, Is.False);
        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2), "sound:" + Net(2) }));

        // A pause and a play of the same track load again, but it is no new start.
        rig.Playback.Engine.Pause();
        Assert.That(rig.Playback.State.IsLoading, Is.False, "a pause does not load");
        rig.Playback.Engine.Play();
        Assert.That(rig.Playback.State.IsLoading, Is.True);
        rig.Playback.Player.IsPlaying = true;
        rig.Playback.Engine.ObservePlayer(false);
        Assert.That(rig.Network.Starts, Has.Count.EqualTo(2));
    }

    [Test]
    public void AFileOfTheCollectionIsNeverLoadingNorMeasured()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;

        rig.Start(1, -2);

        Assert.That(rig.Playback.State.IsLoading, Is.False);
        Assert.That(rig.Network.Starts, Is.Empty);
    }

    [Test]
    public void ATrackFromTheNetworkThatFollowsByItselfIsNoPress()
    {
        var rig = new Rig();
        rig.Start(1, -2);

        rig.Finish();
        rig.Playback.Engine.ObservePlayer(false);

        Assert.That(rig.Network.Starts, Has.None.StartsWith("press:"));
    }

    [Test]
    public void TheStartIsMeasuredFromTheCommandEvenWhenThePlayerTakesItsTimeToBeSet()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;
        rig.Playback.Player.Setting = () => rig.Playback.Clock.Advance(TimeSpan.FromMilliseconds(300));

        rig.Start(-2, 1);

        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2) }));
        Assert.That(rig.Network.Waited.Single(), Is.EqualTo(TimeSpan.FromMilliseconds(300)));
    }

    [Test]
    public void ATrackReadyAtOnceIsMeasuredToo()
    {
        var rig = new Rig();

        rig.Start(-2, 1);

        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2), "sound:" + Net(2) }));
    }

    [Test]
    public void APauseBeforeTheSoundEndsTheStartAndThePlayAfterItIsAStartOfItsOwn()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;
        rig.Start(-2, 1);

        rig.Playback.Engine.Pause();
        rig.Playback.Engine.Play();

        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2), "left:" + Net(2), "press:" + Net(2) }));
    }

    [Test]
    public void AFileThatTakesThePlaceOfAWaitingStreamEndsItsStart()
    {
        var rig = new Rig();
        rig.Playback.Player.SoundsLater = true;
        rig.Start(-2, 1);

        rig.Playback.Engine.Next();

        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2), "left:" + Net(2) }));
    }

    [Test]
    public void APlayerThatHearsItsAudioOutputEndsTheStartThereAndNotWhenItPlays()
    {
        var rig = new Rig();
        rig.Playback.Engine.HearsAudioOutput = true;
        rig.Playback.Player.SoundsLater = true;
        rig.Start(-2, 1);

        rig.Playback.Player.IsPlaying = true;
        rig.Playback.Engine.ObservePlayer(false);
        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2) }), "Media3 plays, the output does not advance yet");
        rig.Playback.Engine.OnAudioPlayout();

        Assert.That(rig.Network.Starts, Is.EqualTo(new[] { "press:" + Net(2), "sound:" + Net(2) }));
    }

    [Test]
    public async Task ANetworkTrackIsTakenAsALoudMasterUntilItIsMeasured()
    {
        var rig = new Rig();
        rig.Start(1, -2, -3);
        var second = rig.Playback.State.Queue.Entries.Single(entry => entry.TrackId == -2).EntryId;
        var third = rig.Playback.State.Queue.Entries.Single(entry => entry.TrackId == -3).EntryId;

        Assert.That(rig.Playback.Player.Gains[second],
            Is.EqualTo(new LoudnessInfo(LoudnessBasis.Estimated, LoudnessPlanner.TargetLufs - LoudnessPlanner.UnmeasuredLufs)));
        Assert.That(rig.Playback.Player.Gains[second].GainDb, Is.EqualTo(-5), "a master at -9 LUFS comes down to -14");

        rig.Playback.Catalogue.Gains[-2] = new(-9.2, .9, null, null);
        rig.Playback.Catalogue.Gains[-3] = new(-2, .9, null, null);
        await rig.Playback.Engine.OnMeasurementsChangedAsync([-2, -3]);

        Assert.That(rig.Playback.Player.Gains[second], Is.EqualTo(new LoudnessInfo(LoudnessBasis.Track, -9.2 + LoudnessPlanner.TargetShiftDb, .9)));
        Assert.That(rig.Playback.Player.Gains[third].GainDb, Is.EqualTo(2).Within(1e-9), "a quiet master is raised to -14");
        Assert.That(rig.Playback.Player.Gains[third].RequiresLimiter, Is.True);
    }

    private static string Net(long number) => CoordinatorPlayback.FakeCatalogue.NetworkId(-number);

    private sealed class Rig
    {
        internal Rig()
        {
            Network = new FakeNetworkPlayback(Access);
            Playback.Engine.Network = Network;
            Network.Changed += Playback.Engine.OnNetworkTracksChanged;
            Network.Unavailable += Playback.Engine.OnNetworkTrackUnavailable;
            Playback.Message += (_, message) => Messages.Add(message.Kind);
        }

        internal CoordinatorPlayback Playback { get; } = new();

        internal FakeNetworkAccess Access { get; } = new();

        internal FakeNetworkPlayback Network { get; }

        internal List<PlaybackMessageKind> Messages { get; } = [];

        internal int Notices => Messages.Count(m => m == PlaybackMessageKind.NetworkTracksOffline);

        internal long Current => Playback.State.Queue.Current!.TrackId;

        internal bool Playing => Playback.Player.IsPlaying;

        internal void Start(params long[] tracks) => Playback.Engine.PlayContext(new QueueContext(new QueueSource("mix", "1", "Микс 1"), tracks));

        internal void At(long positionMs)
        {
            Playback.Player.PositionMs = positionMs;
            Playback.Engine.Tick();
        }

        /// <summary>
        /// The current track plays to its end and the player begins the next one by itself.
        /// </summary>
        internal void Finish()
        {
            Playback.Player.Seek(Playback.Player.CurrentIndex + 1, 0);
            Playback.Engine.OnMediaTransition();
        }
    }
}
