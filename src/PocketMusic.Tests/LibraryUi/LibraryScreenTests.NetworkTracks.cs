using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// Tracks outside the collection on the page of a mix.
/// </summary>
public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    public async Task ATrackOfTheNetworkHasItsMarkTheThumbDownAndItsDownload()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        var row = NetworkRow(page, "Из сети 1");

        Assert.That(row.Model.Speech, Is.EqualTo("Трек „Из сети 1“, исполнитель Чужой 1, 3 минуты 45 секунд, из сети"));
        var mark = Find<PmIcon>(row, i => i.Name == "NetworkMark")!;
        Assert.That((mark.Text, AutomationProperties.GetName(mark)), Is.EqualTo((Icons.Cloud, "из сети")));
        Assert.That(Texts(row), Does.Contain("Чужой 1 · 3:45").And.None.Contains("—").And.None.Contains("→").And.None.Contains("✓"));
        // The cloud stands in the middle of the row of two lines, not beside its title, and the second line stops before it.
        var subtitle = Find<TextBlock>(row, t => t.Text == "Чужой 1 · 3:45")!;
        var markBounds = new Rect(mark.TranslatePoint(default, row)!.Value, mark.Bounds.Size);
        Assert.That(markBounds.Center.Y, Is.EqualTo(row.Bounds.Height / 2).Within(2));
        Assert.That(subtitle.TranslatePoint(new Point(subtitle.Bounds.Width, 0), row)!.Value.X, Is.LessThanOrEqualTo(markBounds.Left));
        var heart = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NetworkFavorite");
        var download = Find<DownloadButton>(row, _ => true)!;
        var dislike = Find<Button>(row, b => b.Name == "NetworkDislike")!;
        Assert.That((dislike.IsVisible, heart.IsVisible), Is.EqualTo((true, false)), "an empty heart would download as well: the menu has it");
        Assert.That(AutomationProperties.GetName(dislike), Is.EqualTo("Не рекомендовать такое: Из сети 1"));
        Assert.That(AutomationProperties.GetName(download), Is.EqualTo("Скачать: Из сети 1"));
        Assert.That(new[] { dislike.Bounds.Width, dislike.Bounds.Height, download.Bounds.Width, download.Bounds.Height }, Is.All.GreaterThanOrEqualTo(48));
        var library = page.GetVisualDescendants().OfType<TrackRow>().First(r => r.Model.Title == "Song 000001");
        Assert.That(library.GetVisualDescendants().OfType<PmIcon>().Any(i => i.Name == "NetworkMark"), Is.False);

        // The heart of the menu or of the player then stands where the thumb was.
        await h.Favorites.ToggleAsync(-1, "mix");
        ShellHarness.PumpUntil(() => heart.IsVisible);
        Assert.That((heart.IsVisible, dislike.IsVisible, AutomationProperties.GetName(heart)), Is.EqualTo((true, false, "Убрать из любимого: Из сети 1")));
        h.Click(heart);
        ShellHarness.PumpUntil(() => dislike.IsVisible);
        Assert.That((h.Favorites.Tracks.Count(), dislike.IsVisible, heart.IsVisible), Is.EqualTo((0, true, false)));

        h.Click(download);
        ShellHarness.PumpUntil(() => download.State == DownloadButtonState.Waiting);
        Assert.That(AutomationProperties.GetName(download), Is.EqualTo("Загрузка: Из сети 1"));
        Assert.That((await h.Network!.Jobs.GetAllAsync()).Single().ProvenanceId, Is.EqualTo("YouTubeMusic:Из сети 1"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Добавлено в загрузки"));
    }

    [AvaloniaTest]
    public async Task TheThumbDownOfARowIsAnsweredAndTakenBackByTheSameButton()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        Button Dislike() => Find<Button>(NetworkRow(page, "Из сети 1"), b => b.Name == "NetworkDislike")!;
        bool Filled() => ((PmIcon)Dislike().Content!).IsFilled;
        Assert.That(Filled(), Is.False);

        h.Click(Dislike());
        ShellHarness.PumpUntil(() => Filled() && h.Snackbars.Current is not null);
        Assert.That((h.Snackbars.Current!.Text, h.Snackbars.Current.Operation is not null), Is.EqualTo(("Учтём", true)));
        Assert.That((await h.Recommendations!.Reactions.GivenAsync(-1))?.Reaction, Is.EqualTo(TasteReaction.LessLike));
        Assert.That((Filled(), Dislike().IsVisible), Is.EqualTo((true, true)));

        h.Click(Dislike());
        ShellHarness.PumpUntil(() => !Filled());
        Assert.That(Filled(), Is.False);
        Assert.That(await h.Recommendations.Reactions.GivenAsync(-1), Is.Null);
    }

    [AvaloniaTest]
    public async Task TheMenuOfATrackOfTheNetworkOpensAtOnceAndThenShowsItsPicture()
    {
        await using var h = StartEditions(network: true);
        h.Playback.Catalogue.WithArtwork = true;
        var page = await MixAsync(h);
        var row = NetworkRow(page, "Из сети 1");
        var gate = h.TrackInfo.CoverGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Click(row.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Ещё: „Из сети 1“"));
        ShellHarness.PumpUntil(() => h.View.Sheets.IsOpen);
        var art = Find<Artwork>(h.View.Sheets, a => a.Name == "ActionMenuArtwork")!;
        Assert.That(art.Source, Is.Null, "the sheet does not wait for the picture");

        gate.SetResult();
        ShellHarness.PumpUntil(() => art.Source is not null);
        Assert.That(art.Source, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task WithoutANetworkItsRowIsGreyAndTheCollectionPlays()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        h.Network!.Access.Set(NetworkTrackRefusal.NoNetwork);
        ShellHarness.PumpUntil(() => Reason(page) == "Нужна сеть");

        var row = NetworkRow(page, "Из сети 1");
        Assert.That((row.Model.Subtitle, row.Opacity), Is.EqualTo(("Нужна сеть", .5)));
        Assert.That(row.Model.Speech, Does.EndWith("нужна сеть, из сети"));
        Assert.That(Button(page, "Играть").IsEffectivelyEnabled, Is.True);

        // The queue keeps the tracks of the network; the player passes over them.
        h.Click(Button(page, "Играть"));
        ShellHarness.PumpUntil(() => h.Playback.State.Queue.Current is not null);
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(1));
        Assert.That(h.Playback.Player.Items.Select(i => i.Entry.TrackId), Is.All.Positive);

        h.Network.Access.Set(NetworkTrackRefusal.None);
        ShellHarness.PumpUntil(() => Reason(page) is null);
        Assert.That(NetworkRow(page, "Из сети 1").Opacity, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task AMixOfTheNetworkAloneHasNothingToPlayWithoutIt()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h, own: 0);
        Assert.That(Button(page, "Играть").IsEffectivelyEnabled, Is.True);
        Assert.That(Named(page, "EditionSave").IsEnabled, Is.False, "a playlist holds the collection only");

        h.Network!.Access.Set(NetworkTrackRefusal.Off);
        ShellHarness.PumpUntil(() => !Button(page, "Играть").IsEffectivelyEnabled);

        Assert.That(Button(page, "Играть").IsEffectivelyEnabled, Is.False);
        Assert.That(NetworkRow(page, "Из сети 1").Model.Subtitle, Is.EqualTo("Выключено в настройках"));
    }

    [AvaloniaTest]
    public async Task SavingAMixLeavesTheTracksOfTheNetworkOut()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h, network: 9);

        h.Click(Named(page, "EditionSave"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That((h.Snackbars.Current!.Text, h.Snackbars.Current.ActionLabel), Is.EqualTo(("Сохранено без 9 треков из сети", "Открыть")));
        var id = Rows(h, "SELECT id FROM playlist WHERE kind = 'manual'");
        Assert.That((await actions.Playlists.ItemsAsync(id)).Select(i => i.Track), Is.EqualTo(Enumerable.Range(1, 15).Select(i => (long)i)));
    }

    [AvaloniaTest]
    public async Task TheMenuOfATrackOfTheNetworkHasItsActionsAndEndsWithTheAnswers()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);

        h.Click(Button(NetworkRow(page, "Из сети 1"), "Ещё: „Из сети 1“"));
        ShellHarness.PumpUntil(() => h.View.Sheets.IsOpen);
        var menu = h.View.Sheets.Current!.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToArray();
        Assert.That(menu, Is.SupersetOf(new[] { "Скачать", "В желаемое", "К исполнителю" }));
        Assert.That(menu[^1], Is.EqualTo("Не рекомендовать такое"));
        Assert.That(menu[^2], Does.StartWith("Исключить исполнителя"));
        Assert.That(menu.Intersect(["Почему этот трек", "Больше такого", "Меньше такого", "Не сейчас", "Никогда"]), Is.Empty);

        h.Click(Button(h.View.Sheets, "В желаемое"));
        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM external_item") == 1);
        Assert.That(h.Library.Read(c => c.Scalar<string>("SELECT title FROM external_item")), Is.EqualTo("Из сети 1"));

        await h.Network!.Actions.Pending;
        h.Network.Actions.OpenArtist(-1);
        ShellHarness.PumpUntil(() => h.Shell.SelectedTab.Stack.Top.Target is NetworkArtistRef);
        Assert.That(((NetworkArtistRef)h.Shell.SelectedTab.Stack.Top.Target!).Name, Is.EqualTo("Чужой 1"));
    }

    [AvaloniaTest]
    public async Task ADownloadedTrackBecomesAUsualRow()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);

        // As the app does it: the file comes into the collection, the page reads that, and only then the job hands the track over.
        var job = (await h.Network!.Jobs.EnqueueAsync(new DownloadRequest(DownloadKind.Track, new DownloadItem("YouTubeMusic", "Из сети 1", "https://music.youtube.com/watch?v=1", "Из сети 1")))).Id;
        h.Library.Events.Raise(new([24], Core.Library.LibraryChangeKind.Added));
        for (var i = 0; i < 5; i++)
        {
            await page.Pending;
            h.Pump();
        }

        Assert.That(NetworkRow(page, "Из сети 1").Model.FromNetwork, Is.True);
        await h.Network.Jobs.ApplyAsync(job, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = 24 });
        ShellHarness.PumpUntil(() => page.GetVisualDescendants().OfType<TrackRow>().Any(r => r.Model.Title == "Song 000024"));

        var row = page.GetVisualDescendants().OfType<TrackRow>().Single(r => r.Model.Title == "Song 000024");
        Assert.That((row.Model.FromNetwork, Find<DownloadButton>(row, _ => true)), Is.EqualTo((false, (DownloadButton?)null)));
        Assert.That(page.GetVisualDescendants().OfType<TrackRow>().Any(r => r.Model.Title == "Из сети 1"), Is.False);
    }

    [AvaloniaTest]
    public async Task NeverTakesTheRowFromTheOpenMix()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);

        await h.Recommendations!.Reactions.NeverAsync(new(Core.Recommendations.Signals.FeedbackTargetType.Recording, -1, "Из сети 1"), "mix", -1);
        ShellHarness.PumpUntil(() => !page.GetVisualDescendants().OfType<TrackRow>().Any(r => r.Model.Title == "Из сети 1"));

        Assert.That(page.GetVisualDescendants().OfType<TrackRow>().Any(r => r.Model.Title == "Из сети 1"), Is.False);
        Assert.That(NetworkRow(page, "Из сети 2"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task OnePictureOfThePageAsksAboutTheNetworkOnce()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h, network: 9);
        await page.Pending;
        h.Pump();
        var before = h.Network!.Access.Asked;

        h.Network.Access.Set(NetworkTrackRefusal.NoNetwork);
        h.Pump();

        // The queue sheet and the page ask once or twice each, also when a reading of the page ends only now; nine rows would ask nine times more.
        Assert.That(h.Network.Access.Asked - before, Is.LessThan(9), "not once for each of the nine rows");
    }

    [AvaloniaTest]
    public async Task AnArtistOutsideTheCollectionStandsAmongTheRecentlyPlayed()
    {
        await using var h = StartEditions(network: true);
        h.Network!.Add("Из сети 1", "Чужой 1");
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO play_event(network_track_id,recording_id,session_id,started_at_utc,tz_offset_min,ended_at_utc,duration_ms,played_ms,max_pos_ms,end_reason,
                surface_type,initiated_by,route,last_checkpoint_at_utc,counted) VALUES ('YouTubeMusic:Из сети 1',-1,'a',1,0,100,60000,60000,60000,'completed','my_radio','auto','speaker',100,1)
            """));

        Assert.That(h.Navigator.Open(new RecentlyPlayedRef()), Is.True);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "Чужой 1") is not null);
        var row = Find<ItemRow>(Screen(h), r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Чужой 1"))!;
        h.Click(row.Surface);

        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<NetworkArtistRef>().With.Property("Name").EqualTo("Чужой 1"));
    }

    [AvaloniaTest]
    public async Task RowsOfTheNetworkCountAsShown()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        page.Watcher.Observe();
        h.Playback.Clock.Advance(TimeSpan.FromSeconds(2));
        h.Library.Time.Advance(TimeSpan.FromSeconds(2));
        page.Watcher.Observe();

        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM exposure WHERE track_id = -1 AND surface = 'mix'") == 1);
        Assert.That(Rows(h, "SELECT count(*) FROM exposure WHERE track_id = -1 AND surface = 'mix'"), Is.EqualTo(1));
    }

    // The row is built anew when its state changes: between the two there is none.
    [AvaloniaTest]
    public async Task ATouchOnATrackOfTheNetworkAsksForItsAddressOnce()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        await page.Pending;
        h.View.FinishTransitions();

        h.Tap(NetworkRow(page, "Из сети 1"));
        await h.Network!.Actions.Intending;
        h.Pump();

        ShellHarness.PumpUntil(() => h.Playback.State.Queue.Current?.TrackId == -1);
        Assert.That(h.Network.Playback.Intended, Is.EqualTo(new[] { "YouTubeMusic:Из сети 1" }), "the finger came down once; the tap plays it");
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(-1));

        // Without the network the setting allows, nothing is asked ahead.
        h.Network.Access.Set(NetworkTrackRefusal.NoNetwork);
        ShellHarness.PumpUntil(() => Reason(page) == "Нужна сеть");
        h.Tap(NetworkRow(page, "Из сети 2"));
        await h.Network.Actions.Intending;
        Assert.That(h.Network.Playback.Intended, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task TheMiniPlayerSaysItLoadsFromThePressUntilTheFirstSound()
    {
        await using var h = StartEditions(network: true);
        var page = await MixAsync(h);
        h.Playback.Player.SoundsLater = true;

        h.Tap(NetworkRow(page, "Из сети 1"));
        ShellHarness.PumpUntil(() => h.Session.IsLoading);

        var artist = h.Get<TextBlock>("MiniArtist");
        var mini = h.Get<PocketMusic.Player.MiniPlayerView>("MiniPlayer");
        Assert.That(artist.Text, Is.EqualTo("Загружается"));
        Assert.That(h.Get<PlayPauseButton>("MiniPlayPause").Playing, Is.True, "a press pauses the track that loads");
        Assert.That(AutomationProperties.GetName(mini.OpenButton), Does.EndWith(", Загружается"));
        // The player of the harness names the track by its number.
        var id = CoordinatorPlayback.FakeCatalogue.NetworkId(-1);
        Assert.That(h.Network!.Playback.Starts, Is.EqualTo(new[] { "press:" + id }));

        h.Playback.Player.IsPlaying = true;
        h.Playback.Engine.ObservePlayer(false);
        ShellHarness.PumpUntil(() => !h.Session.IsLoading);

        Assert.That(artist.Text, Is.EqualTo(h.Session.Artist).And.Not.EqualTo("Загружается").And.Not.Empty);
        Assert.That(h.Network.Playback.Starts, Is.EqualTo(new[] { "press:" + id, "sound:" + id }));
    }

    private static string? Reason(EditionView page) =>
        page.GetVisualDescendants().OfType<TrackRow>().FirstOrDefault(r => r.Model.Title == "Из сети 1") is { } row ? row.Model.UnavailableReason : "none";

    private static TrackRow NetworkRow(EditionView page, string title) => page.GetVisualDescendants().OfType<TrackRow>().Single(r => r.Model.Title == title);

    /// <summary>
    /// «Микс 1» that begins with a track of the collection, then holds the tracks of the network and the rest of the collection.
    /// </summary>
    private async Task<EditionView> MixAsync(ShellHarness h, int own = 15, int network = 2)
    {
        network = own == 0 ? 15 : network;
        var outside = Enumerable.Range(1, network).Select(i => h.Network!.Add("Из сети " + i, "Чужой " + i)).Select(id => new DraftRow(new ExposureEntry("network", 1, null, Why, id), id));
        await PublishAsync(EditionCatalog.Mix, Day(1), 1, [.. Enumerable.Range(1, Math.Min(1, own)).Select(i => Row(i)), .. outside, .. Enumerable.Range(2, Math.Max(0, own - 1)).Select(i => Row(i))]);
        return Open(h, new EditionRef(EditionCatalog.Mix.Generator, 1));
    }
}
