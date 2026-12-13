using Avalonia.Headless.NUnit;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The switches of MusicBrainz and Cover Art Archive in «Внешние сервисы» under «О приложении» and what switching them on does to the queue.
/// </summary>
public sealed class MetadataSwitchesViewTests
{
    private static ExternalServicesView ViewOver(ExternalServices services)
    {
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        return new ExternalServicesView(new ExternalServicesViewModel(services, runtime));
    }

    [AvaloniaTest]
    public async Task TheStreamOfATrackIsAnOperationWithTheSettingOfTheRecommendations()
    {
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        var store = new Settings.TestSettingsStore();
        var view = new ExternalServicesView(new ExternalServicesViewModel(new ExternalServices(new MemorySettings()), runtime, settings: store));
        var window = DesignTestApp.Show(view);
        try
        {
            var row = view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "NetworkTracksRow");
            Assert.That(Avalonia.Automation.AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Поток трека из сети, выбор, Wi-Fi и мобильные"));

            await store.SetAsync(Core.NetworkTracks.NetworkTrackSettings.Mode, Core.NetworkTracks.NetworkTrackMode.WifiOnly);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(row.Value, Is.EqualTo("Только Wi-Fi"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ASwitchTurnedElsewhere_ShowsOnAnOpenPage_AndATapDoesNotTurnItBack()
    {
        // «Включить» on the lyrics page while «Внешние сервисы» stays open in another tab.
        var services = new ExternalServices(new MemorySettings());
        services.SetEnabled(OutboundProvider.Lrclib, false);
        var view = ViewOver(services);
        var window = DesignTestApp.Show(view);
        try
        {
            var lrclib = view.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "LrclibSwitch");
            Assert.That(lrclib.IsOn, Is.False);

            services.SetEnabled(OutboundProvider.Lrclib, true);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(lrclib.IsOn, Is.True, "the open page shows the switch on");

            ((Button)lrclib.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(services.IsEnabled(OutboundProvider.Lrclib), Is.False, "a tap turns off what the owner sees on");
        }
        finally
        {
            window.Close();
        }

        services.SetEnabled(OutboundProvider.Lrclib, true);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTest]
    public void TheMusicBrainzHint_TellsAboutTheCredits()
    {
        var view = ViewOver(new ExternalServices(new MemorySettings()));
        var window = DesignTestApp.Show(view);
        try
        {
            var musicBrainz = view.GetVisualDescendants().OfType<SettingsRow>().First();
            Assert.That(musicBrainz.Description, Does.Contain("для кредитов"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SwitchingMusicBrainzOff_StopsRequests_AndOnQueuesWhatWasImportedMeanwhile()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var imported = await rig.ImportAsync("Karma Police", "Radiohead", "OK Computer", 1997);
        rig.Network.WithKarmaPolice(rig.DurationOf(imported.Path));
        await rig.Coordinator.StartAsync();
        var view = ViewOver(rig.Services);
        var window = DesignTestApp.Show(view);
        try
        {
            var rows = view.GetVisualDescendants().OfType<SettingsRow>().ToList();
            var musicBrainz = rows[0];
            var coverArt = rows[1];
            Assert.That(musicBrainz.IsOn && coverArt.IsOn, Is.True, "both are on by default");

            ((Button)musicBrainz.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(rig.Services.IsEnabled(OutboundProvider.MusicBrainz), Is.False);
            Assert.That(rig.Services.IsEnabled(OutboundProvider.CoverArtArchive), Is.True, "the switches are separate");

            await rig.RunPortionAsync();
            Assert.That(rig.Network.Requests.Where(r => !r.IsLrclib), Is.Empty, "a switched-off service is not asked");
            Assert.That(rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome = 'disabled'"), Is.EqualTo(1));

            rig.Scheduler.Clear();
            ((Button)musicBrainz.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 300 && rig.Scheduler.Scheduled.Count == 0; i++)
            {
                await Task.Delay(10);
            }

            Assert.That(rig.Services.IsEnabled(OutboundProvider.MusicBrainz), Is.True);
            Assert.That(rig.Scheduler.Scheduled, Is.Not.Empty, "the next portion is scheduled");
            Assert.That(rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome = 'pending'"), Is.EqualTo(1));

            await rig.RunPortionAsync();
            Assert.That(rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome = 'found'"), Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task CoverArtSwitch_IsItsOwn_AndOffMeansNoRequestToTheArchive()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var imported = await rig.ImportAsync("Karma Police", "Radiohead", "OK Computer", 1997);
        rig.Network.WithKarmaPolice(rig.DurationOf(imported.Path));
        var view = ViewOver(rig.Services);
        var window = DesignTestApp.Show(view);
        try
        {
            var coverArt = view.GetVisualDescendants().OfType<SettingsRow>().ElementAt(1);
            Assert.That(AutomationName(coverArt), Does.StartWith("Cover Art Archive"));

            ((Button)coverArt.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await rig.RunPortionAsync();

            Assert.That(rig.Network.CoverArtCalls, Is.Zero);
            Assert.That(rig.Network.MusicBrainzCalls, Is.GreaterThan(0), "MusicBrainz still answers");
            Assert.That(rig.Library.Count("SELECT COUNT(*) FROM enrichment_item WHERE outcome = 'found' AND cover_pending = 1"), Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    private static string AutomationName(Control control) => Avalonia.Automation.AutomationProperties.GetName(((SettingsRow)control).FocusTarget) ?? string.Empty;
}
