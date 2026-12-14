using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// Hiding single tracks of an album on its page, and their return.
/// </summary>
public sealed partial class LibraryScreenTests
{
    // Album 1 of the twelve tracks has 4 and 10 on the first disc, 1 and 7 on the second.
    private ShellHarness OpenAlbum(double scale = 1)
    {
        var h = Start(12, height: 1600, scale: scale);
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Диск 1");
        h.View.FinishTransitions();
        h.Pump();
        return h;
    }

    private static TrackRow? Row(ShellHarness h, long id) => Find<TrackRow>(Screen(h), row => row.Tag is ListRow shown && shown.Id == id);

    private static void Swipe(ShellHarness h, long id, double share)
    {
        var bounds = h.BoundsInWindow(Row(h, id)!);
        var from = bounds.Center;
        var to = new Point(from.X + bounds.Width * share, from.Y);
        h.Window.MouseDown(from, MouseButton.Left);
        h.Window.MouseMove(new Point((from.X + to.X) / 2, from.Y));
        h.Window.MouseMove(to);
        h.Window.MouseUp(to, MouseButton.Left);
        h.Pump();
    }

    private static List<long> Hidden(ShellHarness h) => h.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT id FROM track WHERE hidden_at IS NOT NULL ORDER BY id", r => r.GetInt64(0)));

    private static TextBlock Facts(ShellHarness h) => Find<TextBlock>(Screen(h), t => t.Text?.StartsWith("Альбом · ", StringComparison.Ordinal) == true)!;

    private static void Settled(ShellHarness h, Func<bool> shown, string what)
    {
        ShellHarness.RunUntil(shown);
        Assert.That(shown(), Is.True, what);
    }

    [AvaloniaTest]
    public async Task ASwipeToTheLeftHidesATrackOfAnAlbumAndItsRowInTheFoldReturnsIt()
    {
        await using var h = OpenAlbum();
        var cover = Find<Artwork>(Screen(h), art => art.Width == 220)!;
        Assert.That(Find<Control>(Screen(h), c => c.Name == "HiddenTracks"), Is.Null, "nothing is hidden, nothing is said about it");

        // The shelf of the other albums under the tracks moves and is not taken off the page: its covers would blink.
        var shelf = Find<Shelf>(Screen(h), _ => true)!;
        var detached = 0;
        shelf.DetachedFromVisualTree += (_, _) => detached++;
        cover.DetachedFromVisualTree += (_, _) => detached++;

        Swipe(h, 4, -.1);
        Assert.That(Hidden(h), Is.Empty, "a short swipe");
        Swipe(h, 4, -.45);
        Settled(h, () => Row(h, 4) is null && Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 1") is not null, "the fold of the hidden tracks");
        Assert.That(Hidden(h), Is.EqualTo(new[] { 4L }));
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Скрыто"));
        Assert.That(Facts(h).Text, Does.Contain("3 трека"));
        Assert.That(Find<Artwork>(Screen(h), art => art.Width == 220), Is.SameAs(cover), "the header is not built anew");

        var fold = Find<ItemSurface>(Screen(h), c => c.Name == "HiddenTracks")!;
        Assert.That((AutomationProperties.GetName(fold), AutomationProperties.GetItemStatus(fold)), Is.EqualTo(("Скрыто: 1", "свёрнуто")));
        Assert.That(fold.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        h.Click(fold);
        Settled(h, () => Row(h, 4) is not null, "the hidden row");
        Assert.That(AutomationProperties.GetItemStatus(fold), Is.EqualTo("развёрнуто"));
        Assert.That(Find<Button>(Screen(h), b => b.Name == "UnhideAll"), Is.Null, "one track has its own button");
        var row = Row(h, 4)!;
        Assert.That(row.Model.UnavailableReason, Is.EqualTo("Скрыт"));
        var returns = Find<Button>(row, b => b.Name == "TrackRowInlineAction")!;
        Assert.That((AutomationProperties.GetName(returns), returns.Content), Is.EqualTo(("Вернуть, Song 000004", "Вернуть")));
        Assert.That((row.Opacity, Find<TextBlock>(row, t => t.Text == "Song 000004")!.Opacity), Is.EqualTo((1, .5)), "the row is pale, its button is not");
        Assert.That(returns.Bounds.Height, Is.GreaterThanOrEqualTo(48));

        await h.Library.Commands.HideTracksAsync([7]);
        Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 2") is not null && Row(h, 7) is not null, "one more");
        await h.Library.Commands.UnhideTracksAsync([7]);
        Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 1") is not null, "one less");
        Assert.That(detached, Is.Zero);
        row = Row(h, 4)!;

        // A touch opens the menu and plays nothing; a swipe to the right does not queue it.
        Swipe(h, 4, .45);
        h.Click(Find<ItemSurface>(row, _ => true)!);
        Assert.That(h.Playback.Calls, Is.Empty);
        Assert.That(Button(h.View.Sheets, "Вернуть"), Is.Not.Null);
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        h.Pump();

        Swipe(h, 4, -.45);
        Settled(h, () => Hidden(h).Count == 0 && Find<Control>(Screen(h), c => c.Name == "HiddenTracks") is null, "the track is back");
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Возвращено"));
        Assert.That(Facts(h).Text, Does.Contain("4 трека"));
        h.Snackbars.Activate(h.Snackbars.Current);
        Settled(h, () => Hidden(h).SequenceEqual([4L]) && Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 1") is not null, "the undo of the return");
        Settled(h, () => Row(h, 4) is { Model.UnavailableReason: not null }, "the fold stays open while the page lives");
    }

    [AvaloniaTest]
    public async Task TheFoldOpensAndClosesWithoutReadingThePageAgain()
    {
        await using var h = OpenAlbum();
        await h.Library.Commands.HideTracksAsync([4, 7]);
        Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 2") is not null && Screen(h).Quiet, "the fold");
        var loads = Screen(h).LoadsFinished;
        var shelf = Find<Shelf>(Screen(h), _ => true)!;
        var detached = 0;
        shelf.DetachedFromVisualTree += (_, _) => detached++;
        var fold = Find<ItemSurface>(Screen(h), c => c.Name == "HiddenTracks")!;
        for (var i = 0; i < 2; i++)
        {
            h.Click(fold);
            Settled(h, () => Row(h, 4) is not null && Row(h, 7) is not null && Find<Button>(Screen(h), b => b.Name == "UnhideAll") is not null, "the hidden rows");
            Assert.That(h.BoundsInWindow(Row(h, 4)!).Y, Is.GreaterThan(h.BoundsInWindow(fold).Y).And.LessThan(h.BoundsInWindow(shelf).Y));
            h.Click(fold);
            Settled(h, () => Row(h, 4) is null && Row(h, 7) is null && Find<Button>(Screen(h), b => b.Name == "UnhideAll") is null, "the closed fold");
            Assert.That(Row(h, 10), Is.Not.Null);
        }

        Assert.That((Screen(h).LoadsFinished - loads, detached), Is.EqualTo((0, 0)));
    }

    [AvaloniaTest]
    public async Task TheMenuHidesTheOtherTracksWithOneUndoThatKeepsWhatWasHiddenBefore()
    {
        await using var h = OpenAlbum();
        await h.Library.Commands.HideTracksAsync([7]);
        Settled(h, () => Row(h, 7) is null, "the hidden track");
        h.Click(Button(Row(h, 10)!, string.Format(Strings.More, "Song 000010")));
        h.Click(Button(h.View.Sheets, "Скрыть остальные треки"));
        Settled(h, () => Row(h, 4) is null && Row(h, 1) is null, "the other tracks");
        Assert.That(Hidden(h), Is.EqualTo(new[] { 1L, 4, 7 }));
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Скрыто 2 трека"));
        h.Click(Button(Row(h, 10)!, string.Format(Strings.More, "Song 000010")));
        h.View.FinishTransitions();
        Assert.That(Button(h.View.Sheets, "Скрыть"), Is.Not.Null);
        Assert.That(Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b) == "Скрыть остальные треки"), Is.Null, "there are no others left");
        h.Shell.HandleBack();

        h.Snackbars.Activate(h.Snackbars.Current);
        Settled(h, () => Row(h, 4) is not null && Row(h, 1) is not null, "the undo");
        Assert.That(Hidden(h), Is.EqualTo(new[] { 7L }));
    }

    [AvaloniaTest]
    public async Task AnAlbumWithAllTracksHiddenKeepsItsPageAndReturnsThemTogether()
    {
        await using var h = OpenAlbum();
        var cover = Find<Artwork>(Screen(h), art => art.Width == 220)!;
        await h.Library.Commands.HideTracksAsync([1, 4, 7, 10]);
        Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 4") is not null, "the fold");
        Assert.That(Facts(h).Text, Does.Contain("Все треки скрыты"));
        Assert.That(Find<EmptyState>(Screen(h), _ => true), Is.Null);
        Assert.That(Find<Artwork>(Screen(h), art => art.Width == 220), Is.SameAs(cover));
        Assert.That((Button(Screen(h), "Играть").IsEffectivelyEnabled, Button(Screen(h), "Перемешать").IsEffectivelyEnabled), Is.EqualTo((false, false)));

        h.Click(Find<ItemSurface>(Screen(h), c => c.Name == "HiddenTracks")!);
        Settled(h, () => Row(h, 1) is not null, "the hidden rows");
        Assert.That(Screen(h).Model.HiddenOpen, Is.True);
        h.Click(Button(Screen(h), "Вернуть все"));
        Settled(h, () => Hidden(h).Count == 0 && Row(h, 1) is { Model.UnavailableReason: null }, "all tracks are back");
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Возвращено 4 трека"));
        Assert.That(Button(Screen(h), "Играть").IsEffectivelyEnabled, Is.True);
        h.Snackbars.Activate(h.Snackbars.Current);
        Settled(h, () => Hidden(h).Count == 4, "one undo for all");
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task UndoReturningTracksRestoresBothAlbumAndIndividualHiding(bool all)
    {
        await using var h = OpenAlbum();
        await h.Library.Commands.HideTracksAsync([4, 7]);
        await h.Library.Commands.HideReleaseAsync(1);
        if (all) await actions.UnhideAlbumAsync(1);
        else await actions.UnhideAsync([4], 1);
        Assert.That(await actions.Catalogue.IsAlbumHiddenAsync(1), Is.False);
        Assert.That(Hidden(h), Is.EqualTo(all ? Array.Empty<long>() : new[] { 1L, 7, 10 }));

        h.Snackbars.Activate(h.Snackbars.Current!);
        ShellHarness.RunUntil(() => Hidden(h).Contains(4));
        Assert.That(await actions.Catalogue.IsAlbumHiddenAsync(1), Is.True);
        Assert.That(Hidden(h), Is.EqualTo(new[] { 4L, 7 }));
    }

    [AvaloniaTest]
    public async Task OneTrackOfAnAlbumHiddenAsAWholeReturnsAlone()
    {
        await using var h = OpenAlbum();
        await h.Library.Commands.HideReleaseAsync(1);
        Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 4") is not null, "the fold");
        h.Click(Find<ItemSurface>(Screen(h), c => c.Name == "HiddenTracks")!);
        Settled(h, () => Row(h, 10) is not null, "the hidden rows");
        Swipe(h, 10, -.45);
        Settled(h, () => Row(h, 10) is { Model.UnavailableReason: null }, "the returned track");
        Assert.That(Hidden(h), Is.EqualTo(new[] { 1L, 4, 7 }));
        Assert.That(Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 3"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task OnlyThePageOfAnAlbumHidesBySwipeAndTheSelectionHasNoFold()
    {
        await using var h = OpenAlbum();
        await h.Library.Commands.HideTracksAsync([7]);
        Settled(h, () => Find<Control>(Screen(h), c => c.Name == "HiddenTracks") is not null, "the fold");
        h.Click(Button(Screen(h), "Ещё"));
        h.Click(Button(h.View.Sheets, "Выбрать"));
        Rendered(h, "Выбрано 0");
        Assert.That(Find<Control>(Screen(h), c => c.Name == "HiddenTracks"), Is.Null);
        h.Shell.HandleBack();
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "11 треков · 11 мин");
        h.Pump();
        Swipe(h, 1, -.45);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        Assert.That(Hidden(h), Is.EqualTo(new[] { 7L }));
        Swipe(h, 1, .45);
        Settled(h, () => h.Playback.Calls.Contains("AddToEnd(1)"), "a swipe to the right goes into the queue");
    }
}
