using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Settings;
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
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        h.Tap(Button(Screen(h), "Создать"));
        h.Tap(Button(h.View.Sheets, "Умный плейлист"));
        var sheets = h.View.Sheets;
        foreach (var template in new[] { "Добавлено за 30 дней", "Любимое, которое давно не звучало", "Ни разу не слушал", "Быстрое: от 120 BPM" })
            Assert.That(Button(sheets, template).IsEnabled, Is.True);
        Assert.That(Find<TextBox>(sheets, b => b.Name == "SmartName")!.IsFocused, Is.True);
        const string longestTemplate = "Любимое, которое давно не звучало";
        var longLabel = Button(sheets, longestTemplate).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == longestTemplate);
        Assert.That(longLabel.TextLayout.TextLines.Count, Is.GreaterThan(1));
        Assert.That(longLabel.TextLayout.Height, Is.LessThanOrEqualTo(longLabel.Bounds.Height + 1));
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
    public async Task AnIncompleteRuleWaitsForDoneBeforeAskingForCorrections()
    {
        await using var h = harness.Start();
        await SmartPlaylistEditor.OpenAsync(Screen(h).Model.Actions);
        var host = h.View.Sheets;
        h.Click(Button(host, "Добавлено за 30 дней"));
        var days = Find<TextBox>(host, b => b.Text == "30")!;
        days.Focus();
        days.Text = "";
        h.Pump();
        var summary = Find<TextBlock>(host, t => t.Name == "SmartCount")!;
        Assert.That(summary.Text, Is.Not.EqualTo("Проверьте значения"));
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Assert.That(summary.Text, Is.EqualTo("Проверьте значения"));
        days.Text = "15";
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => !host.IsOpen);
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
        Choose("Подходят, выбор, Все правила");
        Choose("Любое правило");
        Choose("Добавить правило");
        Choose("Правило 2, выбор, В любимом");
        Choose("В плейлисте");
        Choose("Вечер");
        Assert.That(Find<Button>(host, b => Equals(b.Content, "Другие")), Is.Null);
        Choose("Ограничить, выбор, Без ограничения");
        Choose("Треки");
        Find<TextBox>(host, b => b.Text == "50")!.Text = "1";
        h.Pump();
        Choose("Порядок, выбор, Недавно добавленные");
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
    public async Task TemplatesStaySelectedAndAskBeforeReplacingEditedRules()
    {
        await using var h = harness.Start(height: 1100);
        await SmartPlaylistEditor.OpenAsync(Screen(h).Model.Actions);
        var host = h.View.Sheets;
        const string never = "Ни разу не слушал";
        const string recent = "Добавлено за 30 дней";
        const string question = "Заменить правила шаблоном?";
        void Choose(string label) => h.Click(Button(host, label));
        Chip TemplateChip(string label) => (Chip)Button(host, label);
        bool Asked() => Find<TextBlock>(host, text => text.Text == question) is not null;

        Assert.That(TemplateChip(recent).Selected, Is.True);
        Choose(never);
        Assert.That(TemplateChip(never).Selected, Is.True);
        Assert.That(TemplateChip(recent).Selected, Is.False);
        Choose(recent);
        Assert.That(Asked(), Is.False);
        Assert.That(TemplateChip(never).Selected, Is.False);
        Assert.That(TemplateChip(recent).Selected, Is.True);
        Assert.That(Button(host, "Правило 1 · Условие, выбор, За последние дни"), Is.Not.Null);
        var days = Find<TextBox>(host, box => box.Text == "30");
        Assert.That(days, Is.Not.Null);
        days!.Text = "12";
        h.Pump();
        Choose(never);
        Assert.That(Asked(), Is.True);
        Assert.That(days.Text, Is.EqualTo("12"));
        Assert.That(TemplateChip(recent).Selected, Is.True);
        Choose("Отмена");
        Assert.That(Asked(), Is.False);
        Assert.That(Find<TextBox>(host, box => box.Text == "12"), Is.SameAs(days));
        Choose(recent);
        Assert.That(Asked(), Is.True);
        Choose("Заменить");
        Assert.That(Asked(), Is.False);
        Assert.That(Find<TextBox>(host, box => box.Text == "30"), Is.Not.Null);
        Assert.That(TemplateChip(recent).Selected, Is.True);
        Choose(never);
        Assert.That(Asked(), Is.False);
        Assert.That(TemplateChip(never).Selected, Is.True);
        Assert.That(Button(host, "Правило 1 · Условие, выбор, Никогда"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task SmartPlaylistTemplateAndAddRuleUseTheSheetFillsAtRestAndWhilePressed()
    {
        await using var h = harness.Start(height: 1100);
        await SmartPlaylistEditor.OpenAsync(Screen(h).Model.Actions);
        var sheet = h.View.Sheets.Current!;
        var selected = (Chip)Button(sheet, "Добавлено за 30 дней");
        var unselected = (Chip)Button(sheet, "Ни разу не слушал");
        var add = Button(sheet, "Добавить правило");
        Assert.That(selected.Selected, Is.True);
        Assert.That(unselected.Selected, Is.False);

        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            h.Window.RequestedThemeVariant = theme;
            h.Pump();
            var sheetFill = h.Window.FindResource(theme, "Surface.OnSheet");
            Assert.That(unselected.Background, Is.SameAs(sheetFill));
            Assert.That(add.Background, Is.SameAs(sheetFill));
            Assert.That(selected.Background, Is.EqualTo(h.Window.FindResource(h.Window.ActualThemeVariant, "Accent")));
            Assert.That(sheetFill, Is.Not.EqualTo(sheet.Background));
            var pressedFill = h.Window.FindResource(theme, "Surface.OnSheet.Pressed");
            foreach (var button in new Button[] { unselected, add })
            {
                button.BringIntoView();
                h.Pump();
                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
                ShellHarness.RunUntil(() => Equals(presenter.Background, sheetFill));
                var bounds = h.BoundsInWindow(button);
                h.Window.MouseDown(bounds.Center, MouseButton.Left);
                try
                {
                    Assert.That(button.IsPressed, Is.True);
                    ShellHarness.RunUntil(() => Equals(presenter.Background, pressedFill));
                }
                finally
                {
                    var outside = new Point(bounds.Center.X, bounds.Top - 1);
                    h.Window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                    h.Window.MouseUp(outside, MouseButton.Left);
                }
                ShellHarness.RunUntil(() => !button.IsPressed && Equals(presenter.Background, sheetFill));
            }
        }
    }

    [AvaloniaTest]
    public async Task SavedRulesAreProtectedFromTemplateReplacement()
    {
        await using var h = harness.Start(height: 1100);
        var actions = Screen(h).Model.Actions;
        var id = await actions.Smart.SaveAsync("Свои правила", new("any", [SmartRule.Number("year", "gte", 2001)], new()));
        await SmartPlaylistEditor.OpenAsync(actions, await actions.ObjectAsync(new PlaylistRef(id)));
        var host = h.View.Sheets;
        void Choose(string label) => h.Click(Button(host, label));

        Choose("Ни разу не слушал");
        Assert.That(Find<TextBlock>(host, text => text.Text == "Заменить правила шаблоном?"), Is.Not.Null);
        Assert.That(Find<TextBox>(host, box => box.Text == "2001"), Is.Not.Null);
        Assert.That(Button(host, "Подходят, выбор, Любое правило"), Is.Not.Null);
        Choose("Отмена");
        Assert.That(Find<TextBox>(host, box => box.Text == "2001"), Is.Not.Null);
        Assert.That((await actions.Smart.ReadAsync(id))!.Match, Is.EqualTo("any"));

        Choose("Ни разу не слушал");
        Choose("Заменить");
        Assert.That(Button(host, "Правило 1 · Условие, выбор, Никогда"), Is.Not.Null);
        Choose("Сохранить");
        ShellHarness.RunUntil(() => !host.IsOpen);
        var saved = (await actions.Smart.ReadAsync(id))!;
        Assert.That(saved.Match, Is.EqualTo("all"));
        Assert.That(saved.Rules, Is.EqualTo(new[] { new SmartRule("last_played", "never") }));
    }

    [AvaloniaTest]
    public async Task SmartSheetKeepsItsHandleBelowLiveInsetsAndFieldsBesideTheScrollbar()
    {
        await using var h = harness.Start(scale: 2, height: 600);
        h.View.Insets.Override(new Thickness(0, 48, 0, 24));
        await SmartPlaylistEditor.OpenAsync(Screen(h).Model.Actions);
        var sheet = h.View.Sheets.Current!;
        ShellHarness.RunUntil(() => Math.Abs(h.BoundsInWindow(sheet).Top - 56) <= 1);
        Assert.That(sheet.Body.Extent.Height, Is.GreaterThan(sheet.Body.Viewport.Height));
        var scrollBar = sheet.Body.GetVisualDescendants().OfType<ScrollBar>()
            .Single(bar => bar.TemplatedParent == sheet.Body && bar.Orientation == Avalonia.Layout.Orientation.Vertical);
        Assert.That(scrollBar.Bounds.Width, Is.GreaterThan(0));
        var fields = sheet.Body.GetVisualDescendants().OfType<TextBox>().ToList();
        Assert.That(fields.Select(box => AutomationProperties.GetName(box)), Is.EquivalentTo(new[] { "Название", "Правило 1 · Дней · За последние дни" }));
        foreach (var field in fields)
        {
            field.BringIntoView();
            h.Pump();
            Assert.That(h.BoundsInWindow(field).Right, Is.LessThanOrEqualTo(h.BoundsInWindow(scrollBar).Left));
        }

        h.View.Insets.Override(new Thickness(0, 72, 0, 24));
        h.Pump();
        Assert.That(h.BoundsInWindow(sheet).Top, Is.EqualTo(80).Within(1));
        var choices = sheet.Body.GetVisualDescendants().OfType<SettingsRow>().ToArray();
        Assert.That(choices.Select(row => AutomationProperties.GetName(row.FocusTarget)), Is.EqualTo(new[]
        {
            "Подходят, выбор, Все правила", "Правило 1, выбор, Дата добавления", "Правило 1 · Условие, выбор, За последние дни",
            "Ограничить, выбор, Без ограничения", "Порядок, выбор, Недавно добавленные",
        }));
        Assert.That(choices.All(row => row.GetVisualDescendants().OfType<PmIcon>().Any(icon => icon.Text == Icons.ChevronRight)), Is.True);
        Assert.That(Button(sheet, "Добавить правило").Classes, Does.Contain("secondary"));
    }

    [AvaloniaTest]
    public async Task EqualizerSheetKeepsItsHandleBelowTheStatusBar()
    {
        await using var h = ShellHarness.Create(height: 510, fontScale: 2, equalizer: true);
        h.View.Insets.Override(new Thickness(0, 48, 0, 24));
        var sheet = EqualizerView.Sheet(h.Equalizer!);
        h.View.Sheets.Show(sheet);
        ShellHarness.RunUntil(() => h.BoundsInWindow(sheet).Bottom <= h.Window.ClientSize.Height + 1);
        Assert.That(h.BoundsInWindow(sheet).Top, Is.GreaterThanOrEqualTo(55));
        Assert.That(sheet.Body.Extent.Height, Is.GreaterThan(sheet.Body.Viewport.Height));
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
