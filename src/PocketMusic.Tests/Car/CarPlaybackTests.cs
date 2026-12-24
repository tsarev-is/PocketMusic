using System.Runtime.CompilerServices;
using PocketMusic.Android.Playback;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Tests.Car;

/// <summary>
/// What touches and voice queries in the car play.
/// </summary>
public sealed class CarPlaybackTests
{
    [Test]
    public async Task TheFifthTrackOfAnAlbumPlaysAndTheAlbumGoesOn()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 8);

        await rig.TouchAsync($"track:{tracks[4]}@album:{album}");

        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(tracks[4]));
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(tracks[5..]));
        Assert.That(rig.Queue.Source, Is.EqualTo(new QueueSource(PlaybackSurfaces.Album, album.ToString(), "Альбом")), "the same source as on the phone");
    }

    [Test]
    public async Task PlayKeepsTheOrderAndShuffleTakesEveryTrack()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 30);
        var artist = await rig.Taste.ArtistAsync("Группа");

        await rig.TouchAsync($"play:album:{album}");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(tracks));
        Assert.That(rig.Queue.Shuffle, Is.False);

        await rig.TouchAsync($"shuffle:artist:{artist}");
        Assert.That(rig.Queue.Shuffle, Is.True);
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EquivalentTo(tracks).And.Not.EqualTo(tracks));
        Assert.That(rig.Queue.Source!.Type, Is.EqualTo(PlaybackSurfaces.Artist));
    }

    [Test]
    public async Task AnEditionPlaysAsItDoesOnThePhone()
    {
        await using var rig = await CarRig.CreateAsync();
        foreach (var artist in new[] { "Первая", "Вторая", "Третья" })
        {
            await rig.Editions.ArtistAsync(artist, 1, listens: 3);
        }

        var edition = (await rig.Editions.MakeAsync(EditionCatalog.OnRepeat))!;

        await rig.TouchAsync($"play:mix:{edition.Id}");

        Assert.That(rig.Queue.Source, Is.EqualTo(EditionCatalog.Source(edition)), "«Продолжить» knows the edition too");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(Recommendations.EditionRig.Tracks(edition)));
        Assert.That(rig.Queue.Current!.Origin!.SurfaceType, Is.EqualTo(PlaybackSurfaces.Playlist));
        Assert.That(rig.Queue.Entries.Select(e => e.Origin!.ListRow).ToArray(), Is.EqualTo(new int?[] { 0, 1, 2 }), "the journal of recommendations knows the places");
    }

    [Test]
    public async Task AnEditionOfNothingButDislikedTracksDoesNotStart()
    {
        await using var rig = await CarRig.CreateAsync();
        foreach (var artist in new[] { "Первая", "Вторая" })
        {
            await rig.Editions.ArtistAsync(artist, 1, listens: 3);
        }

        var edition = (await rig.Editions.MakeAsync(EditionCatalog.OnRepeat))!;
        var tracks = Recommendations.EditionRig.Tracks(edition);
        await rig.Taste.Reactions.ReactAsync(tracks[0], TasteReaction.LessLike, "test");
        Assert.That((await rig.Player.ResolveAsync($"play:mix:{edition.Id}")).Queue, Is.Not.Null);
        Assert.That(await rig.Player.TracksToAddAsync($"play:mix:{edition.Id}", null), Is.EqualTo(tracks.Skip(1)));

        foreach (var track in tracks.Skip(1))
        {
            await rig.Taste.Reactions.ReactAsync(track, TasteReaction.LessLike, "test");
        }

        Assert.That((await rig.Player.ResolveAsync($"play:mix:{edition.Id}")).Queue, Is.Null);
    }

    [Test]
    public async Task ContinueGoesOnFromTheSavedPlace()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 4);
        await rig.SavePlaceAsync(album, tracks[2], 2, 61_000);

        var request = await rig.TouchAsync($"continue:album:{album}");

        Assert.That(request.Queue!.StartPositionMs, Is.EqualTo(61_000));
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(tracks[2]));
        Assert.That((await rig.TouchAsync("continue:playlist:77")).Error, Is.EqualTo("Музыка сейчас недоступна"));
    }

    [Test]
    public async Task ContinueGoesOnInAnEditionFromItsPlace()
    {
        await using var rig = await CarRig.CreateAsync();
        foreach (var artist in new[] { "Первая", "Вторая", "Третья" })
        {
            await rig.Editions.ArtistAsync(artist, 1, listens: 3);
        }

        var edition = (await rig.Editions.MakeAsync(EditionCatalog.OnRepeat))!;
        var tracks = Recommendations.EditionRig.Tracks(edition);
        await rig.Points.UpsertAsync(new(ResumeObjectType.Edition, edition.Id, tracks[1], 1, 61_000, false, null, rig.Taste.Now.ToUnixTimeMilliseconds()));

        var request = await rig.TouchAsync($"continue:edition:{edition.Id}");

        Assert.That(request.Error, Is.Null);
        Assert.That((rig.Queue.Current?.TrackId, request.Queue?.StartPositionMs), Is.EqualTo(((long?)tracks[1], (long?)61_000)));

        // It stopped at its last track, which the owner disliked since: an earlier one still plays.
        await rig.Points.UpsertAsync(new(ResumeObjectType.Edition, edition.Id, tracks[^1], tracks.Length - 1, 61_000, false, null, rig.Taste.Now.ToUnixTimeMilliseconds()));
        await rig.Taste.Reactions.ReactAsync(tracks[^1], TasteReaction.LessLike, "test");

        request = await rig.TouchAsync($"continue:edition:{edition.Id}");

        Assert.That(request.Error, Is.Null);
        Assert.That((rig.Queue.Current?.TrackId, request.Queue?.StartPositionMs), Is.EqualTo(((long?)tracks[0], (long?)0)));
    }

    [Test]
    public async Task ContinueShowsTheOlderEditionWhenTheOwnerExcludedTheNewerOne()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, old) = await rig.AlbumAsync("Первый", "Первая", 15);
        var (_, @new) = await rig.AlbumAsync("Второй", "Вторая", 15);
        var places = new List<ContinueObjectRef>();
        foreach (var tracks in new[] { old, @new })
        {
            var rows = tracks.Select(id => new DraftRow(new ExposureEntry("library", 1, null, null, id), id)).ToArray();
            await rig.Editions.Store.PublishAsync([new EditionDraft(EditionCatalog.Mix, 1, DateOnly.FromDateTime(rig.Taste.Now.LocalDateTime).AddDays(places.Count - 1), rows)]);
            var edition = (await rig.Editions.Store.OpenAsync((await rig.Editions.Store.StateAsync(EditionCatalog.Mix, 1)).IssueId!.Value))!;
            // The newer one was heard from its playlist in the library, which keeps what the owner excluded.
            places.Add(places.Count == 0 ? new(ResumeObjectType.Edition, edition.Id) : new(ResumeObjectType.Playlist, edition.PlaylistId!.Value));
            await rig.Points.UpsertAsync(new(places[^1].ObjectType, places[^1].ObjectId, tracks[1], 1, 61_000, false, null, places.Count));
            Assert.That(edition.Rows[1].TrackId, Is.EqualTo(tracks[1]));
        }

        Assert.That((await rig.Tree.ChildrenAsync("home/continue"))!.Select(n => n.Id.Target), Is.EqualTo(new[] { places[1] }));

        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Вторая"), "Вторая");

        Assert.That((await rig.Tree.ChildrenAsync("home/continue"))!.Select(n => n.Id.Target), Is.EqualTo(new[] { places[0] }));
    }

    [Test]
    public async Task MyRadioStartsOrSaysWhyNot()
    {
        await using var rig = await CarRig.CreateAsync();
        var empty = await rig.TouchAsync("home/radio");
        Assert.That(empty.Queue, Is.Null);
        Assert.That(empty.NoRadio, Is.Not.Null.And.Not.EqualTo(RecommendationOutcome.Ready));

        for (var i = 0; i < 10; i++)
        {
            await rig.Taste.TrackAsync("Песня " + i, "Группа " + i, ["рок"]);
        }

        await rig.TouchAsync("home/radio");
        Assert.That(rig.Queue.Source, Is.EqualTo(new QueueSource(RecommendationSurfaces.MyRadio, null, "Моё радио")));
    }

    [Test]
    public async Task AnArtistAskedForByVoicePlaysShuffled()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 20);
        await rig.AlbumAsync("Другой", "Другие", 5);

        await rig.SayAsync("Сплин");

        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EquivalentTo(tracks));
        Assert.That(rig.Queue.Shuffle, Is.True);
    }

    [Test]
    public async Task AnAlbumOrAPlaylistAskedForByVoicePlaysInOrder()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 12);
        await rig.SayAsync("гранатовый альбом");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(tracks));

        var order = tracks.Reverse().ToArray();
        await rig.Taste.PlaylistAsync("дорога домой", order);
        await rig.SayAsync("Дорога домой");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(order));
    }

    [Test]
    public async Task ATrackAskedForByVoicePlaysAlone()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Альбом", "Группа", 3);
        var track = await rig.Taste.TrackAsync("Выхода нет", "Сплин");
        await rig.Taste.TrackAsync("Выхода нет, концерт", "Сплин");

        await rig.SayAsync("выхода нет");

        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { track }));
    }

    [Test]
    public async Task AQueryWithoutResultsLeavesTheMusicAlone()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, _) = await rig.AlbumAsync("Альбом", "Группа", 3);
        await rig.TouchAsync($"play:album:{album}");
        var before = rig.Queue;

        var request = await rig.SayAsync("Металлика");

        Assert.That(request, Is.EqualTo(new CarRequest { Error = "В коллекции не нашлось: Металлика" }));
        Assert.That(rig.Queue, Is.SameAs(before));
        Assert.That(rig.Playback.State.IsPlaying, Is.True);
    }

    [Test]
    public async Task AnExcludedArtistIsNotFoundByVoice()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Альбом", "Сплин", 3);
        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Сплин"), "Сплин");

        Assert.That((await rig.SayAsync("Сплин")).Error, Is.EqualTo("В коллекции не нашлось: Сплин"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    public async Task AnEmptyQueryGoesOnWithTheQueueOrStartsTheRadio(string? query)
    {
        await using var rig = await CarRig.CreateAsync();
        for (var i = 0; i < 10; i++)
        {
            await rig.Taste.TrackAsync("Песня " + i, "Группа " + i, ["рок"]);
        }

        var first = await rig.SayAsync(query);
        Assert.That(first.Queue!.Source.Type, Is.EqualTo(RecommendationSurfaces.MyRadio));

        Assert.That(await rig.SayAsync(query), Is.EqualTo(new CarRequest { Resume = true }));
    }

    [Test]
    public async Task WithoutAccessToTheFilesNothingStarts()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 3);
        rig.Files.Gone = true;

        Assert.That((await rig.Player.ResolveAsync($"play:album:{album}")).Error, Is.EqualTo("Музыка сейчас недоступна"));
        Assert.That((await rig.Player.ResolveQueryAsync("Группа", () => Task.FromResult(true))).Error, Is.EqualTo("Музыка сейчас недоступна"));
        rig.Files.Gone = false;
        Assert.That((await rig.Player.ResolveAsync("album:999")).Error, Is.Not.Null);
        Assert.That((await rig.Player.ResolveAsync($"track:{tracks[0]}@album:999")).Error, Is.Not.Null);
        Assert.That((await rig.Player.ResolveAsync("track:999@album:" + album)).Error, Is.Not.Null);
    }

    [Test]
    public async Task AShuffledQueueDoesNotShuffleTheListThatIsAskedForNext()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 30);
        var artist = await rig.Taste.ArtistAsync("Сплин");

        await rig.TouchAsync($"shuffle:artist:{artist}");
        Assert.That(rig.Queue.Shuffle, Is.True);
        await rig.TouchAsync($"track:{tracks[4]}@album:{album}");
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(tracks[4]));
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(tracks[5..]), "after a touch");

        await rig.TouchAsync($"shuffle:artist:{artist}");
        await rig.SayAsync("гранатовый альбом");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(tracks), "after a voice query");
        Assert.That(rig.Queue.Shuffle, Is.False, "the button tells the truth");
    }

    [Test]
    public async Task ContinueSkipsWhatTheOwnerExcluded()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 4);
        await rig.SavePlaceAsync(album, tracks[1], 1, 61_000);

        await rig.NeverAsync(FeedbackTargetType.Recording, rig.Taste.Recording(tracks[1]), "Песня");
        var request = await rig.TouchAsync($"continue:album:{album}");
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new[] { tracks[0], tracks[2], tracks[3] }));
        Assert.That((rig.Queue.Current!.TrackId, request.Queue!.StartPositionMs), Is.EqualTo((tracks[2], 0L)), "the next track from its start");

        await rig.NeverAsync(FeedbackTargetType.Recording, rig.Taste.Recording(tracks[0]), "Песня");
        await rig.SavePlaceAsync(album, tracks[3], 3, 5_000);
        Assert.That((await rig.TouchAsync($"continue:album:{album}")).Queue, Has.Property("StartIndex").EqualTo(1).And.Property("StartPositionMs").EqualTo(5_000));

        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Группа"), "Группа");
        Assert.That((await rig.TouchAsync($"continue:album:{album}")).Error, Is.Not.Null);
        Assert.That(await rig.Tree.ChildrenAsync("home/continue"), Is.Empty);
        Assert.That(await rig.TitlesAsync("home"), Has.None.EqualTo("Продолжить"));
    }

    [Test]
    public async Task TheSecondPlaceOfATrackInAnImportedPlaylistIsTheOneThatPlays()
    {
        await using var rig = await CarRig.CreateAsync();
        var (_, t) = await rig.AlbumAsync("Альбом", "Группа", 3);
        var playlist = await rig.Taste.PlaylistAsync("Привезённый", [t[0], t[1], t[0], t[2]], "imported");

        var rows = (await rig.Tree.ChildrenAsync($"playlist:{playlist}"))!.Skip(2).ToArray();
        Assert.That(rows.Select(r => r.Id.TrackId), Is.EqualTo(new[] { t[0], t[1], t[0], t[2] }));
        Assert.That(rows.Select(r => r.Id.ToString()), Is.Unique);

        await rig.TouchAsync(rows[2].Id.ToString());
        Assert.That((rig.Queue.Current!.TrackId, rig.Queue.CurrentIndex), Is.EqualTo((t[0], 2)));
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(new[] { t[2] }));
        Assert.That(await rig.Tree.ItemAsync(rows[2].Id.ToString()), Is.EqualTo(rows[2]));

        await rig.TouchAsync($"track:{t[0]}:99999@playlist:{playlist}");
        Assert.That(rig.Queue.CurrentIndex, Is.Zero, "the entry is gone, the track is still there");
    }

    [Test]
    public async Task TheLastWishWinsWhateverIsFoundFirst()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Альбом", "Группа", 3);
        var (slow, _) = await rig.AlbumAsync("Долгий", "Другие", 3);
        using var requests = new CarRequests();
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // As the service does: the queue is resolved, then started on the thread of the player if it is still wanted.
        async Task<bool> WishAsync(CarTurn turn, string id, Task after)
        {
            var request = await rig.Player.ResolveAsync(id);
            await after;
            if (!turn.IsCurrent)
            {
                return false;
            }

            await rig.Playback.PlayContext(request.Queue!);
            return true;
        }

        var first = WishAsync(requests.Begin(), $"play:album:{slow}", found.Task);
        var second = WishAsync(requests.Begin(), $"play:album:{album}", Task.CompletedTask);
        Assert.That(await second, Is.True);
        found.SetResult();
        Assert.That(await first, Is.False);
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(tracks));
    }

    [Test]
    public void AStationOrAnEpisodeOnThePhoneSupersedesAnOlderSearch()
    {
        using var requests = new CarRequests();
        var search = requests.Begin();
        PlaybackSessionCommand.StartRadio.BeginSelection(requests);
        Assert.That(search.IsCurrent, Is.False);

        search = requests.Begin();
        var loading = PlaybackSessionCommand.StartEpisode.BeginSelection(requests);
        Assert.That(search.IsCurrent, Is.False);
        PlaybackSessionCommand.Restore.BeginSelection(requests);
        Assert.That(loading.IsCancellationRequested, Is.False, "a controller connecting makes no selection");
        PlaybackSessionCommand.PlayContext.BeginSelection(requests);
        Assert.That(loading.IsCancellationRequested, Is.True, "a late episode cannot replace the album");
    }

    [Test]
    public void APreviewThatComesLateIsDroppedBeforeItEndsANewerSelection()
    {
        var choices = new PlaybackChoices();
        var preview = choices.Take();
        Assert.That(choices.IsLate(preview), Is.False);

        foreach (var command in new[] { PlaybackSessionCommand.PlayContext, PlaybackSessionCommand.ReplaceQueue, PlaybackSessionCommand.JumpTo,
                     PlaybackSessionCommand.StartRadio, PlaybackSessionCommand.StartEpisode, PlaybackSessionCommand.Reset })
        {
            preview = choices.Take();
            command.Choose(choices);
            Assert.That(choices.IsLate(preview), Is.True, command.ToString());
        }

        preview = choices.Take();
        foreach (var command in new[] { PlaybackSessionCommand.PlayNext, PlaybackSessionCommand.Refill, PlaybackSessionCommand.RadioNext,
                     PlaybackSessionCommand.EpisodeSpeed, PlaybackSessionCommand.StartPreview })
            command.Choose(choices);
        Assert.That(choices.IsLate(preview), Is.False, "none of these starts something else");
        Assert.That(choices.IsLate(null), Is.False, "what is sent at the press comes in time");
    }

    [Test]
    public void AQueueWhoseListWasReadFirstIsAsOldAsItsPress()
    {
        var choices = new PlaybackChoices();
        var album = choices.Take();
        PlaybackSessionCommand.PlayContext.Choose(choices, album);
        Assert.That(choices.IsLate(album), Is.False, "it does not take a second number when it is sent");

        PlaybackSessionCommand.StartRadio.Choose(choices);
        PlaybackSessionCommand.PlayContext.Choose(choices, album);
        Assert.That(choices.IsLate(album), Is.True, "the station was chosen after it");
    }

    [Test]
    public void TheServiceDoesNotKeepCancelledRequestsAlive()
    {
        using var requests = new CarRequests();
        var handle = CancelRequest(requests);
        GC.Collect();
        Assert.That(handle.IsAlive, Is.False);
        GC.KeepAlive(requests);

        // The token source owns its wait handle. A registration on the service lifetime would keep both alive.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference CancelRequest(CarRequests requests)
        {
            var turn = requests.Begin();
            var handle = new WeakReference(turn.Token.WaitHandle);
            requests.Supersede();
            return handle;
        }
    }

    [Test]
    public async Task AWishIsGivenUpByANewerOneThePhoneAndTheEndOfTheService()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, _) = await rig.AlbumAsync("Альбом", "Группа", 3);
        var requests = new CarRequests();
        var first = requests.Begin();
        var second = requests.Begin();
        Assert.That((first.IsCurrent, second.IsCurrent), Is.EqualTo((false, true)));
        Assert.That(async () => await rig.Player.ResolveAsync($"play:album:{album}", first.Token), Throws.InstanceOf<OperationCanceledException>());

        requests.Supersede();
        Assert.That(second.IsCurrent, Is.False, "an album was started on the phone");
        var third = requests.Begin();
        requests.Dispose();
        Assert.That((third.IsCurrent, requests.Lifetime.IsCancellationRequested, requests.Begin().IsCurrent), Is.EqualTo((false, true, false)));
    }

    [Test]
    public async Task AListWhoseFilesAreGoneLeavesTheMusicAlone()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, _) = await rig.AlbumAsync("Альбом", "Группа", 3);
        var (gone, lost) = await rig.AlbumAsync("Пропавший", "Другие", 3);
        await rig.TouchAsync($"play:album:{album}");
        var before = rig.Queue;
        rig.Files.Missing.UnionWith(lost);

        foreach (var id in new[] { $"play:album:{gone}", $"shuffle:album:{gone}", $"track:{lost[1]}@album:{gone}" })
        {
            Assert.That((await rig.TouchAsync(id)).Error, Is.EqualTo("Музыка сейчас недоступна"), id);
        }

        Assert.That((await rig.SayAsync("Пропавший")).Error, Is.EqualTo("В коллекции не нашлось: Пропавший"));
        Assert.That(rig.Queue, Is.SameAs(before));
        Assert.That(rig.Playback.State.IsPlaying, Is.True);

        rig.Files.Missing.Remove(lost[2]);
        Assert.That((await rig.TouchAsync($"play:album:{gone}")).Queue, Is.Not.Null, "the player goes on to the file that is there");
    }

    [Test]
    public async Task TheOtherCopiesOfAListWhoseFilesAreGoneAreReadInOneGo()
    {
        await using var rig = await CarRig.CreateAsync();
        var (gone, lost) = await rig.AlbumAsync("Пропавший", "Другие", 30);
        rig.Files.Missing.UnionWith(lost);

        Assert.That((await rig.TouchAsync($"play:album:{gone}")).Error, Is.Not.Null);

        Assert.That(rig.Files.CopyReads, Is.EqualTo(1));
    }

    [Test]
    public async Task AnotherKindAnswersForAnExcludedBestResult()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.AlbumAsync("Первый", "Кино", 3);
        var (_, tracks) = await rig.AlbumAsync("Кино", "Саундтрек", 4);
        Assert.That((await rig.SayAsync("Кино")).Queue!.Source.Type, Is.EqualTo(PlaybackSurfaces.Artist));

        await rig.NeverAsync(FeedbackTargetType.Artist, await rig.Taste.ArtistAsync("Кино"), "Кино");
        await rig.SayAsync("Кино");

        Assert.That(rig.Queue.Source!.Type, Is.EqualTo(PlaybackSurfaces.Album));
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(tracks));
    }

    [Test]
    public async Task ItemsAndQueriesAddTheirTracksToTheQueue()
    {
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 3);

        Assert.That(await rig.Player.TracksToAddAsync($"track:{tracks[1]}@album:{album}", null), Is.EqualTo(new[] { tracks[1] }), "a track alone");
        Assert.That(await rig.Player.TracksToAddAsync($"album:{album}", null), Is.EqualTo(tracks));
        Assert.That(await rig.Player.TracksToAddAsync("", "гранатовый альбом"), Is.EqualTo(tracks));
        Assert.That(await rig.Player.TracksToAddAsync(null, " "), Is.Empty);
        Assert.That(await rig.Player.TracksToAddAsync(tracks[0].ToString(), null), Is.Empty, "a bare track ID is no item of the tree");
        Assert.That(await rig.Player.TracksToAddAsync("", "чего тут нет"), Is.Empty);
    }
}
