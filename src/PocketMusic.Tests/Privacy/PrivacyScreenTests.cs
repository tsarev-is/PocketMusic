using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Privacy;

public sealed class PrivacyScreenTests
{
    [Test]
    public async Task JournalLabelsEachBandcampOperationAndDistinguishesPreviewFromDownload()
    {
        await using var library = await TempLibrary.CreateAsync();
        var journal = new OutboundJournal(library.Writer, library.Time);
        var operations = new[] { OutboundOperation.SourceSearch, OutboundOperation.ArtistCatalog, OutboundOperation.Download, OutboundOperation.Preview };
        foreach (var operation in operations)
            await journal.SucceedAsync(await journal.BeginAsync(new OutboundIntent(operation), OutboundProvider.Bandcamp, false, default));
        var model = new OutboundLogViewModel(journal, library.Time, library.Log.For<OutboundLogViewModel>());

        await model.RefreshCommand.ExecuteAsync(null);

        Assert.That(model.Rows.Skip(1).Select(row => row.Text), Is.EquivalentTo(new[]
        {
            "Bandcamp: поиск", "Bandcamp: каталог", "Bandcamp: загрузка", "Bandcamp: предпрослушивание",
        }));
    }

    [Test]
    public void JournalNamesTheLookupOfSimilarArtists()
    {
        var row = OutboundLogViewModel.Format(new OutboundEntry(OutboundOperation.ArtistSimilarity, OutboundProvider.ListenBrainz, DateTimeOffset.UnixEpoch, true, false, false),
            DateTimeOffset.UnixEpoch);

        Assert.That(string.Join(" ", row.Text, row.Detail), Does.Contain("Похожесть и новые релизы").And.Contain("ListenBrainz"));
    }

    [TestCase(OutboundProvider.YouTubeMusic, "YouTube Music")]
    [TestCase(OutboundProvider.SoundCloud, "SoundCloud")]
    [TestCase(OutboundProvider.Bandcamp, "Bandcamp")]
    [TestCase(OutboundProvider.Soulseek, "Soulseek")]
    public void JournalNamesTheRecheckOfTheWishlistWithItsService(OutboundProvider provider, string service)
    {
        var row = OutboundLogViewModel.Format(new OutboundEntry(OutboundOperation.WishlistRecheck, provider, DateTimeOffset.UnixEpoch, true, false, false),
            DateTimeOffset.UnixEpoch);

        Assert.That((row.Text, row.Detail), Is.EqualTo(("Перепроверка желаемого", service + " · 00:00 · успешно")));
    }

    [AvaloniaTest]
    public async Task JournalShowsEmptyStateThenGroupsResultsByLocalDay()
    {
        await using var library = await TempLibrary.CreateAsync();
        library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(3), "test", "test"));
        var journal = new OutboundJournal(library.Writer, library.Time);
        var model = new OutboundLogViewModel(journal, library.Time, library.Log.For<OutboundLogViewModel>());
        var view = new OutboundLogView { DataContext = model };
        var window = DesignTestApp.Show(view);
        try
        {
            Assert.That(view.GetVisualDescendants().OfType<Button>().Any(button =>
                button.Name == "SettingsBackButton" && button.IsEffectivelyVisible), Is.False);
            Dispatcher.UIThread.RunJobs();
            await model.RefreshCommand.ExecutionTask!;
            Assert.That(view.FindControl<TextBlock>("StatusText")!.Text, Is.EqualTo("Приложение ещё ничего не отправляло"));
            await journal.SucceedAsync(await journal.BeginAsync(new OutboundIntent(OutboundOperation.SourceSearch), OutboundProvider.YouTubeMusic, false, default));
            library.Time.Advance(TimeSpan.FromHours(9));
            await journal.BeginAsync(new OutboundIntent(OutboundOperation.Download), OutboundProvider.YouTube, false, default);
            await journal.BeginAsync(null, null, true, default);
            await model.RefreshCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var text = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.That(text, Does.Contain("Вчера").And.Contain("Сегодня"));
            var peers = view.GetVisualDescendants().OfType<SettingsRow>()
                .Select(row => ControlAutomationPeer.CreatePeerForElement(row.FocusTarget)).ToList();
            Assert.That(peers.All(peer => peer.GetChildren().Count == 0), Is.True);
            var spoken = peers.Select(peer => peer.GetName()).ToList();
            Assert.That(spoken, Does.Contain("Поиск в источнике, YouTube Music · 15:00 · успешно"));
            Assert.That(spoken, Does.Contain("Загрузка, YouTube · 00:00 · ошибка"));
            Assert.That(spoken, Does.Contain("Неизвестная операция, Неизвестный сервис · 00:00 · заблокировано"));
            Assert.That(model.Rows[0].Text, Is.EqualTo("Сегодня"));
            var heading = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Сегодня" && t.IsVisible);
            Assert.That(AutomationProperties.GetHeadingLevel(heading), Is.EqualTo(2));
            Assert.That(HeadingMarker.IsMarked(AutomationProperties.GetAutomationId(heading)), Is.True);
            Assert.That(view.GetVisualDescendants().OfType<ListBoxItem>(), Is.Empty);
            library.Time.Advance(TimeSpan.FromDays(2));
            await model.RefreshCommand.ExecuteAsync(null);
            var expectedDate = TimeZoneInfo.ConvertTime(library.Time.GetUtcNow().AddDays(-2), library.Time.LocalTimeZone);
            Assert.That(model.Rows[0].Text, Is.EqualTo(expectedDate.ToString("d MMMM", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"))));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task HeavyJournalKeepsAllEntriesAccessibleWithABoundedNumberOfControls()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<3000)
            INSERT INTO outbound_log(id,operation,provider,at,ok,blocked)
            SELECT i,'Download','YouTube',@at,1,0 FROM n
            """, ("@at", library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
        var model = new OutboundLogViewModel(new OutboundJournal(library.Writer, library.Time), library.Time, library.Log.For<OutboundLogViewModel>());
        var view = new OutboundLogView { DataContext = model };
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            await model.RefreshCommand.ExecutionTask!;
            window.UpdateLayout();
            var list = view.GetVisualDescendants().OfType<ItemsControl>().Single();
            Assert.That(list.ItemCount, Is.EqualTo(3001));
            Assert.That(list.GetVisualDescendants().OfType<TextBlock>().Count(), Is.InRange(1, 100));
            list.ScrollIntoView(list.ItemCount - 1);
            window.UpdateLayout();
            Assert.That(list.ContainerFromIndex(list.ItemCount - 1), Is.Not.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PodcastSwitchesAndSeparateSearchDisclosure()
    {
        await using var rig = await Podcasts.PodcastRig.CreateAsync(false);
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable,
            true, false, null, null, bundled.Id));
        var host = new SheetHost { Page = new ExternalServicesView(new ExternalServicesViewModel(rig.Services, runtime, podcasts: rig.Model.Consent)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row(string name) => window.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == name);
            void Press(Control control)
            {
                control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            var main = Row("PodcastsSwitch");
            var night = Row("PodcastNightSwitch");
            var search = Row("PodcastSearchSwitch");
            Assert.That(main.IsOn || night.IsOn || search.IsOn, Is.False);
            Assert.That(search.IsEnabled || night.IsEnabled, Is.False);
            Press(main.FocusTarget);
            Assert.That(host.IsOpen && !main.IsOn);
            Press(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PodcastConsentAccept"));
            Shell.ShellHarness.PumpUntil(() => main.IsOn && search.IsEnabled && night.IsEnabled);
            Press(search.FocusTarget);
            Assert.That(host.IsOpen && !search.IsOn);
            Press(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PodcastSearchConsentAccept"));
            Shell.ShellHarness.PumpUntil(() => search.IsOn);
            Press(night.FocusTarget);
            Shell.ShellHarness.PumpUntil(() => night.IsOn);
            Press(main.FocusTarget);
            Shell.ShellHarness.PumpUntil(() => !main.IsOn && !night.IsOn && !search.IsOn);
            Assert.That(rig.Http.Calls, Is.Empty);
        }
        finally { window.Close(); }
    }

    [TestCase(OutboundOperation.PodcastFeed, "Лента подкаста")]
    [TestCase(OutboundOperation.PodcastEpisode, "Эпизод подкаста")]
    [TestCase(OutboundOperation.PodcastSearch, "Поиск подкастов через iTunes")]
    public void PodcastJournalNames(OutboundOperation operation, string name)
    {
        var host = operation == OutboundOperation.PodcastSearch ? "itunes.apple.com" : "show.example";
        var row = OutboundLogViewModel.Format(new OutboundEntry(operation, OutboundProvider.PodcastHost,
            DateTimeOffset.UnixEpoch, true, false, Host: host), DateTimeOffset.UnixEpoch);
        Assert.That((row.Text, row.Detail), Is.EqualTo((name, host + " · 00:00 · успешно")));
    }

    [Test]
    public void JournalNamesTheRadioCatalogAndTheServerOfTheStation()
    {
        var catalog = OutboundLogViewModel.Format(new OutboundEntry(OutboundOperation.RadioCatalog, OutboundProvider.RadioBrowser, DateTimeOffset.UnixEpoch, true, false),
            DateTimeOffset.UnixEpoch);
        var stream = OutboundLogViewModel.Format(new OutboundEntry(OutboundOperation.RadioStream, OutboundProvider.RadioStation, DateTimeOffset.UnixEpoch, true, false,
            Host: "nashe1.hostingradio.ru"), DateTimeOffset.UnixEpoch);

        Assert.That((catalog.Text, catalog.Detail), Is.EqualTo(("Каталог радиостанций", "Radio Browser · 00:00 · успешно")));
        Assert.That((stream.Text, stream.Detail), Is.EqualTo(("Поток радиостанции", "nashe1.hostingradio.ru · 00:00 · успешно")));
    }

    [AvaloniaTest]
    public async Task InternetRadioIsOffUntilTheSheetAndTurnsOffAtOnce()
    {
        var settings = new MemorySettings();
        await using var library = await TempLibrary.CreateAsync();
        var services = new ExternalServices(settings, library.Writer);
        await services.InternetRadio.Ready;
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable,
            true, false, null, null, bundled.Id));
        using var consent = new PocketMusic.InternetRadio.RadioConsentViewModel(services, settings);
        var host = new SheetHost { Page = new ExternalServicesView(new ExternalServicesViewModel(services, runtime, radio: consent)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row(string name) => window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == name);
            void Press(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            var radio = Row("InternetRadioSwitch");
            var wifi = Row("RadioWifiOnlySwitch");
            Assert.That((radio.Label, radio.Description, radio.IsOn), Is.EqualTo(("Интернет-радио", Texts.RadioTexts.ServiceHint, false)),
                "off by default");
            Assert.That(AutomationProperties.GetName(radio.FocusTarget), Does.StartWith("Интернет-радио").And.Contain("выключен"));
            Assert.That((wifi.Label, wifi.IsOn), Is.EqualTo(("Радио только по Wi-Fi", false)));

            Press((Button)radio.FocusTarget);
            Assert.That(host.IsOpen, Is.True, "switching it on opens «Что уходит наружу»");
            Assert.That(services.InternetRadio.Enabled, Is.False);
            Press(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RadioConsentAccept"));
            Shell.ShellHarness.PumpUntil(() => radio.IsOn);
            Assert.That(services.InternetRadio.Enabled, Is.True);

            Press((Button)radio.FocusTarget);
            Shell.ShellHarness.PumpUntil(() => !radio.IsOn);
            Assert.That((services.InternetRadio.Enabled, host.IsOpen), Is.EqualTo((false, false)), "off needs no sheet");

            Press((Button)wifi.FocusTarget);
            Assert.That((wifi.IsOn, settings.Get(Core.InternetRadio.RadioStreamGuard.WifiOnlyKey)), Is.EqualTo((true, "on")));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SwitchesExplainOutgoingDataAndWriteThroughToTheirOwners()
    {
        var settings = new MemorySettings();
        await using var library = await Library.TempLibrary.CreateAsync();
        var services = new ExternalServices(settings, library.Writer);
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable,
            true, false, null, null, bundled.Id));
        var view = new ExternalServicesView(new ExternalServicesViewModel(services, runtime));
        var window = DesignTestApp.Show(view);
        try
        {
            var switches = view.GetVisualDescendants().OfType<SettingsRow>().ToList();
            Assert.That(switches, Has.Count.EqualTo(9),
                "MusicBrainz, Cover Art Archive, LRCLIB, the automatic check of yt-dlp, AcoustID, source covers, " +
                "similar artists with new releases, the candidates of «Открытия недели», and the downloads of the subscriptions");
            Assert.That(switches.Select(row => row.Label), Is.Unique, "one switch for «Похожесть и новые релизы»");
            foreach (var row in switches)
            {
                Assert.That(row.IsOn, Is.True);
                Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(48));
                var peer = ControlAutomationPeer.CreatePeerForElement(row.FocusTarget);
                Assert.That(peer.GetChildren(), Is.Empty);
                Assert.That(peer.GetName(), Does.Contain("включён").And.Contain(row.Description!));
                var hint = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == row.Description);
                Assert.That(hint.IsEffectivelyVisible, Is.True);
            }
            var acoustId = switches.Single(row => row.Label == Strings.AcoustIdTitle);
            ((Button)acoustId.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(services.IsEnabled(OutboundProvider.AcoustID), Is.False);
            var music = switches.Single(row => row.Label == Strings.PrivacyMusicBrainz);
            Assert.That(AutomationProperties.GetName(music.FocusTarget), Does.StartWith("MusicBrainz")
                .And.Contain("Теги и MBID скачанных треков, после импорта"));
            ((Button)music.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(new ExternalServices(settings).IsEnabled(OutboundProvider.MusicBrainz), Is.False);
            Assert.That(services.IsEnabled(OutboundProvider.CoverArtArchive), Is.True);
            Assert.That(AutomationProperties.GetName(music.FocusTarget), Does.Contain("выключен"));
            var lrclib = switches.Single(row => row.Name == "LrclibSwitch");
            Assert.That(AutomationProperties.GetName(lrclib.FocusTarget), Does.StartWith("LRCLIB").And.Contain("для поиска текста"));
            ((Button)lrclib.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(new ExternalServices(settings).IsEnabled(OutboundProvider.Lrclib), Is.False, "the LRCLIB switch is its own");
            Assert.That(services.IsEnabled(OutboundProvider.CoverArtArchive), Is.True);
            Assert.That(lrclib.IsOn, Is.False);
            var automatic = switches.Single(row => row.Label == Strings.PrivacyAutomatic);
            ((Button)automatic.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(runtime.Status.AutomaticUpdates, Is.False);
            Assert.That(switches.Select(row => row.Label), Has.None.Contains("Telegram"));
            var releases = switches.Single(row => row.Name == "NewReleasesSwitch");
            Assert.That(AutomationProperties.GetName(releases.FocusTarget), Does.StartWith("Похожесть и новые релизы").And.Contain("MusicBrainz"));
            ((Button)releases.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(releases.Description, Does.Contain("ListenBrainz").And.Contain("без истории и оценок").And.Contain("подписаны"));
            Assert.That(new ExternalServices(settings).IsOperationEnabled(OutboundOperation.NewReleases), Is.False);
            Assert.That(new ExternalServices(settings).IsOperationEnabled(OutboundOperation.ArtistSimilarity), Is.False, "the switch is for both");
            Assert.That(releases.IsOn, Is.False);
            var candidates = switches.Single(row => row.Name == "DiscoveryCandidatesSwitch");
            Assert.That(AutomationProperties.GetName(candidates.FocusTarget), Does.StartWith("Кандидаты „Открытий“"));
            Assert.That(candidates.Description, Does.Contain("по Wi-Fi").And.Contain("YouTube Music, Bandcamp и SoundCloud").And.Contain("только имена этих исполнителей, названия стилей и запросы фрагментов"));
            ((Button)candidates.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(new ExternalServices(settings).IsOperationEnabled(OutboundOperation.DiscoveryCandidates), Is.False);
            Assert.That(candidates.IsOn, Is.False);
            var subscriptions = switches.Single(row => row.Name == "SubscriptionDownloadsSwitch");
            ((Button)subscriptions.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(new ExternalServices(settings).SubscriptionDownloadsEnabled, Is.False);
            Assert.That(subscriptions.IsOn, Is.False);
        }
        finally
        {
            window.Close();
        }
    }
}
