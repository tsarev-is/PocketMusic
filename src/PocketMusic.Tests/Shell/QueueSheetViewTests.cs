using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The queue sheet over the real queue logic of the playback service.
/// </summary>
public sealed class QueueSheetViewTests
{
    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task ManualAndSource_InOrder_WithTheSubheadingAndTheTotal_AndTouchesJump(int corner)
    {
        await using var shell = ShellHarness.Create();
        var (manual, _) = ManualAndAlbum(shell);
        OpenQueue(shell);

        var kinds = shell.Queue.Rows.Select(r => r.Kind).Distinct().ToList();
        Assert.That(kinds, Is.EqualTo(new[]
        {
            QueueRowKind.HistoryHeader, QueueRowKind.CurrentHeader, QueueRowKind.Current, QueueRowKind.UpcomingHeader,
            QueueRowKind.Manual, QueueRowKind.SourceHeader, QueueRowKind.Source, QueueRowKind.AutoplayHeader,
        }));
        Assert.That(shell.Queue.Rows.Count(r => r.Kind == QueueRowKind.Manual), Is.EqualTo(2));
        Assert.That(shell.Get<TextBlock>("SourceSubheading").Text, Is.EqualTo("Из альбома „Альбом“"));
        Assert.That(shell.Get<TextBlock>("QueueTotal").Text, Does.StartWith("12 треков · "));
        Assert.That(shell.Queue.IsHistoryExpanded, Is.False);
        Assert.That(shell.Queue.CurrentRowIndex, Is.EqualTo(shell.Queue.Rows.ToList().FindIndex(r => r.Kind == QueueRowKind.Current)));

        // «Было» opens and a touch plays from the history.
        shell.Click("HistoryHeader");
        var history = shell.Queue.Rows.First(r => r.Kind == QueueRowKind.History);
        DesignControlTests.TapRowCorner(shell.Window, Row(shell, history.EntryId), corner);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Contains($"JumpTo({history.EntryId})"));
        Assert.That(shell.Playback.Calls, Does.Contain($"JumpTo({history.EntryId})"));

        // A touch in «Далее» plays that row.
        var next = shell.Queue.Rows.First(r => r.Kind == QueueRowKind.Manual);
        shell.Click(Row(shell, next.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueuePlay"));
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Contains($"JumpTo({next.EntryId})"));
        Assert.That(shell.Session.Current?.TrackId, Is.EqualTo(manual[0]));
    }

    [AvaloniaTest]
    public async Task RowMenu_HidesUpOnTheFirstRowAndDownOnTheLast_AndASwipeOfARowDoesNothing()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        OpenQueue(shell);
        var upcoming = shell.Queue.Rows.Where(r => r.IsUpcoming).ToList();

        Assert.That(MenuItems(shell, upcoming[0].EntryId), Is.EqualTo(new[] { "QueueRemove", "QueueMoveDown" }));
        Assert.That(MenuItems(shell, upcoming[1].EntryId), Is.EqualTo(new[] { "QueueRemove", "QueueMoveUp", "QueueMoveDown" }));
        Assert.That(MenuItems(shell, upcoming[^1].EntryId), Is.EqualTo(new[] { "QueueRemove", "QueueMoveUp" }));

        var calls = shell.Playback.Calls.Count;
        var row = shell.BoundsInWindow(Row(shell, upcoming[1].EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueuePlay"));
        shell.Window.MouseDown(row.Center, MouseButton.Left);
        shell.Window.MouseMove(row.Center + new Vector(row.Width * .6, 0));
        shell.Window.MouseUp(row.Center + new Vector(row.Width * .6, 0), MouseButton.Left);
        shell.Pump();
        Assert.That(shell.Playback.Calls.Skip(calls).ToList(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task DraggingTheFifthRowToTheSecondPlace_SendsOneMove_WithThreeTicks()
    {
        await using var shell = ShellHarness.Create(tracks: 8);
        shell.StartAlbum();
        OpenQueue(shell);
        var upcoming = shell.Queue.Rows.Where(r => r.IsUpcoming).ToList();
        var fifth = upcoming[4];
        var handle = Handle(shell, fifth.EntryId);
        var start = shell.BoundsInWindow(handle).Center;
        var height = Row(shell, fifth.EntryId).Bounds.Height;
        shell.Haptics.Performed.Clear();

        shell.Window.MouseDown(start, MouseButton.Left);
        for (var step = 1; step <= 6; step++)
        {
            shell.Window.MouseMove(start - new Vector(0, height * 3 * step / 6));
        }

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("Move")), Is.Empty, "nothing moves before the drop");
        shell.Window.MouseUp(start - new Vector(0, height * 3), MouseButton.Left);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Any(c => c.StartsWith("Move")));

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("Move")).ToList(), Is.EqualTo(new[] { $"Move({fifth.EntryId}→1)" }));
        Assert.That(shell.Haptics.Performed, Is.EqualTo(new[] { Haptic.LongPress, Haptic.Tick, Haptic.Tick, Haptic.Tick }));
        Assert.That(shell.Session.Queue.Upcoming.ElementAt(1).EntryId, Is.EqualTo(fifth.EntryId));
    }

    [AvaloniaTest]
    public async Task DraggingToTheBottomEdge_ScrollsTheList_AndTheRowStaysUnderTheFinger()
    {
        await using var shell = ShellHarness.Create(tracks: 40);
        shell.StartAlbum();
        OpenQueue(shell);
        var first = shell.Queue.Rows.First(r => r.IsUpcoming);
        var row = Row(shell, first.EntryId);
        var start = shell.BoundsInWindow(Handle(shell, first.EntryId)).Center;
        var body = shell.View.Sheets.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is QueueSheetView);
        var viewport = shell.BoundsInWindow(body);
        var edge = new Point(start.X, viewport.Bottom - 16);

        var before = body.Offset.Y;
        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(new Point(start.X, (start.Y + edge.Y) / 2));
        shell.Window.MouseMove(edge);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(300));
        shell.Pump();

        Assert.That(body.Offset.Y, Is.GreaterThan(before + 100), "the list scrolls by itself at the edge");
        Assert.That(((Panel)row).Background, Is.Not.Null, "the lifted row has a surface of its own");
        Assert.That(shell.BoundsInWindow(row).Center.Y, Is.EqualTo(edge.Y).Within(row.Bounds.Height / 2), "the row stays under the finger");

        // Away from the edge the list stops, so the drop is measured where it happens.
        var drop = new Point(start.X, (viewport.Top + viewport.Bottom) / 2);
        shell.Window.MouseMove(drop);
        shell.Pump();
        Assert.That(shell.BoundsInWindow(row).Center.Y, Is.EqualTo(drop.Y).Within(row.Bounds.Height / 2));
        var under = shell.Queue.Rows.Where(r => r.IsUpcoming && r.EntryId != first.EntryId)
            .First(r => shell.Find<Control>("QueueRow" + r.EntryId) is { } other && other.IsEffectivelyVisible && shell.BoundsInWindow(other).Bottom > drop.Y);

        shell.Window.MouseUp(drop, MouseButton.Left);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Any(c => c.StartsWith("Move")));

        Assert.That(((Panel)row).Background, Is.Null, "dropped, it is a plain row again");
        var landed = shell.Session.Queue.Upcoming.Select(e => e.EntryId).ToList().IndexOf(first.EntryId);
        Assert.That(landed, Is.EqualTo(under.UpcomingIndex).Within(1), "it lands where the finger is");
    }

    [AvaloniaTest]
    public async Task TheQueueChangesDuringADrag_TheDropMovesTheDraggedEntryNextToTheRowItWasDroppedOn()
    {
        await using var shell = ShellHarness.Create(tracks: 8);
        shell.StartAlbum();
        OpenQueue(shell);
        var upcoming = shell.Queue.Rows.Where(r => r.IsUpcoming).ToList();
        var fifth = upcoming[4];
        var start = shell.BoundsInWindow(Handle(shell, fifth.EntryId)).Center;
        var height = Row(shell, fifth.EntryId).Bounds.Height;

        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(start - new Vector(0, height * 1.5));
        shell.Window.MouseMove(start - new Vector(0, height * 3));

        // The first row of «Далее» leaves under the finger: the other rows keep their controls and the drag goes on.
        shell.Playback.Engine.Remove(upcoming[0].EntryId);
        shell.Pump();
        Assert.That(shell.Find<Control>("QueueRow" + fifth.EntryId), Is.Not.Null);
        shell.Window.MouseUp(start - new Vector(0, height * 3), MouseButton.Left);
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Any(c => c.StartsWith("Move")));

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("Move")).ToList(), Is.EqualTo(new[] { $"Move({fifth.EntryId}→0)" }));
        Assert.That(shell.Session.Queue.Upcoming.Select(e => e.EntryId).Take(2), Is.EqualTo(new[] { fifth.EntryId, upcoming[1].EntryId }));
    }

    [AvaloniaTest]
    [TestCase("down")]
    [TestCase("up")]
    [TestCase("reverse")]
    [TestCase("swap ends")]
    public async Task ReorderingALongQueueSendsOneChangeAndKeepsRowData(string change)
    {
        await using var shell = ShellHarness.Create();
        var rows = shell.Queue.Rows;
        var original = Enumerable.Range(1, 300).Select(i => new QueueRow(QueueRowKind.Source, "Track", EntryId: i)).ToArray();
        foreach (var row in original) rows.Add(row);
        var order = change switch
        {
            "down" => original.Skip(1).Append(original[0]),
            "up" => original.SkipLast(1).Prepend(original[^1]),
            "swap ends" => original.Skip(1).SkipLast(1).Prepend(original[^1]).Append(original[0]),
            _ => original.Reverse(),
        };
        var next = order.Select((r, i) => r with { UpcomingIndex = i }).ToList();
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        var reads = 0;
        KeyedRows.Apply(rows, next, row => { reads++; return row.Key; }, (a, b) => a.LooksLike(b), (a, b) => a.TakePlaceOf(b));

        Assert.That(changes, Has.Count.EqualTo(1));
        if (change is "down" or "up") Assert.That(changes.Single(), Is.EqualTo(NotifyCollectionChangedAction.Move));
        Assert.That(reads, Is.LessThan(original.Length * 10));
        Assert.That(rows.Zip(order).All(pair => ReferenceEquals(pair.First, pair.Second)), Is.True);
        Assert.That(rows.Select(r => r.UpcomingIndex), Is.EqualTo(Enumerable.Range(0, original.Length)));
    }

    [AvaloniaTest]
    public async Task MoveUp_KeepsTheControlsOfTheOtherRows_AnnouncesThePosition_AndKeepsTheFocusOnTheRow()
    {
        await using var shell = ShellHarness.Create(tracks: 8);
        shell.StartAlbum();
        OpenQueue(shell);
        var upcoming = shell.Queue.Rows.Where(r => r.IsUpcoming).ToList();
        var controls = upcoming.ToDictionary(r => r.EntryId, r => Row(shell, r.EntryId));
        var fifth = upcoming[4];

        // «Выше» chosen from the keyboard: the focus comes back with its ring.
        shell.Window.KeyPress(Avalonia.Input.Key.Down, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.ArrowDown, null);
        shell.Queue.MoveUp(shell.Queue.Rows.Single(r => r.EntryId == fifth.EntryId));
        ShellHarness.PumpUntil(() => shell.Session.Queue.Upcoming.ElementAt(3).EntryId == fifth.EntryId);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        shell.Pump();

        foreach (var row in upcoming.Where(r => r.EntryId != fifth.EntryId))
        {
            Assert.That(Row(shell, row.EntryId), Is.SameAs(controls[row.EntryId]), $"row {row.EntryId}");
        }

        Assert.That(shell.Queue.Rows.Single(r => r.EntryId == fifth.EntryId).UpcomingIndex, Is.EqualTo(3));
        Assert.That(shell.Queue.Rows.Single(r => r.EntryId == upcoming[3].EntryId).UpcomingIndex, Is.EqualTo(4));
        Assert.That(shell.Announcer.Messages, Has.Some.Contains("4"));
        var focused = shell.Window.FocusManager!.GetFocusedElement() as Visual;
        Assert.That(focused is not null && Row(shell, fifth.EntryId).IsVisualAncestorOf(focused), Is.True, $"focus on {focused}");
        Assert.That(((Control)focused!).Classes.Contains(":focus-visible"), Is.True, "after the keyboard the ring shows");
    }

    [AvaloniaTest]
    public async Task RemoveFromTheRowMenu_PutsTheFocusOnTheRowThatTookItsPlace_AndAtTheEndOnTheRowAbove()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        OpenQueue(shell);
        var upcoming = shell.Queue.Rows.Where(r => r.IsUpcoming).ToList();

        void RemoveByMenu(QueueRow row)
        {
            shell.Click(Row(shell, row.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu"));
            ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);
            shell.Click(MenuButtons(shell).Single(b => b.Name == "QueueRemove"));
            ShellHarness.PumpUntil(() => shell.Session.Queue.Entries.All(e => e.EntryId != row.EntryId));
            ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
            shell.Pump();
        }

        bool FocusIn(QueueRow row) =>
            shell.Window.FocusManager!.GetFocusedElement() is Visual focused && Row(shell, row.EntryId).IsVisualAncestorOf(focused);

        RemoveByMenu(upcoming[0]);
        Assert.That(FocusIn(upcoming[1]), Is.True, "the next row took the place of the removed one");
        var focused = (Button)shell.Window.FocusManager!.GetFocusedElement()!;
        Assert.That(focused.Classes.Contains(":focus-visible"), Is.False, "no focus ring after a touch or a TalkBack gesture");

        RemoveByMenu(upcoming[2]);
        Assert.That(FocusIn(upcoming[1]), Is.True, "the last row is gone: the row above");
    }

    [AvaloniaTest]
    public async Task ALostCapture_CancelsTheDrag_WithoutCommands()
    {
        await using var shell = ShellHarness.Create(tracks: 8);
        shell.StartAlbum();
        OpenQueue(shell);
        var fifth = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(4);
        var start = shell.BoundsInWindow(Handle(shell, fifth.EntryId)).Center;
        var height = Row(shell, fifth.EntryId).Bounds.Height;

        shell.Window.MouseDown(start, MouseButton.Left);
        shell.Window.MouseMove(start - new Vector(0, height * 2));

        // A call or another app takes the pointer.
        shell.Get<QueueSheetView>("QueueList").CancelDrag();
        shell.Window.MouseUp(start - new Vector(0, height * 2), MouseButton.Left);
        shell.Pump();

        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("Move")), Is.Empty);
        Assert.That(shell.Session.Queue.Upcoming.ElementAt(4).EntryId, Is.EqualTo(fifth.EntryId));
    }

    [AvaloniaTest]
    public async Task Remove_ThenAddAnother_ThenUndo_PutsTheRemovedBack_AndKeepsTheAdded()
    {
        await using var shell = ShellHarness.Create(tracks: 6);
        shell.StartAlbum();
        OpenQueue(shell);
        var before = shell.Session.Queue.Upcoming.Select(e => e.TrackId).ToList();
        var second = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);

        OpenMenu(shell, second.EntryId);
        shell.Click(Menu(shell, "QueueRemove"));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current?.Operation is not null);
        var undo = shell.Snackbars.Current!;
        Assert.That(shell.Session.Queue.Upcoming.Select(e => e.TrackId), Does.Not.Contain(before[1]));

        shell.Playback.Engine.Insert([42], false, null);
        ShellHarness.PumpUntil(() => shell.Session.Queue.Upcoming.Any(e => e.TrackId == 42));
        undo.Operation!.Undo();
        ShellHarness.PumpUntil(() => shell.Session.Queue.Upcoming.Any(e => e.TrackId == before[1]));

        // The added track stays at the end of the part added by hand, before the rest of the album; the removed one is back
        // between its old neighbours.
        Assert.That(shell.Session.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(new long[] { 42 }.Concat(before)));
        Assert.That(undo.Text, Is.EqualTo("Убрано из очереди"));
    }

    [AvaloniaTest]
    public async Task Clear_KeepsTheCurrentAndTheHistory_AndUndoBringsUpcomingBack()
    {
        await using var shell = ShellHarness.Create(tracks: 6);
        shell.StartAlbum();
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 2);
        OpenQueue(shell);
        var upcoming = shell.Session.Queue.Upcoming.Select(e => e.TrackId).ToList();
        var history = shell.Session.Queue.History.Select(e => e.TrackId).ToList();

        shell.Click("QueueClear");
        ShellHarness.PumpUntil(() => !shell.Session.Queue.Upcoming.Any());

        Assert.That(shell.Session.Current?.TrackId, Is.EqualTo(2));
        Assert.That(shell.Session.Queue.History.Select(e => e.TrackId), Is.EqualTo(history));
        ShellHarness.PumpUntil(() => shell.Find<TextBlock>("NothingNext") is not null);
        Assert.That(shell.Get<TextBlock>("NothingNext").Text, Is.EqualTo("Дальше ничего нет"));
        Assert.That(shell.Get<Button>("QueueClear").IsVisible, Is.False);
        Assert.That(shell.Queue.Rows.Single(r => r.Kind == QueueRowKind.Empty).Secondary, Is.EqualTo("Свайп вправо добавляет трек в конец очереди"));

        shell.Snackbars.Current!.Operation!.Undo();
        ShellHarness.PumpUntil(() => shell.Session.Queue.Upcoming.Any());
        Assert.That(shell.Session.Queue.Upcoming.Select(e => e.TrackId), Is.EqualTo(upcoming));
    }

    [AvaloniaTest]
    public async Task WrappedPlaylistActionLinesStartUnderTheQueueTotal()
    {
        await using var shell = ShellHarness.Create(tracks: 3, width: 320, fontScale: 1.5);
        shell.StartAlbum();
        OpenQueue(shell);

        var label = shell.Get<Button>("QueueSave").GetVisualDescendants().OfType<TextBlock>().Single();
        Assert.That(label.TextLayout.TextLines.Count, Is.GreaterThan(1));
        foreach (var line in label.TextLayout.TextLines)
            Assert.That(shell.BoundsInWindow(label).Left + line.Start,
                Is.EqualTo(shell.BoundsInWindow(shell.Get<TextBlock>("QueueTotal")).Left).Within(1));
    }

    [AvaloniaTest]
    public async Task TheArrowOfTheHistoryTurnsWithIt()
    {
        await using var shell = ShellHarness.Create();
        ManualAndAlbum(shell);
        OpenQueue(shell);
        (string? Arrow, string? Status) Shown()
        {
            var header = shell.Get<Button>("HistoryHeader");
            return (header.GetVisualDescendants().OfType<PmIcon>().Single().Text, AutomationProperties.GetItemStatus(header));
        }

        Assert.That(Shown(), Is.EqualTo((Icons.ExpandMore, "свёрнуто")));
        shell.Click("HistoryHeader");
        shell.Pump();
        Assert.That(Shown(), Is.EqualTo((Icons.ExpandLess, "развёрнуто")));
        shell.Click("HistoryHeader");
        shell.Pump();
        Assert.That(Shown(), Is.EqualTo((Icons.ExpandMore, "свёрнуто")));
    }

    [AvaloniaTest]
    public async Task AQueueThatCouldNotBeSavedSaysSo()
    {
        await using var shell = ShellHarness.Create(tracks: 3);
        shell.StartAlbum();
        shell.Playback.Playlists.Fails = true;
        shell.Queue.Save!.Name = "Дорога";

        await shell.Queue.Save.SaveAsync();
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        Assert.That(shell.Snackbars.Current?.Text, Is.EqualTo("Не удалось сохранить. Попробуйте ещё раз"));
    }

    [AvaloniaTest]
    public async Task ASavedQueueThatCannotBeFoundAgainIsStillSaved()
    {
        await using var shell = ShellHarness.Create(tracks: 3);
        shell.StartAlbum();
        var save = new SaveQueueViewModel(shell.Session, new MemoryPlaylists(shell.Playback) { Fails = true }, shell.Navigator, shell.Snackbars) { Name = "Дорога" };

        await save.SaveAsync();
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);

        Assert.That((shell.Snackbars.Current?.Text, shell.Snackbars.Current?.ActionLabel), Is.EqualTo(("Сохранено в „Дорога“", (string?)null)));
        Assert.That(shell.Playback.Playlists.Saved.Select(saved => saved.Name), Is.EqualTo(new[] { "Дорога" }));
    }

    [AvaloniaTest]
    public async Task SaveAsPlaylist_NeedsAName_SavesTheQueue_AndOpenOpensThePlaylist()
    {
        await using var shell = ShellHarness.Create(tracks: 3);
        shell.StartAlbum();
        OpenQueue(shell);

        var action = shell.Get<Button>("QueueSave");
        var label = action.GetVisualDescendants().OfType<TextBlock>().Single();
        Assert.That(shell.BoundsInWindow(label).Left, Is.EqualTo(shell.BoundsInWindow(shell.Get<TextBlock>("QueueTotal")).Left).Within(1));
        Assert.That(action.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        shell.Click("QueueSave");
        var name = shell.Get<TextBox>("PlaylistNameBox");
        var save = shell.Get<Button>("PlaylistSaveButton");
        Assert.That(save.IsEnabled, Is.False);
        Assert.That(name.PlaceholderText, Is.EqualTo("Название"));
        Assert.That(name.IsFocused, Is.True);
        Assert.That(shell.Get<TextBlock>("PlaylistNameHint").IsVisible, Is.False);

        name.Text = "   ";
        shell.Pump();
        Assert.That(save.IsEnabled, Is.False);

        name.Text = "Дорога";
        shell.Pump();
        Assert.That(save.IsEnabled, Is.True);
        shell.Window.KeyPress(Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => shell.Snackbars.Current?.ActionLabel == "Открыть");

        Assert.That(shell.Playback.Calls, Does.Contain("SaveQueueAsPlaylist(Дорога)"));
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("Сохранено в „Дорога“"));

        shell.Snackbars.Current.Action!();
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PlaylistRef(100)));
    }

    /// <summary>
    /// History of two album tracks, the current one, two tracks added by hand and the rest of the album.
    /// </summary>
    internal static (long[] Manual, long Current) ManualAndAlbum(ShellHarness shell)
    {
        shell.StartAlbum();
        shell.Playback.Engine.Next();
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 3);
        long[] manual = [11, 12];
        shell.Playback.Engine.Insert(manual, true, null);
        ShellHarness.PumpUntil(() => shell.Session.Queue.Upcoming.Count(e => e.Part == Core.Playback.QueuePart.Manual) == 2);
        return (manual, 3);
    }

    internal static void OpenQueue(ShellHarness shell)
    {
        shell.OpenNowPlaying();
        shell.Click("QueueButton");

        // The sheet slides in.
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
    }

    private static Control Row(ShellHarness shell, long entryId) => shell.Get<Control>("QueueRow" + entryId);

    [AvaloniaTest]
    public async Task TheRowMenu_IsTheActionMenuSheet_WithTheTrackOnTopAndOneRowPerAction()
    {
        await using var shell = ShellHarness.Create(tracks: 6);
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        OpenQueue(shell);
        var row = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);

        OpenMenu(shell, row.EntryId);
        shell.Pump();
        var menu = shell.View.LastQueueRowMenu!;
        var items = MenuButtons(shell).Select(b => shell.BoundsInWindow(b)).ToList();

        Assert.That(menu.IsEffectivelyVisible, Is.True);
        Assert.That(shell.View.Sheets.IsOpen, Is.True, "the queue stays under the menu");
        Assert.That(menu.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain(row.Text), "the track heads the menu");
        ShellHarness.PumpUntil(() => Art()?.Source is not null);
        Assert.That(Art()?.Source, Is.Not.Null, "with its cover");
        Assert.That(items.Select(b => b.Left).Distinct().Count(), Is.EqualTo(1), "rows, not side by side");
        Assert.That(items.Zip(items.Skip(1), (a, b) => b.Top >= a.Bottom - .5), Is.All.True);
        Assert.That(items.Select(b => b.Height), Is.All.GreaterThanOrEqualTo(48));
        Assert.That(MenuButtons(shell).Select(b => b.GetLogicalDescendants().OfType<PmIcon>().Count()), Is.All.EqualTo(1), "an icon on each row");

        Artwork? Art() => menu.GetLogicalDescendants().OfType<Artwork>().SingleOrDefault(a => a.Name == "ActionMenuArtwork");
    }

    [AvaloniaTest]
    public async Task TheFooter_TotalHasItsOwnFullWidthLineAboveTheActions()
    {
        await using var shell = ShellHarness.Create(tracks: 6);
        shell.StartAlbum();
        OpenQueue(shell);
        shell.Pump();
        var clear = shell.View.Sheets.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueueClear");
        var total = shell.View.Sheets.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "QueueTotal");
        var sheet = shell.View.Sheets.GetVisualDescendants().OfType<BottomSheet>().First();
        var label = shell.BoundsInWindow(clear.GetVisualDescendants().OfType<TextBlock>().First());
        var content = shell.BoundsInWindow(sheet).Right - sheet.Padding.Right;

        Assert.That(clear.Classes, Does.Contain("text"));
        Assert.That(((Avalonia.Media.ISolidColorBrush)clear.Foreground!).Color, Is.EqualTo(((Avalonia.Media.ISolidColorBrush)shell.Window.FindResource(shell.Window.ActualThemeVariant, "Accent")!).Color));
        Assert.That(clear.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        Assert.That(label.Right, Is.EqualTo(content).Within(1), "the label ends at the content edge of the sheet");
        var summary = shell.BoundsInWindow(total);
        Assert.That(summary.Left, Is.LessThan(label.Left));
        Assert.That(summary.Bottom, Is.LessThanOrEqualTo(shell.BoundsInWindow(clear).Top));
        Assert.That(total.MaxLines, Is.Zero);
        Assert.That(total.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None));
    }

    [AvaloniaTest]
    public async Task AutoplayHasASwitchOverItsTracks_AndHigherKeepsOne()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        OpenQueue(shell);
        SettingsRow Switch() => shell.View.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "AutoplaySwitch");
        Assert.That(AutomationProperties.GetName(Switch().FocusTarget), Does.StartWith("Автопродолжение, переключатель, выключен"));
        var total = shell.Get<TextBlock>("QueueTotal").Text;

        shell.Click((Button)Switch().FocusTarget);
        ShellHarness.PumpUntil(() => Switch().IsOn);
        Assert.That(shell.Playback.Calls, Does.Contain("SetAutoplay(True)"));
        Assert.That(AutomationProperties.GetName(Switch().FocusTarget), Does.StartWith("Автопродолжение, переключатель, включён"));

        var queue = shell.Session.Queue;
        await shell.Playback.Refill(new QueueRefill(QueuePart.Autoplay, queue.Source, queue.Current!.EntryId,
            [new RefillTrack(11, new QueueOrigin("autoplay", ExposureId: 1)), new RefillTrack(12, new QueueOrigin("autoplay", ExposureId: 2))], false));
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Count(r => r.Kind == QueueRowKind.Autoplay) == 2);
        Assert.That(shell.Get<TextBlock>("QueueTotal").Text, Is.EqualTo(total), "the total is of the queue of the owner");

        var last = shell.Queue.Rows.Last();
        shell.View.Sheets.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is QueueSheetView).ScrollToEnd();
        shell.Pump();
        OpenMenu(shell, last.EntryId);
        shell.Click(Menu(shell, "QueueMoveUp"));
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Count(r => r.Kind == QueueRowKind.Autoplay) == 1);
        Assert.That(shell.Queue.Rows.Single(r => r.EntryId == last.EntryId).Kind, Is.EqualTo(QueueRowKind.Source));

        shell.Click((Button)Switch().FocusTarget);
        ShellHarness.PumpUntil(() => shell.Queue.Rows.All(r => r.Kind != QueueRowKind.Autoplay));
        Assert.That(shell.Queue.Rows.Any(r => r.EntryId == last.EntryId), Is.True, "what was kept stays");
    }

    [AvaloniaTest]
    public async Task TheRowsAreBuiltOnlyWhileTheSheetIsOpen_AndOnlyWhenTheQueueChanges()
    {
        await using var shell = ShellHarness.Create(tracks: 40);
        shell.StartAlbum();
        var built = 0;
        shell.Queue.PropertyChanged += (_, e) => built += e.PropertyName == nameof(QueueSheetViewModel.CanSave) ? 1 : 0;

        void Tick()
        {
            for (var i = 0; i < 10; i++)
            {
                shell.Playback.Player.PositionMs += 100;
                shell.Playback.Engine.Tick();
                shell.Playback.RaiseState();
            }

            shell.Pump();
        }

        Tick();
        shell.Playback.Engine.Next();
        shell.Pump();
        Assert.That((built, shell.Queue.Rows.Count), Is.EqualTo((0, 0)), "nobody looks at a closed queue");

        var reads = shell.TrackInfo.Reads;
        OpenQueue(shell);
        Assert.That((built, shell.TrackInfo.Reads - reads), Is.EqualTo((2, 1)), "once at the opening and once with the titles of the tracks, read together");

        Tick();
        Assert.That((built, shell.TrackInfo.Reads - reads), Is.EqualTo((2, 1)), "a tick of the position shows nothing new");

        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Single(r => r.Kind == QueueRowKind.Current).Text == "Трек 3");
        Assert.That(built, Is.EqualTo(3));

        shell.View.HandleBack();
        ShellHarness.RunUntil(() => shell.Find<QueueSheetView>("QueueList") is null);
        built = 0;
        shell.Playback.Engine.Next();
        shell.Pump();
        Assert.That(built, Is.Zero, "closed again");

        shell.Click("QueueButton");
        Assert.That(shell.Queue.Rows.Single(r => r.Kind == QueueRowKind.Current).Text, Is.EqualTo("Трек 4"), "the next opening shows the queue as it is");
    }

    [AvaloniaTest]
    public async Task NewTagsOfATrackReachTheOpenQueue_WithoutAnEmptyRowMeanwhile()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        var events = new LibraryEvents();
        using var session = new PlaybackSession(shell.Playback, shell.TrackInfo, shell.Playback.Clock, events);
        using var queue = new QueueSheetViewModel(session);
        queue.Opened(shell);
        ShellHarness.PumpUntil(() => queue.Rows.Where(r => r.IsTrack).All(r => r.Text.Length > 0));
        var empty = false;
        queue.Rows.CollectionChanged += (_, _) => empty |= queue.Rows.Any(r => r.IsTrack && r.Text.Length == 0);

        shell.Playback.Catalogue.Labels[3] = ("Новое имя", "Исполнитель");
        events.Raise(new LibraryChange([3], LibraryChangeKind.Updated));
        ShellHarness.PumpUntil(() => queue.Rows.Any(r => r.Text == "Новое имя"));

        Assert.That((queue.Rows.Count(r => r.Text == "Новое имя"), empty), Is.EqualTo((1, false)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task CurrentTrackIsReadAsTextAndNetworkActionsStayAvailable(bool network)
    {
        await using var shell = ShellHarness.Create(network: network, recommendations: network);
        if (network)
        {
            shell.Network!.Add("Track", "Artist");
            shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio), [-1, 2]));
        }
        else shell.StartAlbum();
        ShellHarness.PumpUntil(() => shell.Session.HasCurrent);
        OpenQueue(shell);

        var current = shell.Queue.Rows.Single(r => r.Kind == QueueRowKind.Current);
        var row = Row(shell, current.EntryId);
        var buttons = row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name);
        Assert.That(buttons, Does.Not.Contain("QueuePlay"));
        if (network) Assert.That(buttons, Does.Contain("NetworkDownload").And.Contain("NetworkDislike").And.Not.Contain("NetworkFavorite"));
        var info = row.GetVisualDescendants().OfType<RowInfo>().Single();
        var peer = ControlAutomationPeer.CreatePeerForElement(info);
        Assert.That(peer.GetAutomationControlType(), Is.EqualTo(AutomationControlType.Text));
        Assert.That(peer.GetName(), Does.Contain(current.Text).And.Contain(current.Secondary!));
    }

    [AvaloniaTest]
    public async Task EveryTrackOfTheQueueHasTheMenuOfItsTrack_AndOnlyWhatWaitsIsMovedAndRemoved()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.Menu.ForQueue.Add("К альбому");
        shell.StartAlbum();
        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.Session.Queue.CurrentIndex == 1);
        OpenQueue(shell);
        shell.Click("HistoryHeader");
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Any(r => r.Kind == QueueRowKind.History));
        shell.Pump();

        foreach (var row in shell.Queue.Rows.Where(r => r.IsTrack).ToList())
        {
            var menu = Row(shell, row.EntryId).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueueRowMenu");
            Assert.That((menu.IsEffectivelyVisible, AutomationProperties.GetName(menu)), Is.EqualTo((true, "Ещё: " + row.Text)));
            OpenMenu(shell, row.EntryId);
            var labels = shell.View.LastQueueRowMenu!.GetLogicalDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToList();
            Assert.That(labels, Does.Contain("К альбому"), row.Kind.ToString());
            Assert.That(MenuButtons(shell).Any(b => b.Name == "QueueRemove"), Is.EqualTo(row.IsUpcoming), row.Kind.ToString());
            shell.View.CloseTopSheet();
            ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is null);
        }

        Assert.That(shell.Menu.Asked.Select(asked => asked.Played), Is.EqualTo(new[] { true, false, false, false }), "only what has played is offered to the queue again");
    }

    [AvaloniaTest]
    public async Task APageOpenedFromTheQueue_IsNotHiddenByIt()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        OpenQueue(shell);
        OpenMenu(shell, shell.Queue.Rows.First(r => r.IsUpcoming).EntryId);
        Assert.That((shell.View.Sheets.IsOpen, shell.View.IsQueueRowMenuOpen), Is.EqualTo((true, true)));

        shell.Navigator.Open(new AlbumRef(1));
        shell.Pump();

        Assert.That((shell.View.Sheets.IsOpen, shell.View.IsQueueRowMenuOpen, shell.Shell.IsNowPlayingOpen), Is.EqualTo((false, false, false)));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(1)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheMenuOfAStream_OpensOnlyWhileItsQueueIsOpen(bool closed)
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Network!.Add("Track", "Artist");
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio), [1, -1, 2]));
        ShellHarness.PumpUntil(() => shell.Session.HasCurrent);
        OpenQueue(shell);
        var row = shell.Queue.Rows.Single(r => r.IsNetwork);

        Row(shell, row.EntryId).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "QueueRowMenu").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (closed) shell.View.CloseTopSheet();
        await shell.Network.Actions.Pending;

        Assert.That(shell.View.IsQueueRowMenuOpen, Is.EqualTo(!closed));
    }

    [AvaloniaTest]
    public async Task ADownloadedTrackWithTheSameTitleLosesTheMarkAndTheButtonsOfTheNetwork()
    {
        await using var shell = ShellHarness.Create(network: true);
        shell.Network!.Add("Чужая песня", "Чужой");
        shell.Playback.Catalogue.Labels[-1] = shell.Playback.Catalogue.Labels[5] = ("Чужая песня", "Чужой");
        shell.Playback.Engine.PlayContext(new(new(Core.Recommendations.RecommendationSurfaces.MyRadio, null, "Моё радио"), [1, -1, 2]));
        ShellHarness.PumpUntil(() => shell.Session.Current?.TrackId == 1);
        OpenQueue(shell);
        shell.Pump();
        var row = shell.Queue.Rows.Single(r => r.Text == "Чужая песня");
        var other = Row(shell, shell.Queue.Rows.Last(r => r.IsUpcoming).EntryId);
        Assert.That(Buttons(), Does.Contain("NetworkDownload"));

        // The new track was read before: the row is not emptied on the way, only its track changes.
        await shell.Session.EnsureTracksAsync([5]);
        shell.Playback.Engine.OnNetworkTrackAdopted(-1, 5);
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Single(r => r.EntryId == row.EntryId).Entry!.TrackId == 5);
        shell.Pump();

        Assert.That(Buttons(), Does.Not.Contain("NetworkDownload").And.Not.Contain("NetworkDislike").And.Not.Contain("NetworkFavorite").And.Contain("QueueRowMenu"));
        Assert.That(Row(shell, row.EntryId).GetVisualDescendants().OfType<PmIcon>().Any(i => i.Name == "NetworkMark"), Is.False);
        Assert.That(shell.Queue.Rows.Single(r => r.EntryId == row.EntryId).Entry!.TrackId, Is.EqualTo(5));
        Assert.That(Row(shell, shell.Queue.Rows.Last(r => r.IsUpcoming).EntryId), Is.SameAs(other), "the other rows keep their controls");

        string?[] Buttons() => [.. Row(shell, row.EntryId).GetVisualDescendants().OfType<Button>().Select(b => b.Name)];
    }

    [AvaloniaTest]
    public async Task RowsShowTheirCovers_LoadedOnlyAroundTheScreen_AndTheNextTrackDoesNotBlink()
    {
        await using var shell = ShellHarness.Create(tracks: 60);
        shell.Playback.Catalogue.WithArtwork = true;
        shell.StartAlbum();
        OpenQueue(shell);
        Artwork Cover(QueueRow row) => Row(shell, row.EntryId).GetVisualDescendants().OfType<Artwork>().Single();
        var next = shell.Queue.Rows.First(r => r.IsUpcoming);
        ShellHarness.PumpUntil(() => Cover(next).Source is not null);

        Assert.That(Cover(next).Source, Is.Not.Null);
        Assert.That(shell.TrackInfo.Loaded, Has.Count.LessThan(30), "the rows far below are not loaded");
        var heading = shell.View.Sheets.Current!.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Очередь");
        Assert.That(shell.BoundsInWindow(Cover(next)).Left, Is.EqualTo(shell.BoundsInWindow(heading).Left).Within(.5));

        // No other cover can load from here on: the row of the new current track takes the picture the list already has.
        shell.TrackInfo.CoverGate = new TaskCompletionSource();
        shell.Playback.Engine.Next();
        shell.Pump();
        var current = shell.Queue.Rows.Single(r => r.Kind == QueueRowKind.Current);
        Assert.That(current.EntryId, Is.EqualTo(next.EntryId));
        Assert.That(Cover(current).Source, Is.Not.Null);
        shell.TrackInfo.CoverGate.SetResult();
    }

    [AvaloniaTest]
    public async Task ARadioHasNoAutoplay_AndInsertedTracksAreMarked()
    {
        await using var shell = ShellHarness.Create(tracks: 4, recommendations: true);
        shell.Playback.Engine.PlayContext(new QueueContext(new QueueSource("playlist", "5", "Дорога"), [1, 2, 3], ExposureIds: [0, 7, 0], Order: QueueOrder.App, Inserts: [1]));
        ShellHarness.PumpUntil(() => shell.Session.HasCurrent);
        OpenQueue(shell);
        var inserted = shell.Queue.Rows.Single(r => r.IsInserted);
        var row = Row(shell, inserted.EntryId);
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Подобрано приложением"));
        Assert.That(AutomationProperties.GetName(row.GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueuePlay")), Does.EndWith(", Подобрано приложением"));

        shell.Playback.Engine.PlayContext(new QueueContext(new QueueSource("my_radio", Title: "Моё радио"), [1, 2]));
        ShellHarness.PumpUntil(() => shell.Queue.Rows.Count(r => r.IsTrack) == 2);
        Assert.That(shell.Queue.Rows.Select(r => r.Kind), Has.None.EqualTo(QueueRowKind.AutoplayHeader));
    }

    private static Control Handle(ShellHarness shell, long entryId) =>
        Row(shell, entryId).GetVisualDescendants().OfType<Control>().First(c => c.Name == "DragHandle");

    private static void OpenMenu(ShellHarness shell, long entryId)
    {
        shell.Click(Row(shell, entryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu"));
        ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is not null);
    }

    internal static IEnumerable<Button> MenuButtons(ShellHarness shell) =>
        shell.View.LastQueueRowMenu!.GetLogicalDescendants().OfType<Button>().Where(b => b.Name?.StartsWith("Queue", StringComparison.Ordinal) == true);

    private static Button Menu(ShellHarness shell, string name) => MenuButtons(shell).Single(b => b.Name == name);

    private static List<string?> MenuItems(ShellHarness shell, long entryId)
    {
        OpenMenu(shell, entryId);
        var items = MenuButtons(shell).Select(c => c.Name).ToList();
        shell.View.CloseTopSheet();
        ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is null);
        return items;
    }
}
