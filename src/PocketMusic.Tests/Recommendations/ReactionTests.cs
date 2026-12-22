using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.DesignSystem;
using PocketMusic.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// «Меньше такого», «Больше такого», «Не сейчас», «Никогда» and the session that is not counted.
/// </summary>
public sealed class ReactionTests
{
    [TestCase(TasteReaction.MoreLike, TasteReaction.LessLike)]
    [TestCase(TasteReaction.LessLike, TasteReaction.MoreLike)]
    public async Task UndoSwitchingThumbsRestoresEveryPreviousSignal(TasteReaction first, TasteReaction second)
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Track", "Band", ["Rock"]);
        await rig.Reactions.ReactAsync(track, first, "menu");
        var previous = await rig.Reactions.ReactAsync(track, first, "why");
        rig.Library.Time.Advance(TimeSpan.FromDays(2));
        async Task<(double, double, double)> Taste() => (await rig.OfAsync(track), await rig.OfArtistAsync("Band"), await rig.OfStyleAsync("Rock"));
        var before = await Taste();

        var replacement = await rig.Reactions.ToggleAsync(track, second, "radio");
        await rig.Reactions.UndoAsync(replacement!);

        Assert.That(await rig.Reactions.GivenAsync(track), Is.EqualTo(previous));
        Assert.That(await Taste(), Is.EqualTo(before));
    }

    [Test]
    public async Task DelayedUndoCannotBringBackASupersededThumb()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Track", "Band", ["Rock"]);
        await rig.Reactions.ToggleAsync(track, TasteReaction.MoreLike, "radio");
        var replacement = await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "radio");
        var latest = await rig.Reactions.ToggleAsync(track, TasteReaction.MoreLike, "radio");
        await rig.Reactions.UndoAsync(replacement!);
        Assert.That((await rig.Reactions.GivenAsync(track))?.ActionId, Is.EqualTo(latest!.ActionId));
        await rig.Reactions.ToggleAsync(track, TasteReaction.MoreLike, "radio");
        await rig.Reactions.UndoAsync(replacement!);
        Assert.That(await rig.Reactions.GivenAsync(track), Is.Null);
    }

    [Test]
    public async Task ADislikeHoldsUntilAHeartTheOtherThumbOrAResetAndTheThumbShowsTheSame()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Track", "Band");
        var copy = await rig.TrackAsync("Track", "Band");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET recording_id = (SELECT recording_id FROM track WHERE id = @track) WHERE id = @copy", ("@track", track), ("@copy", copy)));
        async Task<(long[] Tracks, bool Thumb)> StateAsync() =>
            ([.. rig.Library.Read(Dislikes.Tracks).Keys.Order()], (await rig.Reactions.GivenAsync(track))?.Reaction == TasteReaction.LessLike);
        async Task HoldsAsync(bool holds, string why)
        {
            var (tracks, thumb) = await StateAsync();
            Assert.That(tracks, Is.EqualTo(holds ? new[] { track, copy } : []), why);
            Assert.That(thumb, Is.EqualTo(holds), why + ": the thumb");
            rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        }

        await HoldsAsync(false, "nothing was said");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        await HoldsAsync(true, "every copy of the recording");

        await rig.LikeAsync(track);
        await HoldsAsync(false, "a heart after it");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        await HoldsAsync(true, "a new answer after the heart, not the old one taken back");

        await rig.Reactions.ToggleAsync(track, TasteReaction.MoreLike, "mix");
        await HoldsAsync(false, "the other thumb");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Affinities.ResetAsync();
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await HoldsAsync(false, "the reset");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        await HoldsAsync(true, "an answer after the reset");
    }

    [Test]
    public async Task TheCopiesOfARecordingShareOneAnswer()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Track", "Band");
        var copy = await rig.TrackAsync("Track", "Band", recording: rig.Recording(track));
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        Assert.That((await rig.Reactions.GivenAsync(copy))?.Reaction, Is.EqualTo(TasteReaction.LessLike));

        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Reactions.ReactAsync(copy, TasteReaction.MoreLike, "mix");
        Assert.That(rig.Library.Read(Dislikes.Tracks), Is.Empty, "the other answer about a copy takes it back");

        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Reactions.ToggleAsync(copy, TasteReaction.LessLike, "mix");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        Assert.That(rig.Library.Read(Dislikes.Tracks), Is.Empty, "the same answer about the other copy too");
    }

    [Test]
    public async Task TheAnswerStaysWithTheRecordingWhenTheCopyItWasGivenToBecomesAnother()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Track", "Band");
        var copy = await rig.TrackAsync("Track", "Band", recording: rig.Recording(track));
        var other = await rig.TrackAsync("Other", "Band");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET recording_id = @new WHERE id = @track", ("@new", rig.Recording(other)), ("@track", track)));

        Assert.That(rig.Library.Read(Dislikes.Tracks).Keys, Is.EqualTo(new[] { copy }));
        Assert.That((await rig.Reactions.GivenAsync(copy))?.Reaction, Is.EqualTo(TasteReaction.LessLike), "the thumb shows what holds");
        Assert.That(await rig.Reactions.GivenAsync(track), Is.Null);

        await rig.Reactions.ToggleAsync(copy, TasteReaction.LessLike, "mix");
        Assert.That(rig.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero, "and takes it back as a whole");
    }

    [Test]
    public async Task ADislikeOfANetworkTrackThatWasTakenBackNoLongerKeepsItOutOfTheStock()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.NetworkTrackAsync("Track", "Band");
        long Refused() => rig.Library.Count($"SELECT count(*) FROM network_track n WHERE {Core.NetworkTracks.NetworkTrackTable.Disliked}");
        await rig.Reactions.ToggleAsync(track, TasteReaction.LessLike, "mix");
        Assert.That(Refused(), Is.EqualTo(1));

        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Affinities.ResetAsync();
        Assert.That(Refused(), Is.Zero);
    }

    [Test]
    public async Task AHeartAndTheResetTellThatTheAnswersChanged()
    {
        await using var rig = await TasteRig.CreateAsync();
        var hearts = new MemoryFavorites();
        var reactions = new TasteReactions(rig.Library.Writer, rig.Library.Time, hearts);
        var (answers, changed) = (0, 0);
        reactions.AnswersChanged += () => answers++;
        reactions.Changed += () => changed++;

        await hearts.AddAsync(1, "mix");
        Assert.That((answers, changed), Is.EqualTo((1, 0)));
        await new TasteReset(rig.Affinities, rig.Graph, reactions: reactions).ResetAsync();
        Assert.That((answers, changed), Is.EqualTo((2, 1)));

        // What follows from the reset fails, and the answers are forgotten all the same.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TRIGGER broken BEFORE DELETE ON graph_stale BEGIN SELECT raise(ABORT, 'broken'); END"));
        Assert.That(async () => await new TasteReset(rig.Affinities, rig.Graph, reactions: reactions).ResetAsync(), Throws.Exception);
        Assert.That((answers, changed), Is.EqualTo((3, 2)));
    }

    [Test]
    public async Task LessLikeThisLowersTheTrackMostAndUndoBringsEverythingBack()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа", ["Rock"]);
        await rig.TrackAsync("Другая", "Вторая", ["Rock"]);
        await rig.ListenAsync(track, ago: TimeSpan.FromDays(2));
        var before = (await rig.OfAsync(track), await rig.OfArtistAsync("Группа"), await rig.OfStyleAsync("Rock"));
        var changed = 0;
        rig.Reactions.Changed += () => changed++;

        var receipt = await rig.Reactions.ReactAsync(track, TasteReaction.LessLike, "menu");
        var after = (await rig.OfAsync(track), await rig.OfArtistAsync("Группа"), await rig.OfStyleAsync("Rock"));

        Assert.Multiple(() =>
        {
            Assert.That(after.Item1, Is.LessThan(before.Item1));
            Assert.That(after.Item2, Is.LessThan(before.Item2));
            Assert.That(after.Item3, Is.LessThan(before.Item3));
            Assert.That(before.Item1 - after.Item1, Is.GreaterThan(before.Item2 - after.Item2), "the track loses more than its artist");
        });

        await rig.Reactions.UndoAsync(receipt!);
        Assert.That(await rig.OfAsync(track), Is.EqualTo(before.Item1).Within(1e-9));
        Assert.That(await rig.OfArtistAsync("Группа"), Is.EqualTo(before.Item2).Within(1e-9));
        Assert.That(await rig.OfStyleAsync("Rock"), Is.EqualTo(before.Item3).Within(1e-9));
        Assert.That(changed, Is.EqualTo(2));
    }

    [Test]
    public async Task MoreLikeThisRaisesTheArtistAndTheStyle()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа", ["Rock"]);
        var other = await rig.TrackAsync("Другая", "Вторая", ["Rock"]);
        var plain = await rig.TrackAsync("Обычная", "Третья", ["Pop"]);

        await rig.Reactions.ReactAsync(track, TasteReaction.MoreLike, "why");

        Assert.That(await rig.OfArtistAsync("Группа"), Is.GreaterThan(0.5));
        Assert.That(await rig.OfStyleAsync("Rock"), Is.GreaterThan(0.5));
        var tracks = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId, t => t.Score);
        Assert.That(tracks[track], Is.GreaterThan(tracks[plain]));
        Assert.That(tracks[other], Is.GreaterThan(tracks[plain]));
    }

    [Test]
    public async Task NotNowHidesTheTrackForADayAndKeepsItsAffinity()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        await rig.TrackAsync("Другая", "Вторая");
        var before = await rig.OfAsync(track);

        await rig.Reactions.ReactAsync(track, TasteReaction.NotNow, "why");

        Assert.That(await rig.OfAsync(track), Is.EqualTo(before));
        Assert.That(await rig.RadioAsync(), Has.No.Member(track));
        rig.Library.Time.Advance(TimeSpan.FromHours(23.9));
        Assert.That(await rig.RadioAsync(), Has.No.Member(track));
        rig.Library.Time.Advance(TimeSpan.FromHours(0.2));
        Assert.That(await rig.RadioAsync(), Has.Member(track));
        Assert.That(await rig.OfAsync(track), Is.EqualTo(before));
    }

    [Test]
    public async Task NeverCanBeUndoneOrTakenBackFromTheList()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа", ["Синти-поп"]);
        await rig.ListenAsync(track, ago: TimeSpan.FromDays(1));
        var before = await rig.OfAsync(track);
        var targets = (await rig.Reactions.TargetsAsync(track))!;
        Assert.That(await rig.Reactions.NeverListAsync(), Is.Empty);

        var undone = await rig.Reactions.NeverAsync(targets.Artists.Single(), "menu", track);
        Assert.That(await rig.RadioAsync(), Is.Empty);
        await rig.Reactions.UndoAsync(undone);
        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { track }));

        await rig.Reactions.NeverAsync(targets.Track, "menu", track);
        rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Reactions.NeverAsync(targets.Styles.Single(), "menu", track);
        var again = await rig.Reactions.NeverAsync(targets.Styles.Single(), "menu", track);
        Assert.That(again.Never, Is.Null, "it was excluded before: undo of the second tap keeps the first");

        var list = await rig.Reactions.NeverListAsync();
        Assert.That(list.Select(t => (t.Type, t.Name, t.Artist)), Is.EqualTo(new[]
        {
            (FeedbackTargetType.Style, "Синти-поп", null), (FeedbackTargetType.Recording, "Песня", "Группа"),
        }));
        foreach (var target in list)
        {
            await rig.Reactions.AllowAsync(target);
        }

        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { track }));
        Assert.That(await rig.OfAsync(track), Is.EqualTo(before).Within(1e-4), "the affinity is the one it had");
    }

    [Test]
    public async Task ReactionsFollowTheTrackToAnotherRecordingAndLeaveWithADeletedOne()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var target = await rig.TrackAsync("Песня (опознана)", "Группа");
        await rig.Reactions.ReactAsync(track, TasteReaction.LessLike, "menu");
        var (old, identified) = (rig.Recording(track), rig.Recording(target));

        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE track SET recording_id = @new WHERE id = @track", ("@new", identified), ("@track", track));
            LibraryIndexer.Cleanup(c, null);
        });

        Assert.That(rig.Library.Count($"SELECT count(*) FROM recording WHERE id = {old}"), Is.Zero);
        Assert.That(rig.Library.Count($"SELECT count(*) FROM taste_signal WHERE target_type = 'recording' AND target_id = {identified}"), Is.EqualTo(1));
        Assert.That(await rig.OfAsync(track), Is.LessThan(0.5));

        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM track_file; DELETE FROM file; DELETE FROM track_genre; DELETE FROM track");
            LibraryIndexer.Cleanup(c, null);
        });
        Assert.That(rig.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero, "a new recording with the same number starts anew");
    }

    [Test]
    public async Task NeverOutlivesTheFilesOfAnArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.TrackAsync("Песня", "Группа");
        var artist = await rig.ArtistAsync("Группа");
        await rig.Reactions.NeverAsync(new NeverTarget(FeedbackTargetType.Artist, artist, "Группа"), "menu");

        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM track_file; DELETE FROM file; DELETE FROM track_genre; DELETE FROM track");
            LibraryIndexer.Cleanup(c, null);
        });

        Assert.That((await rig.Reactions.NeverListAsync()).Select(t => t.Name), Is.EqualTo(new[] { "Группа" }));
        await rig.TrackAsync("Вернулась", "Группа");
        Assert.That(await rig.RadioAsync(), Is.Empty);
    }

    [Test]
    public async Task AnArtistOfAPageOfTheNetworkIsExcludedAndReturned()
    {
        await using var rig = await TasteRig.CreateAsync();
        Assert.That(await rig.Reactions.ArtistNeverAsync("Kellerkommando", null, null), Is.Null);

        var receipt = await rig.Reactions.NeverArtistAsync("Kellerkommando", null, null, "artist_page");

        var never = await rig.Reactions.ArtistNeverAsync("kellerkommando", null, null);
        Assert.Multiple(() =>
        {
            Assert.That(never, Is.Not.Null);
            Assert.That(never!.Id, Is.Negative, "an artist outside the collection");
            Assert.That(rig.Library.Count("SELECT count(*) FROM network_artist WHERE never_at IS NOT NULL"), Is.EqualTo(1));
        });
        Assert.That((await rig.Reactions.NeverListAsync()).Select(t => t.Name), Is.EqualTo(new[] { "Kellerkommando" }));

        await rig.Reactions.UndoAsync(receipt);
        Assert.That(await rig.Reactions.ArtistNeverAsync("Kellerkommando", null, null), Is.Null);

        await rig.Reactions.NeverArtistAsync("Kellerkommando", null, null, "artist_page");
        await rig.Reactions.AllowAsync((await rig.Reactions.ArtistNeverAsync("Kellerkommando", null, null))!);
        Assert.That(rig.Library.Count("SELECT count(*) FROM network_artist WHERE never_at IS NOT NULL"), Is.Zero);
    }

    [Test]
    public async Task AnArtistOfAPageOfTheNetworkWhoIsInTheLibraryIsExcludedThere()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.TrackAsync("Песня", "Группа");
        var artist = await rig.ArtistAsync("Группа");

        await rig.Reactions.NeverArtistAsync("Группа", null, artist, "artist_page");

        Assert.That((await rig.Reactions.ArtistNeverAsync("Группа", null, artist))?.Id, Is.EqualTo(artist));
        Assert.That(await rig.RadioAsync(), Is.Empty);
    }

    [Test]
    public async Task AnArtistOfThePageOfTheNetworkWhomTheLibraryHasIsExcludedAsTheArtistOfTheLibrary()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.TrackAsync("Песня", "Группа");
        var artist = await rig.ArtistAsync("Группа");

        // The page of the network does not know the artist of the library: the name finds it.
        await rig.Reactions.NeverArtistAsync("Группа", null, null, "artist_page");

        Assert.That((await rig.Reactions.ArtistNeverAsync("группа", null, null))?.Id, Is.EqualTo(artist));
        Assert.That(await rig.RadioAsync(), Is.Empty);
    }

    [Test]
    public async Task AGoneTrackTakesNoReaction()
    {
        await using var rig = await TasteRig.CreateAsync();
        Assert.That(await rig.Reactions.ReactAsync(404, TasteReaction.LessLike, "menu"), Is.Null);
    }

    [Test]
    public async Task ASessionThatIsNotCountedChangesNoAffinityAndNoEdge()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (first, second) = (await rig.TrackAsync("Колыбельная", "А"), await rig.TrackAsync("Сказка", "Б"));
        var before = await rig.OfAsync(first);

        for (var i = 0; i < 3; i++)
        {
            await rig.ListenAsync(first, session: "kids", excluded: true);
            await rig.ListenAsync(second, session: "kids", excluded: true);
        }

        await rig.Graph.RebuildLocalAsync();
        Assert.That(await rig.OfAsync(first), Is.EqualTo(before));
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge"), Is.Zero);
        Assert.That(rig.Library.Count("SELECT count(*) FROM play_event WHERE excluded = 1"), Is.EqualTo(6));
    }

    [Test]
    public void TheSessionEndsAfterTwoHoursOfSilenceAStopOrTheSecondTap()
    {
        var time = new FakeTimeProvider();
        using var session = new ExcludedSession(time);
        var changes = 0;
        session.Changed += () => changes++;

        session.Set(true);
        time.Advance(TimeSpan.FromHours(1.5));
        session.Sounded();
        time.Advance(TimeSpan.FromHours(1.5));
        Assert.That(session.IsActive, Is.True, "music in between starts the two hours again");

        time.Advance(TimeSpan.FromHours(0.6));
        Assert.That(changes, Is.EqualTo(2), "the label goes away without anybody asking");
        Assert.That(session.IsActive, Is.False);

        session.Set(true);
        session.Stopped();
        Assert.That(session.IsActive, Is.False);

        session.Set(true);
        session.Set(false);
        Assert.That(session.IsActive, Is.False);
    }

    private sealed class NoTimeouts : PocketMusic.Core.Platform.IAccessibilityTimeouts
    {
        public TimeSpan Recommended(TimeSpan normal) => normal;
    }

    [Test]
    public async Task NotNowOnThePlayingTrackLeavesOnlyTheReactionInTheTaste()
    {
        await using var rig = await TasteRig.CreateAsync();
        var first = await rig.TrackAsync("Песня", "Группа", ["Rock"]);
        var second = await rig.TrackAsync("Следующая", "Другая");
        var before = (Track: await rig.OfAsync(first), Artist: await rig.OfArtistAsync("Группа"), Style: await rig.OfStyleAsync("Rock"));
        var journal = new ListeningJournal(rig.Events, rig.Library.Time, NullLogger<ListeningJournal>.Instance);
        await journal.RecoverAsync();
        var playback = new CoordinatorPlayback(journal: journal);
        var messages = new SnackbarQueue(rig.Library.Time, new NoTimeouts());
        var actions = new RecommendationActions(rig.Reactions, rig.Exposures, rig.Session, rig.Settings, playback, messages, NullLogger<RecommendationActions>.Instance);
        await playback.PlayContext(new QueueContext(new QueueSource(RecommendationSurfaces.MyRadio), [first, second]));
        var entry = playback.State.Queue.Current!;
        journal.SoundStarted(entry, rig.Recording(first), 200_000);
        rig.Library.Time.Advance(TimeSpan.FromSeconds(12));
        playback.Player.PositionMs = 12_000;

        await actions.ReactAsync(first, TasteReaction.NotNow, "why");
        await journal.FlushAsync();

        Assert.That(playback.State.Queue.Current!.TrackId, Is.EqualTo(second));
        Assert.That(rig.Library.Read(c => c.Query("SELECT outcome, end_reason, reaction_skip, loved_skip FROM play_event WHERE track_id = @t",
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3)), ("@t", first))), Is.EqualTo(new[] { ("early_skip", "skip_next", true, false) }));
        await AssertSameAsync("after the skip");

        await playback.SkipForReaction(entry.EntryId);
        Assert.That(playback.State.Queue.Current!.TrackId, Is.EqualTo(second), "a late command does not skip the track after it");

        messages.Current!.Operation!.Undo();
        for (var i = 0; i < 200 && rig.Library.Count("SELECT count(*) FROM taste_signal") > 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.That(rig.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero);
        await AssertSameAsync("after «Отменить»");

        await rig.Reactions.ReactAsync(first, TasteReaction.NotNow, "why");
        rig.Library.Time.Advance(TimeSpan.FromDays(2));
        await AssertSameAsync("when the day is over");

        async Task AssertSameAsync(string when)
        {
            Assert.That(await rig.OfAsync(first), Is.EqualTo(before.Track).Within(1e-9), when);
            Assert.That(await rig.OfArtistAsync("Группа"), Is.EqualTo(before.Artist).Within(1e-9), when);
            Assert.That(await rig.OfStyleAsync("Rock"), Is.EqualTo(before.Style).Within(1e-9), when);
        }
    }

    [Test]
    public async Task AResetEndsTheHoldsAndKeepsTheRestOfFourHours()
    {
        await using var rig = await TasteRig.CreateAsync();
        var refused = await rig.TrackAsync("Не сейчас", "А");
        var skipped = await rig.TrackAsync("Любимая", "Б");
        var sounded = await rig.TrackAsync("Звучала", "В");
        await rig.LikeAsync(skipped, TimeSpan.FromDays(2));
        await rig.ListenAsync(skipped, ago: TimeSpan.FromDays(1));
        await rig.Reactions.ReactAsync(refused, TasteReaction.NotNow, "why");
        var skip = await rig.SkipAsync(skipped, ago: TimeSpan.FromHours(5));
        Assert.That(rig.Library.Count($"SELECT loved_skip FROM play_event WHERE id = {skip}"), Is.EqualTo(1));
        await rig.ListenAsync(sounded, ago: TimeSpan.FromHours(1));
        Assert.That(await rig.RadioAsync(), Is.Empty);

        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await new TasteReset(rig.Affinities, rig.Graph).ResetAsync();

        Assert.That(await rig.RadioAsync(), Is.EquivalentTo(new[] { refused, skipped }), "what was held plays again, what sounded an hour ago rests");
        await rig.Reactions.ReactAsync(refused, TasteReaction.NotNow, "why");
        Assert.That(await rig.RadioAsync(), Is.EqualTo(new[] { skipped }), "a reaction after the reset holds");
    }

    [Test]
    public async Task ASkipThatIsNotCountedMakesNoSeriesOfTheOneBesideIt()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (a, b, c) = (await rig.TrackAsync("Раз", "А"), await rig.TrackAsync("Два", "Б"), await rig.TrackAsync("Три", "В"));
        var list = await rig.PlaylistAsync("Для сна", [b]);
        await rig.Library.Writer.ExecuteAsync(db => db.Execute("UPDATE playlist SET exclude_from_recs = 1 WHERE id = @id", ("@id", list)));

        var excluded = await rig.ListenAsync(a, 0.01, PlayEndReason.SkipNext, session: "one", excluded: true);
        var counted = await rig.SkipAsync(b, 2, session: "one");
        var fromList = await rig.ListenAsync(c, 0.01, PlayEndReason.SkipNext, surface: "playlist", surfaceId: list.ToString(CultureInfo.InvariantCulture), session: "one");

        Assert.That(new[] { excluded, counted, fromList }.Select(rig.Factor), Is.All.EqualTo(1));
    }
}
