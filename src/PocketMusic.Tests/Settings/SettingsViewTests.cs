using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using PocketMusic.Player;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Settings;

public sealed class SettingsViewTests
{
    [AvaloniaTest]
    [TestCase("ru", "Работает", "Недоступен", "Ошибки", "Официальные", "Качество")]
    [TestCase("en", "Working", "Unavailable", "Extraction", "Official", "Quality")]
    public void SourceStatesAndPriorityStartWithACapital(string language, string ok, string blocked, string errors, string official, string quality)
    {
        using var culture = TestLanguage.Use(language);
        Assert.That(Texts.DownloadTexts.SourceStatus(new(1, 1, 0, false)), Does.StartWith(ok));
        Assert.That(Texts.DownloadTexts.SourceStatus(new(1, 0, 0, true)), Does.StartWith(blocked));
        Assert.That(Texts.DownloadTexts.SourceStatus(new(4, 1, 3, false)), Does.StartWith(errors));
        Assert.That(SettingsText.AlbumPriorityLabel(Core.Acquisition.Discography.AlbumSourcePriority.Official), Is.EqualTo(official));
        Assert.That(SettingsText.AlbumPriorityLabel(Core.Acquisition.Discography.AlbumSourcePriority.Quality), Is.EqualTo(quality));
    }

    [AvaloniaTest]
    public async Task YouTubeSourceRowShowsTheDayAndControlsSharedLinks()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        var health = new Core.Sources.YouTube.YouTubeHealth(h.Library.Writer, h.Library.Time);
        await health.RecordAsync(null);
        await using var shell = ShellHarness.Create();
        using var settings = new SettingsViewFixture(shell.Navigator, downloads: h.Coordinator, health: health);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = Open<SourcesSettingsView>(shell, "Источники");
        var row = Row(page, "YouTube");
        ShellHarness.PumpUntil(() => row.Description == "Работает · 100 % успешных за сутки");
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => !row.IsOn);
        Assert.That(h.Coordinator.YouTubeEnabled, Is.False);
        for (var i = 0; i < 3; i++) await health.RecordAsync(Core.Acquisition.EngineError.ExtractorBroken);
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => row.IsOn && row.Description == "Ошибки извлечения · 25 % успешных за сутки");
        Assert.That(Row(page, "Обновить yt-dlp").IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task SoundCloudRowSwitchesTheSourceAndShowsItsState()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        var health = new Core.Sources.SoundCloud.SoundCloudHealth(h.Library.Writer, h.Library.Time);
        await using var shell = ShellHarness.Create();
        using var settings = new SettingsViewFixture(shell.Navigator, downloads: h.Coordinator, soundCloud: health);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var root = (SettingsView)shell.Shell.SelectedTab.Stack.Top.View!;
        var wifi = root.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "SourcesWifiOnly");
        Assert.That(wifi.IsOn, Is.False);

        // The last search ended with a block of the network: the row tells it and the time of the attempt.
        var time = TimeZoneInfo.ConvertTime(h.Library.Time.GetUtcNow(), TimeZoneInfo.Local).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        shell.Click((Button)wifi.FocusTarget);
        ShellHarness.PumpUntil(() => wifi.IsOn);
        var page = Open<SourcesSettingsView>(shell, "Источники");
        var row = Row(page, "SoundCloud");
        ShellHarness.PumpUntil(() => row.Description == "За сутки операций не было");
        await health.RecordAsync(Core.Sources.SoundCloud.SoundCloudError.Blocked);
        Assert.That(row.IsOn, Is.True, "SoundCloud is on by default");
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => !row.IsOn);
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => row.IsOn && row.Description == "Недоступен из текущей сети · 0 % успешных за сутки · последняя попытка в " + time);
        Assert.That(h.Coordinator.WifiOnly, Is.True);

        // Switched off: the search does not call SoundCloud at all.
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => !row.IsOn);
        Assert.That(h.Coordinator.SoundCloudEnabled, Is.False);
        ShellHarness.PumpUntil(() => row.Description == "Выключен");
        Assert.That(row.Description, Is.EqualTo("Выключен"), "a source that is off does not say «Работает»");
        await using var rig = await Sources.SoundCloudRig.CreateAsync();
        var soundCloud = new Core.Sources.SoundCloud.SoundCloudSearch(rig.Client, new Core.Metadata.Outbound.ExternalServices(h.Settings),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Sources.SoundCloud.SoundCloudSearch>.Instance);
        var youtube = new Search.FakeSource { Results = _ => [Search.Raws.Track("vid00000001", "Archangel", "Burial")] };
        var results = await Search.OnlineRig.RunAsync(Search.OnlineRig.Create(rig.Library, [youtube, soundCloud]), "Burial Archangel");
        Assert.That(results.Sources.Select(s => s.Name), Is.EqualTo(new[] { "YouTube Music" }));
        Assert.That(rig.Web.Requests, Is.Empty, "the source is not called");

        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => row.IsOn);
        Assert.That(soundCloud.IsEnabled, Is.True, "the next search includes SoundCloud without a restart");
    }

    [AvaloniaTest]
    public async Task AlbumSourcePriorityIsChosenInTheSourcesGroup()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        await using var shell = ShellHarness.Create();
        var preferences = new MemorySettings();
        using var settings = new SettingsViewFixture(shell.Navigator, downloads: h.Coordinator, appSettings: preferences);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = Open<SourcesSettingsView>(shell, "Источники");
        var labels = page.GetVisualDescendants().OfType<SettingsRow>().Select(r => r.Label).ToList();
        Assert.That(labels, Is.SupersetOf(new[] { "YouTube", "SoundCloud", "Bandcamp", "Soulseek", "yt-dlp" }));
        Assert.That(labels, Does.Not.Contain("Telegram"));
        var row = Row(page, "Приоритет источников для альбомов");

        Assert.That(row.Value, Is.EqualTo("Официальные"));
        Assert.That(row.Name, Is.EqualTo("AlbumSourcePriority"));
        var button = (Button)row.FocusTarget;
        button.BringIntoView();
        shell.Pump();
        shell.Click(button);
        var options = Visible<RadioButton>(shell.View.Sheets).Select(AutomationProperties.GetName).ToList();
        Assert.That(options, Is.EqualTo(new[] { "Официальные", "Качество" }));
        Click(Visible<RadioButton>(shell.View.Sheets).Single(option => AutomationProperties.GetName(option) == "Качество"));

        Assert.That(Row(page, "Приоритет источников для альбомов").Value, Is.EqualTo("Качество"));
        Assert.That(Core.Acquisition.Discography.AlbumSourcePolicy.Read(preferences), Is.EqualTo(Core.Acquisition.Discography.AlbumSourcePriority.Quality));
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task ASourceSwitchedOnInDownloads_IsOnInTheOpenSettings()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        await using var shell = ShellHarness.Create();
        using var settings = new SettingsViewFixture(shell.Navigator, downloads: h.Coordinator);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = Open<SourcesSettingsView>(shell, "Источники");
        var row = Row(page, "SoundCloud");
        ShellHarness.PumpUntil(() => row.IsOn);

        // «Включить источник» of a job in «Загрузки» while «Настройки» stays open.
        await h.Coordinator.SetSoundCloudAsync(false);
        ShellHarness.PumpUntil(() => !row.IsOn);
        Assert.That(row.IsOn, Is.False, "the open page heard the switch");
        await h.Coordinator.SetSoundCloudAsync(true);
        ShellHarness.PumpUntil(() => row.IsOn);

        Assert.That(row.IsOn, Is.True, "the switch shows what is stored, so a tap does not turn the source off");
        shell.Click((Button)row.FocusTarget);
        ShellHarness.PumpUntil(() => !row.IsOn);
        Assert.That(h.Coordinator.SoundCloudEnabled, Is.False, "the tap turns it off, as the switch showed");
    }

    [AvaloniaTest]
    [TestCase("YouTubeSource")]
    [TestCase("SoundCloudSource")]
    [TestCase("BandcampSource")]
    [TestCase("SourcesWifiOnly")]
    public async Task ASwitchWhoseWorkFailsSaysSoAndShowsWhatIsStored(string name)
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        using var settings = new SettingsViewFixture(downloads: h.Coordinator);
        var view = new StackPanel { Children = { new SourcesSettingsView(settings.Model), new SettingsView(settings.Model) } };
        var window = DesignTestApp.Show(view);
        try
        {
            var row = view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == name);
            var before = row.IsOn;

            // The preference is written first, the downloads follow: that part can fail with the disk or the database.
            h.Coordinator.Sources.Toggled += (_, _) => throw new IOException("The jobs cannot be read.");
            h.Coordinator.WifiOnlyChanged += () => throw new IOException("The jobs cannot be read.");
            Click((Button)row.FocusTarget);
            ShellHarness.PumpUntil(() => settings.Messages.Current is not null && row.IsOn != before);

            Assert.That(settings.Messages.Current?.Text, Is.EqualTo(Strings.SettingsFailed));
            Assert.That(row.IsOn, Is.Not.EqualTo(before), "the switch shows the stored preference");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task FolderAccessExplainsBothGrants(bool audio)
    {
        await using var shell = ShellHarness.Create();
        shell.Library.Storage.HasAudioPermission = audio;
        using var settings = new SettingsViewFixture(shell.Navigator, shell.Library.Storage);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = Open<StorageSettingsView>(shell);
        var row = Row(page, "Доступ");
        Assert.That(row.Value, Is.EqualTo("Только папка Music/\u2060PocketMusic"));
        shell.Click((Button)row.FocusTarget);
        var text = string.Join(" ", VisibleText(shell.View).Select(t => t.Text));
        Assert.That(text, Does.Contain("Очистить данные").And.Contain("Файлы коллекции останутся"));
        Assert.That(text, Does.Contain(audio ? "Отозвать доступ" : "не выдан"));
    }

    [AvaloniaTest]
    public async Task HomeGearOpensSettingsAndBackFromSubpagesRestoresTheScroll()
    {
        await using var shell = ShellHarness.Create(fontScale: 2);
        using var settings = new SettingsViewFixture(shell.Navigator, shell.Library.Storage);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        shell.StartAlbum();

        shell.Click("SettingsButton");
        var root = (SettingsView)shell.Shell.SelectedTab.Stack.Top.View!;
        Assert.That(Visible<SettingsRow>(root).Select(row => row.Label), Is.EqualTo(new[]
        {
            "Только по Wi-Fi", "Автопродолжение", "Звук", "Источники", "Оформление", "Резервные копии", "Дополнительно",
        }));
        Assert.That(VisibleText(root).Select(label => label.Text), Does.Not.Contain("Приватность").And.Not.Contain("Лицензии"));
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Get<Control>("TabBar").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Shell.MiniPlayer!.IsVisible, Is.True);

        double offset = 0;
        var storage = Open<StorageSettingsView>(shell);
        var trash = CheckChild(storage, "Корзина", typeof(SettingsTrashRef), typeof(StoredItemsView));
        Assert.That(VisibleText(trash).Select(label => label.Text), Does.Contain("Корзина пуста").And.Contain("Удалённые треки хранятся здесь 30 дней"));
        AssertBack(storage);
        Assert.That(Scroller(storage).Offset.Y, Is.GreaterThanOrEqualTo(0));
        AssertBack(root);

        var more = Open<MoreSettingsView>(shell, "Дополнительно");
        var hidden = CheckChild(more, "Скрытое", typeof(SettingsHiddenRef), typeof(StoredItemsView));
        Assert.That(VisibleText(hidden).Select(text => text.Text), Does.Contain("Скрытого нет"));
        AssertBack(more);
        var about = Open<AboutSettingsView>(shell, "О приложении");
        CheckChild(about, "Внешние сервисы", typeof(SettingsExternalServicesRef), typeof(ExternalServicesView));
        AssertBack(about);
        CheckChild(about, "Что приложение отправляло", typeof(SettingsOutboundLogRef), typeof(OutboundLogView));
        AssertBack(about);
        AssertBack(more);
        AssertBack(root);
        var sources = Open<SourcesSettingsView>(shell, "Источники");
        CheckChild(sources, "yt-dlp", typeof(SettingsExtractorRef), typeof(ExtractorSettingsView));
        AssertBack(sources);
        AssertBack(root);
        shell.Click(root.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SettingsBackButton"));
        Assert.That(shell.Shell.SelectedTab.Stack.CanPop, Is.False);

        Control CheckChild(Control parent, string title, Type route, Type view)
        {
            var button = (Button)Row(parent, title).FocusTarget;
            button.BringIntoView();
            shell.Pump();
            offset = Scroller(parent).Offset.Y;
            shell.Click(button);
            Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
            Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf(route));
            var subpage = shell.Shell.SelectedTab.Stack.Top.View!;
            Assert.That(subpage, Is.TypeOf(view));
            Assert.That(VisibleText(subpage).Count(label => label.Text == title), Is.EqualTo(1));
            Assert.That(Scroller(subpage).VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Hidden));
            return subpage;
        }

        void AssertBack(Control expected)
        {
            var top = shell.Shell.SelectedTab.Stack.Top;
            shell.Click(top.View!.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SettingsBackButton"));
            Assert.That(shell.Shell.SelectedTab.Stack.Top.View, Is.SameAs(expected));
            Assert.That(Scroller(expected).Offset.Y, Is.EqualTo(shell.Shell.SelectedTab.Stack.Top.ScrollAnchor?.Y ?? offset).Within(1));
        }
    }

    [AvaloniaTest]
    public async Task M2PageTitlesWrapInsideTheRightInsetOnANarrowScreenAtLargeType()
    {
        await using var shell = ShellHarness.Create(width: 280, fontScale: 1.3);
        using var settings = new SettingsViewFixture(shell.Navigator, shell.Library.Storage);
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        foreach (NavRef route in new NavRef[] { new SettingsExtractorRef(), new SettingsExternalServicesRef(), new SettingsOutboundLogRef() })
        {
            shell.Navigator.Open(route);
            shell.Pump();
            var page = shell.Shell.SelectedTab.Stack.Top.View!;
            var title = page.GetVisualDescendants().OfType<RootHeader>().Single().Title;
            Assert.That(title.TextWrapping, Is.EqualTo(Avalonia.Media.TextWrapping.Wrap), title.Text);
            Assert.That(title.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None), title.Text);
            Assert.That(title.MaxLines, Is.Zero);
            DesignControlTests.AssertInside(title, page);
            DesignResourceTests.AssertSharedRows(page);
            Assert.That(shell.BoundsInWindow(page).Right - shell.BoundsInWindow(title).Right, Is.EqualTo(16).Within(1));
            if (route is SettingsOutboundLogRef)
                Assert.That(title.TextLayout.TextLines.Count, Is.GreaterThan(1));
            Assert.That(shell.View.HandleBack(), Is.True);
        }
    }

    [AvaloniaTest]
    public void PathsUseTheFullSecondaryLineAndRowsMatchTheirCards()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Cache = 5600;
        var storage = new StorageSettingsView(fixture.Model);
        var backup = new BackupSettingsView(fixture.Model);
        var window = DesignTestApp.Show(storage);
        try
        {
            foreach (var (page, label, value) in new (Control, string, string)[]
            {
                (storage, "Папка коллекции", "Music/\u2060PocketMusic"),
                (backup, "Папка копий", "Music/\u2060PocketMusic/.backup"),
            })
            {
                window.Content = page;
                window.UpdateLayout();
                var row = Row(page, label);
                var card = row.FindAncestorOfType<SettingsCard>()!;
                var primary = VisibleText(row).Single(text => text.Text == label);
                var path = VisibleText(row).Single(text => text.Text == value);
                var labelOrigin = primary.TranslatePoint(default, card)!.Value;
                var pathOrigin = path.TranslatePoint(default, card)!.Value;
                Assert.That(pathOrigin.Y, Is.GreaterThan(labelOrigin.Y));
                Assert.That(labelOrigin.X, Is.EqualTo(SettingsCard.Inset).Within(1));
                Assert.That(pathOrigin.X, Is.EqualTo(labelOrigin.X).Within(1));
                Assert.That(path.Bounds.Height, Is.LessThan(24), value);
            }
            window.Content = storage;
            window.UpdateLayout();
            var cache = Row(storage, "Кэш");
            var valueText = VisibleText(cache).Single(text => text.Text == "5,6 КБ");
            var action = ButtonNamed(cache, "Очистить");
            Assert.That(action.Classes, Does.Contain("text"));
            DesignControlTests.AssertInside(valueText, cache);
            DesignControlTests.AssertInside(action, cache);
            var labelText = VisibleText(cache).Single(text => text.Text == "Кэш");
            var textCenter = (labelText.TranslatePoint(default, cache)!.Value.Y
                + valueText.TranslatePoint(new Point(0, valueText.Bounds.Height), cache)!.Value.Y) / 2;
            var actionCenter = action.TranslatePoint(new Point(0, action.Bounds.Height / 2), cache)!.Value.Y;
            Assert.That(actionCenter, Is.EqualTo(textCenter).Within(1));
            Assert.That(valueText.TranslatePoint(default, cache)!.Value.X + valueText.Bounds.Width,
                Is.LessThanOrEqualTo(action.TranslatePoint(default, cache)!.Value.X + .5));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SettingsIndicatorShowsOnScrollAndHidesAtRest()
    {
        using var fixture = new SettingsViewFixture();
        var page = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(page, font: new DesignControlTests.Font(2));
        try
        {
            var scroller = Scroller(page);
            Assert.That(scroller.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Hidden));
            scroller.Offset = new Vector(0, 150);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.That(scroller.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto));
            ShellHarness.Wait(ScrollIndicator.Linger + TimeSpan.FromMilliseconds(150));
            Assert.That(scroller.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Hidden));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ChoiceSheetsApplyInPlaceAndPreampCanBeAdjustedOnlyInAutoMode()
    {
        await using var shell = ShellHarness.Create(fontScale: 2);
        var app = (App)Application.Current!;
        using var settings = new SettingsViewFixture(shell.Navigator, store: App.Services!.GetRequiredService<ISettingsStore>());
        using var services = Register(shell, settings, new RecordingLibraryCommands());
        try
        {
            shell.Click("SettingsButton");
            var root = (SettingsView)shell.Shell.SelectedTab.Stack.Top.View!;
            var page = Open<SoundSettingsView>(shell, "Звук");
            var loudness = Row(page, "Выравнивание громкости");
            var label = VisibleText(loudness).Single(text => text.Text == "Выравнивание громкости");
            var value = VisibleText(loudness).Single(text => text.Text == "Авто");
            Assert.That(value.TranslatePoint(default, loudness)!.Value.Y, Is.GreaterThan(label.TranslatePoint(default, loudness)!.Value.Y));
            Assert.That(value.DesiredSize.Width, Is.LessThanOrEqualTo(loudness.Bounds.Width));
            var peer = ControlAutomationPeer.CreatePeerForElement(loudness.FocusTarget);
            Assert.That(peer.GetName(), Is.EqualTo("Выравнивание громкости, выбор, Авто, Авто: по альбому при воспроизведении подряд, иначе по трекам"));
            Assert.That(peer.GetChildren(), Is.Empty);

            shell.Click((Button)loudness.FocusTarget);
            Assert.That(shell.View.Sheets.IsOpen, Is.True);
            Assert.That(Visible<Button>(shell.View.Sheets).Select(AutomationProperties.GetName), Does.Not.Contain("Сохранить"));
            Assert.That(shell.View.HandleBack(), Is.True);
            Assert.That(shell.View.Sheets.IsOpen, Is.False);
            Assert.That(shell.Shell.SelectedTab.Stack.Top.View, Is.SameAs(page));

            shell.Click((Button)loudness.FocusTarget);
            Click(Visible<RadioButton>(shell.View.Sheets).Single(button => AutomationProperties.GetName(button) == "Выкл"));
            Assert.That(loudness.Value, Is.EqualTo("Выкл"));
            Assert.That(Visible<SettingsRow>(page).Any(row => AutomationProperties.GetName(row.FocusTarget)?.StartsWith("Предусилитель,") == true), Is.False);
            shell.Click((Button)loudness.FocusTarget);
            Click(Visible<RadioButton>(shell.View.Sheets).Single(button => AutomationProperties.GetName(button) == "Авто"));

            shell.Click((Button)Row(page, "Предусилитель").FocusTarget);
            var slider = Visible<Slider>(shell.View.Sheets).Single();
            slider.Value = -2;
            Assert.That(Row(page, "Предусилитель").Value, Is.EqualTo("−2\u00A0дБ"));
            slider.Value = 6;
            Assert.That(ButtonNamed(shell.View.Sheets, "Увеличить предусилитель").IsEnabled, Is.False);
            shell.View.HandleBack();

            Assert.That(shell.View.HandleBack(), Is.True);
            shell.Pump();
            var list = Scroller(root);
            var autoplay = Row(root, "Автопродолжение");
            Assert.That(autoplay.IsOn, Is.False, "off until the owner asks for it");
            shell.Click((Button)autoplay.FocusTarget);
            Assert.That(settings.Store.Get(SettingsKeys.Autoplay), Is.True);
            Assert.That(AutomationProperties.GetName(autoplay.FocusTarget), Does.StartWith("Автопродолжение, переключатель, включён"));

            var themeButton = (Button)Row(root, "Оформление").FocusTarget;
            themeButton.BringIntoView();
            shell.Pump();
            var scroll = list.Offset.Y;
            Assert.That(scroll, Is.GreaterThan(0));
            shell.Click(themeButton);
            Click(Visible<RadioButton>(shell.View.Sheets).Single(button => AutomationProperties.GetName(button) == "Светлая"));
            Assert.That(app.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Light));
            Assert.That(Row(root, "Оформление").Value, Is.EqualTo("Светлая"));
            Assert.That(shell.View.Sheets.IsOpen, Is.True);
            Assert.That(shell.Shell.SelectedTab.Stack.Top.View, Is.SameAs(root));
            Assert.That(list.Offset.Y, Is.EqualTo(scroll).Within(1));

            await settings.Store.SetAsync(SettingsKeys.Theme, ThemeChoice.Dark);
            Assert.That(Visible<RadioButton>(shell.View.Sheets).Single(radio => radio.IsChecked == true)
                .GetValue(AutomationProperties.NameProperty), Is.EqualTo("Тёмная"));
            var accent = Row(shell.View.Sheets, "Цвет из обложки");
            Assert.That(AutomationProperties.GetName(accent.FocusTarget), Is.EqualTo("Цвет из обложки, переключатель, включён, Фон, кнопки и переключатели берут цвет из обложки трека"));
            shell.Click((Button)accent.FocusTarget);
            Assert.That(app.Theme.ArtworkEnabled, Is.False);
            Assert.That(shell.View.HandleBack(), Is.True);
            Assert.That(shell.View.Sheets.IsOpen, Is.False);
        }
        finally
        {
            await settings.Store.SetAsync(SettingsKeys.Theme, ThemeChoice.System);
            await settings.Store.SetAsync(SettingsKeys.CoverAccent, true);
            await settings.Store.SetAsync(SettingsKeys.Autoplay, false);
            await settings.Store.SetAsync(SettingsKeys.Preamp, 0);
        }
    }

    [AvaloniaTest]
    [TestCase(2, 8, "2 трека · 8 копий · 30 МБ")]
    [TestCase(0, 1, "1 копия · 30 МБ")]
    [TestCase(3, 0, "3 трека · 30 МБ")]
    [TestCase(0, 0, "Пусто")]
    public void TrashSummaryCountsPreviousCopiesApartFromTracks(int tracks, int copies, string expected)
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Loading = new();
        var view = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view);
        try
        {
            fixture.Usage.Loading.SetResult(new(true, 1, 1, 1, 30_000_000, tracks, 0) { TrashCopyCount = copies });
            ShellHarness.PumpUntil(() => fixture.Model.Usage is not null);
            Assert.That(Row(view, "Корзина").Value, Is.EqualTo(expected));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void StoragePlaceholdersResolveAndClearHasItsOwnFocus()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Loading = new();
        fixture.Usage.CacheLoading = new();
        var view = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view, font: new DesignControlTests.Font(2));
        try
        {
            Assert.That(Visible<Skeleton>(view), Is.Empty);
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(150));
            ShellHarness.PumpUntil(() => Visible<Skeleton>(view).Count() == 2);
            Assert.That(Visible<Skeleton>(view).Count(), Is.EqualTo(2));
            foreach (var skeleton in Visible<Skeleton>(view))
            {
                var card = skeleton.GetVisualAncestors().OfType<Border>().First(border => border is SettingsCard or StorageSummary);
                Assert.That(skeleton.Background, Is.Not.EqualTo(card.Background));
            }

            fixture.Usage.Cache = 312_000_000;
            fixture.Usage.Loading.SetResult(new(true, 42_100_000_000, 5120, 18_300_000_000, 0, 0, 0));
            fixture.Usage.CacheLoading.SetResult(fixture.Usage.Cache);
            fixture.Usage.CacheLoading = null;
            ShellHarness.PumpUntil(() => fixture.Model.CacheBytes is not null && fixture.Model.Usage is not null);
            Assert.That(VisibleText(view).Select(text => text.Text),
                Does.Contain("42,1 ГБ").And.Contain("5\u00a0120 треков").And.Contain("Свободно 18,3 ГБ"));
            Assert.That(Row(view, "Кэш").Value, Is.EqualTo("312 МБ"));
            var clear = ButtonNamed(view, "Очистить");
            Assert.That(clear.Focusable && clear.IsEnabled, Is.True);
            Click(clear);
            Assert.That(clear.IsEnabled, Is.False);
            Assert.That(Row(view, "Кэш").Value, Is.EqualTo("0 Б"));
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Кэш очищен · освобождено 312 МБ"));

            fixture.Access.HasCollectionAccess = false;
            fixture.Access.RaiseChanged();
            Assert.That(VisibleText(view).Select(text => text.Text), Does.Contain("Нет доступа к файлам"));
            Click(ButtonNamed(view, "Дать доступ"));
            Assert.That(fixture.Access.RequestCount, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void AQuickReadAfterASlowOneTakesThePlaceholdersAway(bool succeeds)
    {
        using var fixture = new SettingsViewFixture();
        TaskCompletionSource<StorageUsage> slow = new();
        TaskCompletionSource<long> slowCache = new();
        fixture.Usage.Loading = slow;
        fixture.Usage.CacheLoading = slowCache;
        var view = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view);
        try
        {
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(150));
            ShellHarness.PumpUntil(() => Visible<Skeleton>(view).Count() == 2);

            // The second read ends before its own placeholder is due.
            fixture.Usage.Loading = new();
            fixture.Usage.CacheLoading = new();
            var usage = fixture.Model.RefreshUsageAsync();
            var cache = fixture.Model.RefreshCacheAsync();
            if (succeeds)
            {
                fixture.Usage.Loading.SetResult(new(true, 42_100_000_000, 5120, 18_300_000_000, 0, 0, 0));
                fixture.Usage.CacheLoading.SetResult(312_000_000);
            }
            else
            {
                fixture.Usage.Loading.SetException(new IOException());
                fixture.Usage.CacheLoading.SetException(new IOException());
            }
            ShellHarness.PumpUntil(() => usage.IsCompleted && cache.IsCompleted);
            slow.SetResult(new(true, 1, 1, 1, 0, 0, 0));
            slowCache.SetResult(1);
            Dispatcher.UIThread.RunJobs();

            Assert.That(fixture.Model.IsUsageLoading, Is.False);
            Assert.That(fixture.Model.IsCacheLoading, Is.False);
            Assert.That(Visible<Skeleton>(view), Is.Empty);
            Assert.That(fixture.Model.Usage?.TrackCount, Is.EqualTo(succeeds ? 5120 : null));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task FindMusicUsesTheHomeStackAndResumesSearchAfterAccessIsGranted()
    {
        await using var import = await ImportFixture.CreateAsync();
        await using var shell = ShellHarness.Create();
        using var fixture = new SettingsViewFixture(shell.Navigator, shell.Library.Storage);
        using var services = Register(shell, fixture, new RecordingLibraryCommands(), () =>
        {
            var folders = new FolderStepViewModel(shell.Status, shell.Library.AppState,
                new FolderFinder(shell.Library.Storage, NullLogger<FolderFinder>.Instance), import.Service, shell.Library.Storage,
                import.Data.Files, NullLogger<FolderStepViewModel>.Instance, watchFirstRun: false);
            return new FolderSearchViewModel(folders, shell.Gate, shell.Library.Storage);
        });

        var license = LicenseViews.Entries().First();
        NavRef[] routes = [new SettingsRef(), new SettingsTrashRef(), new SettingsHiddenRef(), new SettingsFolderSearchRef(),
            new SettingsLicensesRef(), new SettingsLicenseRef(license), new SettingsExtractorRef(),
            new SettingsExternalServicesRef(), new SettingsOutboundLogRef()];
        foreach (var route in routes)
        {
            Assert.That(shell.Navigator.CanOpen(route), Is.True, route.ToString());
            var registered = shell.Navigator.Pages.Create(route);
            Assert.That(registered, Is.Not.Null);
            Assert.That(registered!.AvailableWithoutCollection, Is.True);
            Assert.That(registered.GetOrCreateView(), Is.Not.Null);
        }

        shell.Click("SettingsButton");
        var page = Open<MoreSettingsView>(shell, "Дополнительно");
        var list = Scroller(page);
        list.Offset = new Vector(0, 300);
        shell.Pump();
        var offset = list.Offset.Y;
        Click((Button)Row(page, "Найти музыку на телефоне").FocusTarget);
        shell.Pump();
        var search = shell.Shell.SelectedTab.Stack.Top;
        Assert.That(search.Target, Is.TypeOf<SettingsFolderSearchRef>());
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        var folders = ((FolderSearchViewModel)search.ViewModel).Folders;
        ShellHarness.PumpUntil(() => !folders.IsSearching);
        Assert.That(folders.ShowNothingFound, Is.True);

        shell.View.HandleBack();
        shell.Pump();
        Assert.That(Scroller((MoreSettingsView)shell.Shell.SelectedTab.Stack.Top.View!).Offset.Y, Is.EqualTo(offset).Within(1));
        page = (MoreSettingsView)shell.Shell.SelectedTab.Stack.Top.View!;
        shell.Library.Storage.HasCollectionAccess = false;
        shell.Status.Set(CollectionStatus.WaitingForAccess);
        shell.Library.Storage.RaiseChanged();
        Click((Button)Row(page, "Найти музыку на телефоне").FocusTarget);
        shell.Pump();
        var view = shell.Shell.SelectedTab.Stack.Top.View!;
        Assert.That(Visible<AccessGateView>(view).Count(), Is.EqualTo(1));
        var root = Path.GetDirectoryName(Path.GetDirectoryName(shell.Library.CollectionRoot))!;
        var folder = Path.Combine(root, "Download", "Music");
        Directory.CreateDirectory(folder);
        for (var index = 1; index <= 30; index++)
            File.WriteAllBytes(Path.Combine(folder, $"track-{index:00}.mp3"), import.Mp3($"Track {index:00}", trackNo: index));

        shell.Library.Storage.HasCollectionAccess = true;
        shell.Status.Set(CollectionStatus.Ready);
        shell.Library.Storage.RaiseChanged();
        folders = ((FolderSearchViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel).Folders;
        ShellHarness.PumpUntil(() => !folders.IsSearching && folders.Folders.Count == 1);
        var found = folders.Folders.Single();
        Assert.That(found.Line, Does.Contain("Download/Music").And.Contain("30 файлов"));
        Assert.That(Visible<AccessGateView>(view), Is.Empty);
        found.IsCopy = true;
        await folders.StartCommand.ExecuteAsync(null);
        await import.Service.WaitIdleAsync();
        Assert.That(import.Tracks(), Is.EqualTo(30));
        Assert.That(Directory.EnumerateFiles(folder).Count(), Is.EqualTo(30));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<SettingsMoreRef>());
    }

    [AvaloniaTest]
    public void HiddenAndTrashMenusUseUndoAndRequireConfirmationForDeletion()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Items = new([new StoredTrack(17, "Test track", "Artist", fixture.Clock.GetUtcNow().AddDays(-16))],
            [new HiddenAlbum(5, "Test album", "Artist")]);
        var commands = new RecordingLibraryCommands();
        var model = Stored(fixture, commands);
        var trash = new StoredItemsView(model, trash: true);
        var sheets = new SheetHost { Page = trash };
        var window = DesignTestApp.Show(sheets);
        try
        {
            Assert.That(Row(trash, "Test track").Value, Is.EqualTo("Осталось 14 дней"));
            Click(ButtonNamed(trash, "Очистить корзину"));
            Assert.That(commands.Calls, Is.Empty);
            Assert.That(VisibleText(Visible<BottomSheet>(sheets).Last()).Select(label => label.Text), Does.Contain("Удалить 1 трек навсегда?"));
            Click(ButtonNamed(sheets, "Отмена"));
            Assert.That(commands.Calls, Is.Empty);

            var row = Row(trash, "Test track");
            window.UpdateLayout();
            var corner = row.TranslatePoint(new Point(2, row.Bounds.Height - 2), window)!.Value;
            DesignControlTests.Tap(window, corner);
            Assert.That(sheets.IsOpen, Is.True);
            Click(ButtonNamed(sheets, "Восстановить"));
            Assert.That(commands.Calls, Is.EqualTo(new[] { ("restore", 17L) }));
            fixture.Messages.Activate(fixture.Messages.Current!);
            Assert.That(commands.Calls.Last(), Is.EqualTo(("trash", 17L)));
            Assert.That(commands.UndoTrashTime, Is.EqualTo(fixture.Clock.GetUtcNow().AddDays(-16)));

            Click(ButtonNamed(trash, "Действия, Test track"));
            Click(ButtonNamed(sheets, "Удалить сейчас"));
            Assert.That(commands.Calls, Has.Count.EqualTo(2));
            Click(ButtonNamed(sheets, "Удалить"));
            Assert.That(commands.Calls.Last(), Is.EqualTo(("purge", 17L)));
        }
        finally { window.Close(); }

        var hidden = new StoredItemsView(Stored(fixture, commands), trash: false);
        window = DesignTestApp.Show(hidden);
        try
        {
            var headings = VisibleText(hidden).Where(text => AutomationProperties.GetHeadingLevel(text) == 2).Select(text => text.Text);
            Assert.That(headings, Is.EqualTo(new[] { "Треки", "Альбомы" }));
            var calls = commands.Calls.Count;
            DesignControlTests.TapRowCorner(window, Row(hidden, "Test track"), 0);
            DesignControlTests.TapRowCorner(window, Row(hidden, "Test album"), 0);
            Assert.That(commands.Calls, Has.Count.EqualTo(calls));
            Click(ButtonNamed(Row(hidden, "Test track"), "Вернуть"));
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Возвращено"));
            fixture.Messages.Activate(fixture.Messages.Current!);
            Assert.That(commands.Calls.TakeLast(2), Is.EqualTo(new[] { ("unhide", 17L), ("hide", 17L) }));
            Click(ButtonNamed(Row(hidden, "Test album"), "Вернуть"));
            Assert.That(commands.Calls.Last(), Is.EqualTo(("unhide album", 5L)));

            fixture.Usage.Items = new([], [new HiddenAlbum(5, "Test album", "Artist")]);
            var albumsOnly = new StoredItemsView(Stored(fixture, commands), trash: false);
            window.Content = albumsOnly;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.That(VisibleText(albumsOnly).Where(text => AutomationProperties.GetHeadingLevel(text) == 2).Select(text => text.Text),
                Is.EqualTo(new[] { "Альбомы" }));

            fixture.Usage.Items = new([], []);
            var empty = new StoredItemsView(Stored(fixture, commands), trash: false);
            window.Content = empty;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.That(VisibleText(empty).Select(text => text.Text), Does.Contain("Скрытого нет").And.Contain("Скрытые треки не показываются в списках и поиске"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TrashShowsPreviousCopySizeAndRetentionAndOffersRestoreOnlyForUndamagedCopies()
    {
        using var fixture = new SettingsViewFixture();
        var now = fixture.Clock.GetUtcNow();
        fixture.Usage.Items = new([], [])
        {
            PreviousCopies =
            [
                new(10, 10, 1, "Трек", "Кино", 1024, now.AddDays(-2), false, false, new(10, "available"), null),
                new(11, 11, 2, "Другой трек", "Кино", 2048, now, true, false, null, null),
            ],
        };
        var trash = new StoredItemsView(Stored(fixture, new RecordingLibraryCommands()), trash: true);
        var sheets = new SheetHost { Page = trash };
        var window = DesignTestApp.Show(sheets);
        try
        {
            var previous = Row(trash, "Прежняя копия: Кино - Трек");
            Assert.That(previous.Description, Is.EqualTo(SettingsText.Size(1024) + " · Осталось 28 дней"));
            Assert.That(Row(trash, "Повреждённая копия: Кино - Другой трек").Description,
                Does.Contain("Осталось 30 дней"));
            Click(ButtonNamed(trash, "Действия, Прежняя копия: Кино - Трек"));
            Assert.That(ButtonNamed(sheets, "Вернуть прежний"), Is.Not.Null);
            sheets.TryCloseTop();
            Click(ButtonNamed(trash, "Действия, Повреждённая копия: Кино - Другой трек"));
            Assert.That(Visible<Button>(Visible<BottomSheet>(sheets).Last())
                .Select(button => AutomationProperties.GetName(button)), Does.Not.Contain("Вернуть прежний"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ConfirmedEmptyTrashPurgesTheExactTrackIds()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Items = new([new StoredTrack(17, "First", "Artist", null),
            new StoredTrack(42, "Second", "Artist", null), new StoredTrack(51, "Third", "Artist", null)], []);
        var commands = new RecordingLibraryCommands();
        var trash = new StoredItemsView(Stored(fixture, commands), trash: true);
        var sheets = new SheetHost { Page = trash };
        var window = DesignTestApp.Show(sheets);
        try
        {
            Click(ButtonNamed(trash, "Очистить корзину"));
            Assert.That(commands.Calls, Is.Empty);
            Assert.That(VisibleText(Visible<BottomSheet>(sheets).Last()).Select(label => label.Text), Does.Contain("Удалить 3 трека навсегда?"));

            // A track trashed after the confirmation opens is outside its scope.
            fixture.Usage.Items = fixture.Usage.Items with
            { Tracks = [.. fixture.Usage.Items.Tracks, new StoredTrack(98, "New", "Artist", null)] };
            Click(ButtonNamed(sheets, "Удалить"));
            Assert.That(commands.Calls, Is.EqualTo(new[] { ("purge", 17L), ("purge", 42L), ("purge", 51L) }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AListThatCannotBeReadAtFirstOffersToTryAgain_AndALaterFailureKeepsItsRows(bool trash)
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Items = new([new StoredTrack(1, "Песня", "Группа", fixture.Clock.GetUtcNow())], []);
        fixture.Usage.ItemsFailure = new IOException("busy");
        var model = Stored(fixture, new RecordingLibraryCommands());
        var view = new StoredItemsView(model, trash);
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            ShellHarness.PumpUntil(() => view.GetVisualDescendants().OfType<ErrorState>().Any());
            Assert.That(fixture.Messages.Current, Is.Null, "the page says it, not a message that goes away");

            fixture.Usage.ItemsFailure = null;
            view.GetVisualDescendants().OfType<ErrorState>().Single().GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
            ShellHarness.PumpUntil(() => VisibleText(view).Any(text => text.Text == "Песня"));
            Assert.That(view.GetVisualDescendants().OfType<ErrorState>(), Is.Empty);

            fixture.Usage.ItemsFailure = new IOException("busy");
            await model.LoadAsync(trash);
            Dispatcher.UIThread.RunJobs();
            Assert.That(VisibleText(view).Select(text => text.Text), Does.Contain("Песня"));
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo(Strings.SettingsFailed));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void LargeHiddenListRealizesOnlyTheViewportAndCoalescesChanges()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Usage.Items = new(Enumerable.Range(1, 2000).Select(id => new StoredTrack(id, $"Track {id}", "Artist", null)).ToArray(), []);
        var view = new StoredItemsView(Stored(fixture, new RecordingLibraryCommands()), trash: false);
        var window = DesignTestApp.Show(view);
        try
        {
            var first = Row(view, "Track 1");
            var list = view.GetVisualDescendants().OfType<ItemsControl>().Single();
            Assert.That(list.ItemCount, Is.EqualTo(2001));
            Assert.That(Visible<SettingsRow>(view).Count(), Is.LessThan(30));

            for (var id = 1001; id <= 1020; id++)
                fixture.Library.Raise(new LibraryChange([id], LibraryChangeKind.Unhidden));
            fixture.Usage.Items = fixture.Usage.Items with { Tracks = fixture.Usage.Items.Tracks.Where(track => track.Id != 1010).ToArray() };
            Assert.That(fixture.Usage.ItemReads, Is.EqualTo(1));
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(500));
            ShellHarness.PumpUntil(() => fixture.Usage.ItemReads == 2);
            window.UpdateLayout();
            Assert.That(list.ItemCount, Is.EqualTo(2000));
            Assert.That(Row(view, "Track 1"), Is.SameAs(first));
            Assert.That(Visible<SettingsRow>(view).Count(), Is.LessThan(30));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void StorageUsageWaitsForTheImportBurstAndCancelsPendingRefreshOnDetach()
    {
        using var fixture = new SettingsViewFixture();
        var view = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(view);
        try
        {
            for (var id = 1; id <= 30; id++)
                fixture.Library.Raise(new LibraryChange([id], LibraryChangeKind.Added));
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(499));
            Dispatcher.UIThread.RunJobs();
            Assert.That(fixture.Usage.UsageReads, Is.EqualTo(1));
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
            ShellHarness.PumpUntil(() => fixture.Usage.UsageReads == 2);
            Assert.That(fixture.Usage.UsageReads, Is.EqualTo(2));

            fixture.Library.Raise(new LibraryChange([31], LibraryChangeKind.Added));
            window.Close();
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            Dispatcher.UIThread.RunJobs();
            Assert.That(fixture.Usage.UsageReads, Is.EqualTo(2));
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    private static StoredItemsViewModel Stored(SettingsViewFixture fixture, RecordingLibraryCommands commands) =>
        new(fixture.Usage, commands, fixture.Library, fixture.Messages, fixture.Clock, NullLogger<StoredItemsViewModel>.Instance);

    internal static ServiceProvider Register(ShellHarness shell, SettingsViewFixture settings, RecordingLibraryCommands commands,
        Func<FolderSearchViewModel>? createFolderSearch = null)
    {
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable,
            true, false, null, null, bundled.Id));
        var registrations = new ServiceCollection()
            .AddSingleton(settings.Model)
            .AddSingleton<INavigator>(shell.Navigator)
            .AddTransient(_ => Stored(settings, commands))
            .AddSingleton(_ => new ExtractorSettingsViewModel(runtime, settings.Clock, NullLogger<ExtractorSettingsViewModel>.Instance))
            .AddTransient(_ => new ExternalServicesViewModel(new ExternalServices(new MemorySettings()), runtime))
            .AddTransient(_ => new OutboundLogViewModel(new OutboundJournal(shell.Library.Writer, settings.Clock),
                settings.Clock, NullLogger<OutboundLogViewModel>.Instance));
        if (createFolderSearch is not null) registrations.AddTransient(_ => createFolderSearch());
        var services = registrations.BuildServiceProvider();
        SettingsPages.Register(shell.Navigator.Pages, services);
        return services;
    }

    internal static T Open<T>(ShellHarness shell, params string[] labels) where T : Control
    {
        if (labels.Length == 0)
        {
            shell.Click("StorageCard");
        }
        else
        {
            foreach (var label in labels)
            {
                var parent = shell.Shell.SelectedTab.Stack.Top.View!;
                var button = (Button)Row(parent, label).FocusTarget;
                button.BringIntoView();
                shell.Pump();
                shell.Click(button);
            }
        }
        return (T)shell.Shell.SelectedTab.Stack.Top.View!;
    }

    private static ScrollViewer Scroller(Control page) => page.GetVisualDescendants().OfType<ScrollViewer>().First();

    internal static SettingsRow Row(Visual root, string label) =>
        Visible<SettingsRow>(root).First(row => AutomationProperties.GetName(row.FocusTarget) is { } name &&
            (name == label || name.StartsWith(label + ",", StringComparison.Ordinal)));

    internal static IEnumerable<string?> Names(Visual root) => Visible<SettingsRow>(root).Select(row => AutomationProperties.GetName(row.FocusTarget));
    internal static IEnumerable<TextBlock> VisibleText(Visual root) => Visible<TextBlock>(root);
    internal static IEnumerable<T> Visible<T>(Visual root) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible && control.IsEffectivelyEnabled ||
            control.IsEffectivelyVisible && control.FindAncestorOfType<BottomSheet>() is null);
    internal static Button ButtonNamed(Visual root, string name) =>
        root.GetVisualDescendants().OfType<Button>().Last(button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == name);
    internal static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
