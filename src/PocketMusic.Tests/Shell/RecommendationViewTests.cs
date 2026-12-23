using Avalonia;
using Avalonia.Headless;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The recommendations on «Сейчас играет» and in the menu of «Главная».
/// </summary>
public sealed class RecommendationViewTests
{
    private static readonly Explanation Reason = new(ExplanationKind.ListenersAlsoPlay, "Земфира", "Pearl Jam");

    private static T? Sheet<T>(ShellHarness h, Func<T, bool> match) where T : Control => h.View.Sheets.Children.Skip(1).Where(layer => layer.IsEnabled)
        .SelectMany(layer => layer.GetVisualDescendants()).OfType<T>().FirstOrDefault(match);

    private static Button Row(ShellHarness h, string name)
    {
        Button? row = null;
        ShellHarness.PumpUntil(() => (row = Sheet<Button>(h, b => AutomationProperties.GetName(b) == name)) is not null);
        return row ?? throw new AssertionException($"No row «{name}»");
    }

    private static void OpenWhy(ShellHarness h)
    {
        h.Click("NowPlayingMenuButton");
        h.Click(Row(h, "Почему этот трек"));
    }

    private static bool Filled(ShellHarness h, string button) => ((PmIcon)h.Get<Button>(button).Content!).IsFilled;

    [AvaloniaTest]
    public async Task TheThumbsStandAtTheOppositeEdgesOfThePlayer()
    {
        await using var h = await RadioAsync();
        var down = h.BoundsInWindow(h.Get<Button>("LessLikeButton"));
        var up = h.BoundsInWindow(h.Get<Button>("MoreLikeButton"));
        var heart = h.BoundsInWindow(h.Get<Button>("FavoriteToggle"));
        var player = h.BoundsInWindow(h.Get<Control>("NowPlayingLayout"));

        Assert.Multiple(() =>
        {
            Assert.That(down.Center.X, Is.LessThan(player.Left + player.Width / 4), "«Меньше такого» at the left edge");
            Assert.That(up.Center.X, Is.EqualTo(heart.Center.X).Within(1), "«Больше такого» under the ♥");
            Assert.That(up.Left - down.Right, Is.GreaterThan(player.Width / 2), "far apart, not side by side");
            Assert.That(new[] { down.Width, down.Height, up.Width, up.Height }, Is.All.GreaterThanOrEqualTo(48));
        });
    }

    [AvaloniaTest]
    public async Task TheThumbUpStaysFilledAndTheSameTouchTakesItBack()
    {
        await using var h = await RadioAsync();
        h.Click("MoreLikeButton");
        ShellHarness.PumpUntil(() => Filled(h, "MoreLikeButton"));
        Assert.That(h.Library.Count("SELECT count(DISTINCT action_id) FROM taste_signal WHERE kind = 'more_like'"), Is.EqualTo(1));
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(1), "the track plays on");
        Assert.That(AutomationProperties.GetName(h.Get<Button>("MoreLikeButton")), Is.Not.EqualTo("Больше такого").And.StartWith("Больше такого"));

        h.Click("MoreLikeButton");
        ShellHarness.PumpUntil(() => !Filled(h, "MoreLikeButton"));
        Assert.That(h.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheThumbTakesBackEveryEqualAnswerOfTheMenus()
    {
        await using var h = await RadioAsync();
        // The menus of the versions before wrote an answer more with every press.
        await h.Recommendations!.Reactions.ReactAsync(1, TasteReaction.MoreLike, "test");
        await h.Recommendations.Reactions.ReactAsync(1, TasteReaction.MoreLike, "test");
        ShellHarness.PumpUntil(() => Filled(h, "MoreLikeButton"));

        h.Click("MoreLikeButton");
        ShellHarness.PumpUntil(() => !Filled(h, "MoreLikeButton"));
        Assert.That(h.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheThumbDownReplacesTheOtherOneStartsTheNextTrackAndIsRemembered()
    {
        await using var h = await RadioAsync();
        h.Click("MoreLikeButton");
        ShellHarness.PumpUntil(() => Filled(h, "MoreLikeButton"));

        h.Click("LessLikeButton");
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 2 && h.NowPlaying.Why is not null);
        Assert.That(h.Library.Count("SELECT count(*) FROM taste_signal WHERE kind = 'more_like'"), Is.Zero);
        Assert.That(h.Library.Count("SELECT count(DISTINCT action_id) FROM taste_signal WHERE kind = 'less_like'"), Is.EqualTo(1));
        Assert.That(Filled(h, "LessLikeButton"), Is.False, "the next track has no answer yet");

        h.Playback.Catalogue.Disliked.Add(1);
        h.Playback.Engine.OnTracksAnswered();
        _ = h.Playback.Previous();
        Assert.That(h.Session.Current?.TrackId, Is.EqualTo(2), "nothing leads back to the disliked track");

        _ = h.Playback.JumpTo(h.Session.Queue.Entries[0].EntryId);
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 1 && Filled(h, "LessLikeButton"));
    }

    [AvaloniaTest]
    public async Task ATrackOfAMixHasTheThumbs()
    {
        await using var h = ShellHarness.Create(tracks: 24, recommendations: true);
        await UiCollection.Seed(h.Library);
        await h.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, created_at) VALUES (7, 'mix', 1, '2026-12-13', '2026-12-13', 1, 'ready', 1)");
            c.Execute("INSERT INTO generated_issue_item (issue_id, pos, track_id, reason_json) VALUES (7, 0, 1, @reason), (7, 1, 2, @reason)", ("@reason", Reason.ToJson()));
        });
        h.Playback.Engine.PlayContext(new QueueContext(new QueueSource(RecommendationSurfaces.Mix, "issue:7", "slot:1"), [1, 2], OriginSurface: PlaybackSurfaces.Playlist));
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 1 && h.NowPlaying.Why is not null);
        h.OpenNowPlaying();
        Assert.That(h.Get<Button>("MoreLikeButton").IsEffectivelyVisible && h.Get<Button>("LessLikeButton").IsEffectivelyVisible, Is.True);
        h.Click("LessLikeButton");
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 2);
        Assert.That(h.Library.Count("SELECT count(DISTINCT action_id) FROM taste_signal WHERE kind = 'less_like'"), Is.EqualTo(1));
    }

    private static async Task<ShellHarness> RadioAsync(string? sql = null)
    {
        var h = ShellHarness.Create(tracks: 24, recommendations: true);
        await UiCollection.Seed(h.Library);
        if (sql is not null)
        {
            await h.Library.Writer.ExecuteAsync(c => c.Execute(sql));
        }

        var ids = await h.Recommendations!.Exposures.QueuedAsync("radio", RecommendationSurfaces.MyRadio, 0,
            [.. new long[] { 1, 2, 3 }.Select(track => new ExposureEntry("library", 1, null, Reason, track))]);
        h.Playback.Engine.PlayContext(new QueueContext(new QueueSource(RecommendationSurfaces.MyRadio, Title: "Моё радио"), [1, 2, 3], ExposureIds: ids));
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 1 && h.NowPlaying.Why is not null);
        h.OpenNowPlaying();
        return h;
    }

    [AvaloniaTest]
    public async Task ATrackOfTheRadioHasWhyAndNotNowStartsTheNextOne()
    {
        await using var h = await RadioAsync();
        Assert.That(h.Get<Button>("MoreLikeButton").IsEffectivelyVisible && h.Get<Button>("LessLikeButton").IsEffectivelyVisible, Is.True);

        OpenWhy(h);
        ShellHarness.PumpUntil(() => Sheet<TextBlock>(h, t => t.Name == "WhyReason") is not null);
        Assert.That(Sheet<TextBlock>(h, t => t.Name == "WhyReason")!.Text, Is.EqualTo("Слушатели Земфира часто слушают и Pearl Jam (ListenBrainz)"));

        h.Click(Row(h, "Не сейчас"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Не сейчас"));
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(2));

        h.Snackbars.Current.Operation!.Undo();
        ShellHarness.PumpUntil(() => h.Library.Count("SELECT count(*) FROM taste_signal") == 0);
        Assert.That(h.Library.Count("SELECT count(*) FROM taste_signal"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task LessLikeThisDoesNotStopTheTrackAndNeverAsksWhat()
    {
        await using var h = await RadioAsync();
        OpenWhy(h);
        h.Click(Row(h, "Меньше такого"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Учтём"));
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(1));

        OpenWhy(h);
        h.Click(Row(h, "Никогда"));
        h.Click(Row(h, "Не играть никогда исполнителя Pearl Jam"));
        ShellHarness.PumpUntil(() => h.Library.Count("SELECT count(*) FROM feedback WHERE kind = 'never'") == 1);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Исполнитель исключён"));
    }

    [AvaloniaTest]
    public async Task AfterAThumbDownTheMessageOffersToExcludeTheArtistBesideTheUndo()
    {
        await using var h = await RadioAsync();
        h.Click("LessLikeButton");
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Button Snack(string name) => h.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        h.Pump();
        Assert.That((Snack("SnackbarAction").Content, Snack("SnackbarOffer").Content), Is.EqualTo(("Отменить", "Исключить исполнителя")));
        Assert.That(Snack("SnackbarAction").IsEffectivelyVisible && Snack("SnackbarOffer").IsEffectivelyVisible, Is.True);

        h.Click(Snack("SnackbarOffer"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "Исполнитель исключён");
        Assert.That(h.Library.Count("SELECT count(*) FROM feedback WHERE kind = 'never' AND target_type = 'artist' AND target_id = (SELECT id FROM artist WHERE name = 'Pearl Jam')"), Is.EqualTo(1));
        Assert.That(h.Library.Count("SELECT count(DISTINCT action_id) FROM taste_signal WHERE kind = 'less_like'"), Is.EqualTo(1), "the answer about the track stays");
        h.Pump();
        Assert.That(h.View.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SnackbarOffer"), Is.False);
    }

    [AvaloniaTest]
    public async Task TheMenuOfThePlayerExcludesTheArtistAndASongOfTwoAsksWhichOne()
    {
        await using var h = await RadioAsync(
            """
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (900, 'Гость', 'гость', 'Гость');
            INSERT INTO recording_artist (recording_id, artist_id, role, position) SELECT recording_id, 900, 'feat', 1 FROM track WHERE id = 1;
            """);
        ShellHarness.PumpUntil(() => h.NowPlaying.ArtistItems(h.View.Sheets, h.Get<Button>("NowPlayingMenuButton")).Count > 0);
        h.Click("NowPlayingMenuButton");
        h.Click(Row(h, "Исключить исполнителя"));
        h.Click(Row(h, "Гость"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Library.Count("SELECT target_id FROM feedback WHERE kind = 'never'"), Is.EqualTo(900));
    }

    [AvaloniaTest]
    public async Task ATrackTheOwnerChoseHasNoWhyAndNotNowDoesNotSkipIt()
    {
        await using var h = await RadioAsync();
        h.Playback.StartAlbum(4);
        ShellHarness.PumpUntil(() => h.Session.Current?.TrackId == 5);
        Assert.That(h.NowPlaying.Why, Is.Null);
        Assert.That(h.Get<Button>("MoreLikeButton").IsEffectivelyVisible, Is.False);

        await h.Recommendations!.ReactAsync(5, TasteReaction.NotNow, "test");
        Assert.That(h.Playback.State.Queue.Current!.TrackId, Is.EqualTo(5));
    }

    [AvaloniaTest]
    public async Task TheSessionIsSwitchedInTheMenuAndMarkedOnTheScreen()
    {
        await using var h = await RadioAsync();
        var label = h.Get<Border>("SessionExcludedLabel");
        Assert.That(label.IsVisible, Is.False);

        h.Click("NowPlayingMenuButton");
        h.Click(Row(h, "Не учитывать эту сессию"));
        Assert.That(label.IsVisible, Is.True);
        Assert.That(((TextBlock)label.Child!).Text, Is.EqualTo("Сессия не учитывается"));

        h.Click("NowPlayingMenuButton");
        h.Click(Row(h, "Не учитывать эту сессию, включено"));
        Assert.That(label.IsVisible, Is.False);

        h.Recommendations!.Session.Set(true);
        h.Pump();
        Assert.That(label.IsVisible, Is.True);
        h.Playback.Clock.Advance(TimeSpan.FromHours(2.1));
        ShellHarness.PumpUntil(() => !label.IsVisible);
        Assert.That(label.IsVisible, Is.False, "two hours without music end the mode");
    }

    [AvaloniaTest]
    public async Task TheMenuOfHomeHasTheSliderAndTheSession()
    {
        await using var h = ShellHarness.Create(recommendations: true);
        h.Click("HomeMenuButton");
        Slider? slider = null;
        ShellHarness.PumpUntil(() => (slider = Sheet<Slider>(h, _ => true)) is not null);

        Assert.That(AutomationProperties.GetName(slider!), Is.EqualTo("Знакомое\u00a070\u00a0%, новое\u00a030\u00a0%"));
        var range = (IRangeValueProvider)ControlAutomationPeer.CreatePeerForElement(slider!);
        Assert.That((range.Minimum, range.Maximum, range.SmallChange, range.Value), Is.EqualTo((0.0, 100.0, 10.0, 30.0)));
        range.SetValue(range.Value + range.SmallChange);
        Assert.That(AutomationProperties.GetName(slider!), Is.EqualTo("Знакомое\u00a060\u00a0%, новое\u00a040\u00a0%"));
        Assert.That(h.Recommendations!.Settings.Get(RecommendationSettings.Novelty), Is.EqualTo(40));

        h.Click(Row(h, "Больше нового"));
        Assert.That(Sheet<TextBlock>(h, t => t.Name == "NoveltyValue")!.Text, Is.EqualTo("Знакомое\u00a050\u00a0%, новое\u00a050\u00a0%"));
        slider!.Value = 100;
        Assert.That(Row(h, "Больше нового").IsEnabled, Is.False);

        h.Click(Row(h, "Не учитывать эту сессию"));
        Assert.That(h.Recommendations.Session.IsActive, Is.True);
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Сессия не учитывается"));
        h.Click("HomeMenuButton");
        Assert.That(Row(h, "Не учитывать эту сессию, включено"), Is.Not.Null);
        h.Shell.HandleBack();
        h.Pump();
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(h.Shell.SelectedTab.Stack.Top, Is.SameAs(h.Shell.SelectedTab.Stack.Root));
        h.Snackbars.Activate(h.Snackbars.Current!);
        Assert.That(h.Recommendations.Session.IsActive, Is.False);
    }

    [AvaloniaTest]
    public async Task HomeMenuDismissesOnShadeAndDownwardSwipeWithoutChangingTabs()
    {
        await using var h = ShellHarness.Create(recommendations: true);
        h.Click("HomeMenuButton");
        using (var tap = h.Window.TouchBegin(new Point(120, 120)))
            h.Window.TouchEnd(tap, new Point(120, 120));
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        h.Click("HomeMenuButton");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        h.Pump();
        var sheet = h.View.Sheets.Current!;
        var start = new Point(180, h.BoundsInWindow(sheet).Top + 9);
        var end = start + new Vector(0, sheet.Bounds.Height * .45);
        using var finger = h.Window.TouchBegin(start);
        h.Window.TouchMove(finger, start + new Vector(0, 8));
        h.Window.TouchMove(finger, end);
        h.Window.TouchEnd(finger, end);
        Assert.That(h.View.Sheets.IsOpen, Is.False);
        Assert.That(h.Shell.SelectedTab.Id, Is.EqualTo(PocketMusic.Shell.TabId.Home));
    }

    [AvaloniaTest]
    public async Task WithoutRecommendationsTheHomeHasNoMenu()
    {
        await using var h = ShellHarness.Create();
        Assert.That(h.Get<Button>("HomeMenuButton").IsVisible, Is.False);
    }
}
