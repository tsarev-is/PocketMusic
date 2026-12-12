using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.InternetRadio;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.InternetRadio;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Analysis.Sound;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.InternetRadio;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// «Радио», «Эквалайзер» and «Анализ звучания» in English and Russian at a font scale of 200 %.
/// </summary>
public sealed class RadioLanguageTests
{
    private static CultureInfo Culture(string language) => language == "ru" ? TestLanguage.Russian : TestLanguage.English;

    private static string Text(string key, string language)
    {
        var text = Strings.ResourceManager.GetString(key, Culture(language))!;
        if (language == "en")
            Assert.That(text, Is.Not.EqualTo(Strings.ResourceManager.GetString(key, TestLanguage.Russian)), key);
        return text;
    }

    private static List<string?> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    private static void Settle(Window window)
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task RadioShowsItsSegmentsEmptyStateAndCountryInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var library = await TempLibrary.CreateAsync();
        var settings = new MemorySettings();
        var services = new ExternalServices(settings, library.Writer);
        await services.InternetRadio.Ready;
        await services.InternetRadio.SetAsync(true);
        var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), services, () => true, library.Log.For<OutboundBoundary>());
        using var transport = new RadioBrowserClientTests.CatalogTransport();
        using var http = new OutboundHttpClientFactory(boundary).CreateClient(transport);
        var catalog = new RadioBrowserClient(http, services, library.Time, library.Log.For<RadioBrowserClient>(),
            _ => Task.FromResult<IReadOnlyList<string>>(["de1.api.radio-browser.info"]), new Random(7));
        var stations = new RadioStations(library.Writer, library.Time);
        var actions = new RadioActions(new CoordinatorPlayback(3), new WishlistStore(library.Writer, library.Time));
        using var model = new RadioViewModel(new RadioConsentViewModel(services, settings), stations, catalog, actions, library.Time,
            new RadioLinkCheck(http, services, stations, library.Log.For<RadioLinkCheck>()), new Launcher());
        var view = new RadioView(model);
        var window = DesignTestApp.Show(new SheetHost { Page = view }, font: new DesignControlTests.Font(2));
        try
        {
            ShellHarness.PumpUntil(() => model.Tags.Count > 0 || model.AreFiltersUnavailable);
            Settle(window);
            var texts = Texts(view);
            Assert.That(texts, Does.Contain(Text("Radio.Section", language)));
            Assert.That(texts, Does.Contain(Text("Radio.Favorites", language)).And.Contain(Text("Radio.Recent", language)));
            Assert.That(texts, Does.Contain(Text("Radio.NoFavoritesTitle", language)));

            await model.SelectCountryAsync("RU");
            Settle(window);
            var country = view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "RadioCountry");
            Assert.That((country.Label, country.Value), Is.EqualTo((Text("Radio.Country", language), Text("Radio.CountryRU", language))));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public void EqualizerShowsItsPresetsOutputsAndBandsInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var store = new TestSettingsStore();
        store.SetAsync(EqualizerSettings.Enabled, true).GetAwaiter().GetResult();
        var status = new EqualizerStatus();
        status.ReportOutput(OutputKind.Speaker);
        var view = new EqualizerView(new EqualizerViewModel(store, status, new RecordingAnnouncer()));
        var window = DesignTestApp.Show(new SheetHost { Page = view }, font: new DesignControlTests.Font(2));
        try
        {
            Settle(window);
            var texts = Texts(view);
            Assert.That(texts, Does.Contain(Text("Equalizer.Title", language)));
            Assert.That(texts, Does.Contain(Text("Equalizer.PresetFlat", language)).And.Contain(Text("Equalizer.PresetBassBoost", language)));
            Assert.That(texts, Does.Contain(Text("Equalizer.ProfileSpeaker", language)));
            Assert.That(texts, Does.Contain(string.Format(Culture(language), Text("Equalizer.KHz", language), 1)));
            var raise = view.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName)
                .First(name => name?.StartsWith(Text("Equalizer.Raise", language)[..4], StringComparison.Ordinal) == true);
            Assert.That(raise, Is.EqualTo(string.Format(Culture(language), Text("Equalizer.Raise", language), "31 " + Text("Equalizer.Hertz.One", language))));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task SoundAnalysisShowsTheStateOfTheModelInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var rig = await SoundRig.CreateAsync(installed: false);
        var model = new SoundAnalysisViewModel(rig.Installer, rig.Store, rig, rig.Library.Events, new Navigation(), rig.Library.Time,
            rig.Library.Log.For<SoundAnalysisViewModel>());
        var view = new SoundAnalysisView(model);
        var window = DesignTestApp.Show(view, font: new DesignControlTests.Font(2));
        try
        {
            Settle(window);
            var texts = Texts(view);
            Assert.That(texts, Does.Contain(Text("Sound.Title", language)).And.Contain(Text("Sound.About", language)));
            var row = view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "SoundModelStatus");
            Assert.That((row.Label, row.Value), Is.EqualTo((Text("Sound.Model", language), Text("Sound.NotInstalled", language))));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class Launcher : ISourceLinkLauncher
    {
        public void Open(Uri address)
        {
        }
    }

    private sealed class Navigation : INavigator
    {
        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target) => true;
    }
}
