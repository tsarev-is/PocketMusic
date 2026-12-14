using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Library;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.LibraryUi.LibraryScreenTests;

namespace PocketMusic.Tests.LibraryUi;

public sealed class PlaylistFolderTests
{
    private readonly LibraryScreenTests harness = new();

    [TearDown]
    public void TearDown() => harness.DisposeServices();

    [AvaloniaTest]
    public async Task SearchFindsFiledPlaylistsAndPlaybackFollowsTheFolderPage()
    {
        await using var h = harness.Start();
        var actions = Screen(h).Model.Actions;
        var lists = actions.Playlists;
        var folder = await lists.CreateFolderAsync("Офис");
        var first = await lists.CreateAsync("Музыка А", [1]);
        var second = await actions.Smart.SaveAsync("Музыка Б", new("all", [new("favorite", "is_false")], new("tracks", 1)));
        await lists.SetFolderAsync(first, folder);
        await lists.SetFolderAsync(second, folder);
        var root = new ListSpec(Section.Playlists, new(ListSort.Name));
        Assert.That(await actions.Catalogue.List(root).IdsAsync(), Is.Empty);
        Assert.That(await actions.Catalogue.List(root with { Query = "музыка" }).IdsAsync(), Is.EqualTo(new[] { first, second }));
        await actions.States.SaveAsync(PlaylistFolder.StateKey, new(ListSort.Name, Descending: true));
        h.Navigator.Open(new PlaylistFolderRef(folder, "Офис"));
        Rendered(h, "Музыка Б");
        Assert.That(await actions.Catalogue.List(Screen(h).Model.MakeSpec()).IdsAsync(), Is.EqualTo(new[] { second, first }));
        Assert.That(await lists.FolderTracksAsync(folder), Is.EqualTo(new[] { 24, 1 }));
    }

    [AvaloniaTest]
    public async Task CreateMoveOpenRenamePlayAndUndoDeletion()
    {
        await using var h = harness.Start(height: 1300);
        var actions = Screen(h).Model.Actions;
        var lists = actions.Playlists;
        h.Click(Button(Screen(h), "Плейлисты"));
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        h.Click(Button(Screen(h), "Создать"));
        h.Click(Button(h.View.Sheets, "Папка"));
        var host = h.View.Sheets;
        void Name(string name)
        {
            Find<TextBox>(host, _ => true)!.Text = name;
            h.Pump();
            h.Click(Button(host, "Сохранить"));
        }
        Name("Офис");
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "Офис") != null);
        h.Click(Button(Screen(h), "Ещё: Офис"));
        h.Click(Button(host, "Переименовать"));
        Name("Работа");
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "Работа") != null);
        var folder = (await lists.FoldersAsync()).Single();
        var first = await lists.CreateAsync("А", [1, 2]);
        var second = await lists.CreateAsync("Б", [2, 3]);
        var third = await actions.Smart.SaveAsync("В", new("all", [new("favorite", "is_false")], new("tracks", 1)));
        await actions.PlaylistSheets.MoveAsync(first);
        h.Click(Button(host, "Работа"));
        await lists.SetFolderAsync(second, folder.Id);
        await lists.SetFolderAsync(third, folder.Id);
        var root = new ListSpec(Section.Playlists, new(ListSort.Name));
        Assert.That(await actions.Catalogue.List(root).CountAsync(), Is.Zero);
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "3 плейлиста") != null);
        h.Click(Button(Screen(h), "Работа, 3 плейлиста"));
        Rendered(h, "Умный · 1 трек");
        Assert.That(Screen(h).Model.Target, Is.EqualTo(new PlaylistFolderRef(folder.Id, folder.Name)));
        Assert.That(await actions.Catalogue.List(Screen(h).Model.MakeSpec()).IdsAsync(), Is.EqualTo(new[] { first, second, third }));
        h.View.FinishTransitions();
        h.Shell.HandleBack();
        h.View.FinishTransitions();
        Assert.That(Screen(h).Model.Target, Is.Null);
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "3 плейлиста") != null);
        void Menu(string action)
        {
            h.Click(Button(Screen(h), "Ещё: Работа"));
            h.Click(Button(host, action));
        }
        Menu("Играть");
        ShellHarness.RunUntil(() => h.Playback.LastContext != null);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new[] { 1, 2, 2, 3, 24 }));
        Menu("Перемешать");
        ShellHarness.RunUntil(() => h.Playback.LastContext!.Shuffle);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EquivalentTo(new[] { 1, 2, 2, 3, 24 }));
        Menu("Удалить папку");
        ShellHarness.RunUntil(() => h.Snackbars.Current?.Text == "Папка удалена");
        Assert.That(await actions.Catalogue.List(root).CountAsync(), Is.EqualTo(3));
        h.Snackbars.Activate(h.Snackbars.Current!);
        ShellHarness.RunUntil(() => lists.FoldersAsync().GetAwaiter().GetResult().SingleOrDefault()?.Count == 3);
        await actions.PlaylistSheets.MoveAsync(first);
        h.Click(Button(host, "Без папки"));
        Assert.That(await actions.Catalogue.List(root).IdsAsync(), Is.EqualTo(new[] { first }));
    }
}
