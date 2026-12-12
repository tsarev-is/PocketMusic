using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.LibraryUi.LibraryScreenTests;

namespace PocketMusic.Tests.LibraryUi;

public sealed class SmartPlaylistEditorTests
{
    private readonly LibraryScreenTests harness = new();

    [TearDown]
    public void TearDown() => harness.DisposeServices();

    [AvaloniaTest]
    public async Task TemplatesTempoAndEmptySaveAtDoubleFontSize()
    {
        await using var h = harness.Start(scale: 2, height: 1100);
        h.Click(Button(Screen(h), "Плейлисты"));
        h.Click(Button(Screen(h), "Создать умный плейлист"));
        var sheets = h.View.Sheets;
        foreach (var template in new[] { "Добавлено за 30 дней", "Любимое, которое давно не звучало", "Ни разу не слушал", "Быстрое: от 120 BPM" })
            Assert.That(Button(sheets, template).IsEnabled, Is.True);
        h.Click(Button(sheets, "Быстрое: от 120 BPM"));
        Assert.That(Find<TextBlock>(sheets, t => t.Text == "Нет данных о темпе"), Is.Not.Null);
        Assert.That(Find<TextBox>(sheets, b => b.Text == "120") is { } input &&
            AutomationProperties.GetName(input) == "Правило 1 · Темп, BPM · От", Is.True);
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(300));
        ShellHarness.RunUntil(() => Find<TextBlock>(sheets, t => t.Text == SmartPlaylistEditor.Empty) != null);
        var sheet = sheets.Current!;
        var button = Button(sheets, "Сохранить");
        Assert.That(button.IsEnabled, Is.True);
        Assert.That(sheet.Footer!.GetVisualDescendants().Contains(button), Is.True);
        Assert.That(h.BoundsInWindow(button).Bottom, Is.LessThanOrEqualTo(h.Window.ClientSize.Height));
        h.Click(button);
        ShellHarness.RunUntil(() => Screen(h).Model is { Smart: true, Target: PlaylistRef });
        Rendered(h, SmartPlaylistEditor.Empty);
        Assert.That(Find<Button>(Screen(h), b => Equals(b.Content, "Добавить треки")), Is.Null);
    }

    [AvaloniaTest]
    public async Task LiveCounterAndMenuReflectOnlySmartActions()
    {
        await using var h = harness.Start();
        var actions = Screen(h).Model.Actions;
        var id = await actions.Smart.SaveAsync("Год", new("all", [SmartRule.Number("year", "gte", 2001)], new()));
        var row = (await actions.ObjectAsync(new PlaylistRef(id)))!;
        Assert.That((row.Status, row.Tracks), Is.EqualTo(("smart", 24)));
        await actions.MenuAsync(row, null);
        var sheets = h.View.Sheets;
        Assert.That(Button(sheets, "Сохранить копией").IsEnabled, Is.True);
        Assert.That(Find<Button>(sheets, b => AutomationProperties.GetName(b) == "Изменить"), Is.Null);
        h.Click(Button(sheets, "Изменить правила"));
        ShellHarness.RunUntil(() => Find<TextBox>(sheets, b => b.Text == "2001") != null);
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(300));
        ShellHarness.RunUntil(() => Find<TextBlock>(sheets, t => t.Text == "Подходит 24 трека · 24 мин") != null);
        var year = Find<TextBox>(sheets, b => b.Text == "2001")!;
        year.Text = "2002";
        h.Pump();
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(100));
        year.Text = "2003";
        h.Pump();
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(299));
        h.Pump();
        Assert.That(Find<TextBlock>(sheets, t => t.Text == "Подходит 24 трека · 24 мин"), Is.Not.Null);
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(1));
        ShellHarness.RunUntil(() => Find<TextBlock>(sheets, t => t.Text == "Подходит 8 треков · 8 мин") != null);
        h.Click(Button(sheets, "Сохранить"));
        ShellHarness.RunUntil(() => !sheets.IsOpen);
        Assert.That((await actions.ObjectAsync(new PlaylistRef(id)))!.Tracks, Is.EqualTo(8));
        h.Navigator.Open(new PlaylistRef(id));
        ShellHarness.RunUntil(() => Screen(h).Model.Smart);
        var track = (await actions.Catalogue.List(Screen(h).Model.MakeSpec()).GetPageAsync(0)).First();
        await actions.MenuAsync(track, Screen(h).Model);
        h.Pump();
        Assert.That(sheets.Current!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text),
            Does.Not.Contain("Убрать из плейлиста"));
    }

    [AvaloniaTest]
    public async Task CombineRulesPickAnOrdinaryPlaylistAndSetTheLimit()
    {
        await using var h = harness.Start();
        var actions = Screen(h).Model.Actions;
        var list = await actions.Playlists.CreateAsync("Вечер", [1, 2]);
        await actions.Smart.SaveAsync("Другие", new("all", [new("favorite", "is_false")], new()));
        await SmartPlaylistEditor.OpenAsync(actions);
        var host = h.View.Sheets;
        void Choose(string label) => h.Click(Button(host, label));
        Choose("Добавлено за 30 дней");
        Choose("Подходят · Все правила");
        Choose("Любое правило");
        Choose("Добавить правило");
        Choose("Правило 2 · В любимом");
        Choose("В плейлисте");
        Choose("Вечер");
        Assert.That(Find<Button>(host, b => Equals(b.Content, "Другие")), Is.Null);
        Choose("Ограничить · Без ограничения");
        Choose("Треки");
        Find<TextBox>(host, b => b.Text == "50")!.Text = "1";
        h.Pump();
        Choose("Порядок · Недавно добавленные");
        Choose("Случайные");
        h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(300));
        ShellHarness.RunUntil(() => Find<TextBlock>(host, t => t.Text == "Подходит 1 трек · 1 мин") != null);
        Choose("Сохранить");
        ShellHarness.RunUntil(() => Screen(h).Model.Smart);
        var id = ((PlaylistRef)Screen(h).Model.Target!).PlaylistId;
        var saved = (await actions.Smart.ReadAsync(id))!;
        Assert.That(saved.Match, Is.EqualTo("any"));
        Assert.That(saved.Rules[1].Value!.Value.GetInt64(), Is.EqualTo(list));
        Assert.That(saved.Limit, Is.EqualTo(new SmartLimit("tracks", 1, "random")));
    }

    [AvaloniaTest]
    public async Task MissingPlaylistIsAnEmptySetAndRequiresANewChoice()
    {
        await using var h = harness.Start(tracks: 3);
        var actions = Screen(h).Model.Actions;
        var source = await actions.Playlists.CreateAsync("Источник", [1]);
        var rule = SmartRule.Number("playlist", "is_not", source);
        var rules = new SmartRules("all", [rule], new());
        var id = await actions.Smart.SaveAsync("Другие", rules);
        Assert.That((await actions.Smart.PreviewAsync(rules)).Count, Is.EqualTo(2));
        using var undo = await actions.Playlists.DeleteAsync(source, h.Library.Root);
        Assert.That((await actions.Smart.PreviewAsync(rules)).Count, Is.EqualTo(3));
        Assert.That((await actions.Smart.PreviewAsync(rules with { Rules = [rule with { Op = "is" }] })).Count, Is.Zero);
        await SmartPlaylistEditor.OpenAsync(actions, await actions.ObjectAsync(new PlaylistRef(id)));
        h.Pump();
        Assert.That(Button(h.View.Sheets, "Сохранить").IsEnabled, Is.False);
    }

    [AvaloniaTest]
    public async Task PartialTempoCoverageCountsRecordingsOnceAndSkipsUnknownTracks()
    {
        await using var h = harness.Start(tracks: 3);
        var actions = Screen(h).Model.Actions;
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO track_vec(recording_id,model,state,bpm,analyzed_at) VALUES
                (1,'a','done',132,1),(1,'b','done',95,9),(2,'a','done',110,2),(2,'b','done',140,9),(3,'a','done',NULL,3),(3,'b','done',150,9);
            """));
        var id = await actions.Smart.SaveAsync("Быстрое", new("all", [SmartRule.Number("bpm", "gte", 120)], new()));
        var list = actions.Catalogue.List(new(Section.Tracks, new(ListSort.Position), Playlist: id));
        Assert.That(await list.IdsAsync(), Is.EqualTo(new[] { 1 }));
        Assert.That(await actions.Smart.TempoPercentAsync(), Is.EqualTo(67));
        await SmartPlaylistEditor.OpenAsync(actions, await actions.ObjectAsync(new PlaylistRef(id)));
        h.Pump();
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Text == "Темп известен у 67 % коллекции"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task CommittedImportRefreshesTheOpenPageWithoutChangingTheQueue()
    {
        await using var h = harness.Start(tracks: 3);
        var lib = h.Library;
        var actions = Screen(h).Model.Actions;
        var id = await actions.Smart.SaveAsync("Свежие", new("all", [SmartRule.Number("added", "within_days", 30)], new()));
        var now = lib.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET added_at=@now WHERE id=1", ("@now", now)));
        h.Navigator.Open(new PlaylistRef(id));
        Rendered(h, "Song 000001");
        await actions.PlayAsync(Screen(h).Model.MakeSpec(), "Свежие");
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET added_at=@now WHERE id=2", ("@now", now)));
        lib.Events.Raise(new([2], LibraryChangeKind.Added));
        lib.Time.Advance(TimeSpan.FromSeconds(2));
        Rendered(h, "Song 000002");
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(new[] { 1 }));
    }
}
