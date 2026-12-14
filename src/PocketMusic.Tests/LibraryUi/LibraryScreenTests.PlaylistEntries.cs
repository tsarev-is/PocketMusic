using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    public async Task EditingAFilteredPlaylistDropsTheSelectionBeforeShowingAllTracks()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Night", [1, 2]);
        h.Navigator.Open(new PlaylistRef(id));
        var page = Screen(h);
        Rendered(h, "Song 000001");
        page.Model.Searching = page.Model.Selecting = true;
        page.Model.Query = "000001";
        page.Model.Selection.SelectAll();

        page.BeginEdit();

        Assert.That(page.Model.Query, Is.Empty);
        Assert.That(page.Model.Selecting, Is.False);
        Assert.That(page.Model.Selection.Count(2), Is.Zero);
    }

    [AvaloniaTest]
    public async Task LeavingBeforeTheEditorLoadsKeepsThePlaylistDescription()
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Night", [1, 2]);
        await actions.Playlists.EditAsync(id, "Night", "Late tracks", null);
        h.Navigator.Open(new PlaylistRef(id));
        Rendered(h, "Late tracks");
        var page = Screen(h);
        var gate = new TaskCompletionSource();
        page.ReadGate = () => gate.Task;
        try
        {
            page.BeginEdit();
            h.Click(Button(page, "Готово"));
            ShellHarness.PumpUntil(() => !page.Model.Editing);
        }
        finally { gate.SetResult(); }
        Assert.That((await actions.ObjectAsync(new PlaylistRef(id)))!.Subtitle, Is.EqualTo("Late tracks"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FinishingAnAddClosesOnlyTheOriginalPicker(bool switchTab)
    {
        await using var h = Start();
        var id = await actions.Playlists.CreateAsync("Night", [1]);
        h.Navigator.Open(new PlaylistRef(id));
        var origin = h.Shell.SelectedTab.Stack;
        var playlist = origin.Top;
        var expected = playlist;
        h.Click(Button(Screen(h), "Добавить треки"));
        var picker = Screen(h);
        CheckBox? check = null;
        ShellHarness.PumpUntil(() => (check = Find<CheckBox>(picker, c => c.Tag is ListRow { Id: 2 })) != null);
        check!.IsChecked = true;
        using var release = new ManualResetEventSlim();
        var pending = h.Library.Writer.ExecuteAsync(_ =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });
        try
        {
            h.Click(Button(picker, "Добавить (1)"));
            if (switchTab)
            {
                h.Shell.SelectTab(TabId.Home);
                h.Navigator.Open(new AlbumRef(1));
                expected = h.Shell.SelectedTab.Stack.Top;
            }
            else h.Shell.HandleBack();
        }
        finally { release.Set(); }
        await pending;
        ShellHarness.RunUntil(() => h.Snackbars.Current?.Text.Contains("Night") == true);
        Assert.That(h.Shell.SelectedTab.Stack.Top, Is.SameAs(expected));
        Assert.That(origin.Top, Is.SameAs(playlist));
        Assert.That(await actions.Playlists.ItemsAsync(id), Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task PlaylistRefreshKeepsTheVisibleOccurrenceOfARepeatedTrack()
    {
        await using var h = Start(48, arrange: shell => shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist(id,name,name_norm,kind) VALUES(1,'Night','night','imported');
            INSERT INTO playlist_item(entry_id,playlist_id,pos,track_id)
                SELECT id,1,id,1 FROM track;
            """)).GetAwaiter().GetResult());
        h.Navigator.Open(new PlaylistRef(1));
        Rendered(h, "Song 000001");
        h.View.FinishTransitions();
        var page = Screen(h);
        var list = Find<ListBox>(page, _ => true)!;
        list.ScrollIntoView(30);
        h.Pump();
        ShellHarness.RunUntil(() => page.Quiet);
        long? FirstEntry() => list.GetVisualDescendants().OfType<TrackRow>()
            .Where(row => h.BoundsInWindow(row).Bottom > h.BoundsInWindow(list).Top)
            .OrderBy(row => h.BoundsInWindow(row).Top)
            .Select(row => (row.Tag as ListRow)?.PlaylistEntryId).FirstOrDefault();
        var before = FirstEntry();
        Assert.That(before, Is.GreaterThan(5));
        page.RefreshCatalogue();
        ShellHarness.RunUntil(() => page.Quiet);
        Assert.That(FirstEntry(), Is.EqualTo(before));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task RepeatedPlaylistTracksKeepTheirOwnPositionAndRemoval(bool play)
    {
        await using var h = Start(height: 1250, arrange: shell => shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist(id,name,name_norm,kind) VALUES(1,'Night','night','imported');
            INSERT INTO playlist_item(entry_id,playlist_id,pos,track_id,title)
                VALUES(11,1,0,1,NULL),(12,1,1,2,NULL),(13,1,2,1,NULL),(14,1,3,NULL,'Elsewhere');
            """)).GetAwaiter().GetResult());
        h.Navigator.Open(new PlaylistRef(1));
        Rendered(h, "Elsewhere");
        h.View.FinishTransitions();
        h.Pump();
        var page = Screen(h);
        var second = Find<TrackRow>(page, row => row.Tag is ListRow { PlaylistEntryId: 13 })!;
        if (play)
        {
            h.Tap(second);
            ShellHarness.PumpUntil(() => h.Playback.LastContext is not null);
            Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new[] { 1, 2, 1 }));
            Assert.That(h.Playback.LastContext.StartIndex, Is.EqualTo(2));
            return;
        }

        var point = h.BoundsInWindow(second).Center;
        h.Window.MouseDown(point, MouseButton.Left);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(600));
        h.Window.MouseUp(point, MouseButton.Left);
        Rendered(h, "Выбрано 1");
        CheckBox Box(long id) => Find<CheckBox>(page, b => b.Tag is ListRow row && row.PlaylistEntryId == id)!;
        ShellHarness.PumpUntil(() => Box(14) != null);
        Assert.That(Box(11).IsChecked, Is.False);
        Assert.That(Box(13).IsChecked, Is.True);
        Point StartOf(CheckBox box) => new(h.BoundsInWindow(box).Left + 16, h.BoundsInWindow(box).Center.Y);
        h.Window.MouseDown(StartOf(Box(13)), MouseButton.Left);
        h.Window.MouseMove(StartOf(Box(14)));
        h.Window.MouseUp(StartOf(Box(14)), MouseButton.Left);
        Rendered(h, "Выбрано 2");
        h.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Ещё"));
        h.Click(Button(h.View.Sheets, "Убрать из плейлиста"));
        ShellHarness.PumpUntil(() => !page.Model.Selecting);
        Assert.That((await actions.Playlists.ItemsAsync(1)).Select(i => i.EntryId), Is.EqualTo(new[] { 11, 12 }));
        h.Snackbars.Activate(h.Snackbars.Current!);
        ShellHarness.RunUntil(() => h.Library.Read(c => c.Scalar<int>("SELECT count(*) FROM playlist_item WHERE playlist_id=1")) == 4);
        Assert.That((await actions.Playlists.ItemsAsync(1)).Select(i => i.EntryId), Is.EqualTo(new[] { 11, 12, 13, 14 }));
    }
}
