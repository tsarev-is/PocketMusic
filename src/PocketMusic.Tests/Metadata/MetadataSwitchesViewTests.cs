using Avalonia.Headless.NUnit;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The switches of MusicBrainz and Cover Art Archive in «Приватность → Внешние сервисы» and what switching them on does to the queue.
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
            Assert.That(rig.Network.Requests, Is.Empty, "a switched-off service is not asked");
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
