using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using System.Net;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Discography;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Sources.Bandcamp.BandcampFixture;

namespace PocketMusic.Tests.Sources.Bandcamp;

public sealed class BandcampViewTests
{
    [AvaloniaTest]
    public async Task SwitchOffHidesBandcampAndTurningItBackOnRestoresTheNextSearch()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-empty"));
        var client = fixture.Client();
        var search = fixture.Search(client);
        using var settings = new SettingsViewFixture(downloads: work.Coordinator, bandcamp: client, network: work.Network);
        var page = new SettingsView(settings.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            var source = page.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "BandcampSource");
            var wifi = page.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "BandcampWifiOnly");
            Assert.That(source.Description, Is.EqualTo("Операций пока не было"));
            source.FocusTarget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => !source.IsOn);
            Assert.Multiple(() =>
            {
                Assert.That(source.Description, Is.Null);
                Assert.That(wifi.FocusTarget.IsEffectivelyEnabled, Is.False);
                Assert.That(AutomationProperties.GetName(source.FocusTarget), Does.Not.Contain("выключен, выключен"));
            });
            var disabled = (await Collect(search.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None)))[^1];
            var journal = await fixture.Journal.ReadAsync();
            Assert.Multiple(() =>
            {
                Assert.That(disabled.Sources, Is.Empty);
                Assert.That(search.CanPreview("Bandcamp"), Is.False);
                Assert.That(fixture.Web.Requests, Is.Empty);
                Assert.That(journal, Is.Empty);
            });
            source.FocusTarget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => source.IsOn);
            wifi.FocusTarget.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => wifi.IsOn);
            var enabled = (await Collect(search.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None)))[^1];
            ShellHarness.PumpUntil(() => source.Description == "Работает");
            work.Network.IsConnected = false;
            work.Network.Raise();
            ShellHarness.PumpUntil(() => source.Description == "Нет сети");
            work.Network.IsConnected = true;
            work.Network.Raise();
            ShellHarness.PumpUntil(() => source.Description == "Работает");
            Assert.Multiple(() =>
            {
                Assert.That(enabled.Sources.Single().Found, Is.Zero);
                Assert.That(work.Coordinator.BandcampWifiOnly, Is.True);
                Assert.That(fixture.Web.Requests, Has.Count.EqualTo(1));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task FreeAndPaidReleasesUseTheSharedAlbumPageAndBrowserAction()
    {
        // DiscographyRig owns and disposes the download harness.
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release("104"), Read("release-name-your-price"))
            .Json(Release("103"), Read("release-purchase-only"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        await using var shell = ShellHarness.Create();
        var browser = new Browser();
        await using var services = rig.Services().AddSingleton(shell.Shell).AddSingleton<INavigator>(shell.Navigator)
            .AddSingleton<ISourceLinkLauncher>(browser).BuildServiceProvider();
        NetworkPages.Register(shell.Navigator.Pages, services);
        shell.Navigator.Open(new NetworkAlbumRef("104", "Open Circuit", "Amber Circuit", "Bandcamp", "13"));
        ShellHarness.PumpUntil(() => HasText(shell, OnlineSearchTexts.BandcampFree));
        var hint = shell.View.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == OnlineSearchTexts.BandcampFree);
        hint.Measure(new Size(230, double.PositiveInfinity));
        Assert.Multiple(() =>
        {
            Assert.That(hint.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(hint.TextTrimming, Is.EqualTo(TextTrimming.None));
            Assert.That(hint.TextLayout.TextLines, Has.Count.GreaterThan(1));
        });

        var buttons = shell.View.GetVisualDescendants().OfType<Button>().ToList();
        var open = buttons.Single(b => b.Name == "OpenBandcamp");
        shell.Click(open);
        Assert.Multiple(() =>
        {
            Assert.That(browser.Links.Single().AbsoluteUri, Is.EqualTo("https://artist-13.bandcamp.com/album/release-104"));
            Assert.That(buttons.Any(b => b.Name == "DownloadAlbum"), Is.True);
            Assert.That(HasText(shell, "Bandcamp · MP3 128 · 2/2"), Is.True);
        });

        shell.Navigator.Open(new NetworkAlbumRef("103", "Lunar Recordings", "Lunar Dial", "Bandcamp", "12"));
        ShellHarness.PumpUntil(() => HasText(shell, "Bandcamp · MP3 128 · 1/9"));
        var paidAlbum = shell.View.GetVisualDescendants().OfType<StackPanel>()
            .Where(s => s.Name == "EditionTracks")
            .Single(s => s.Children.OfType<TextBlock>().Any(t => t.Text == "Bandcamp · MP3 128 · 1/9"));
        var closedRow = paidAlbum.GetVisualDescendants().OfType<TrackRow>().First(r => r.Model.Badges?.Count == 0);
        var closedTitle = closedRow.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == closedRow.Model.Title);
        Assert.Multiple(() =>
        {
            Assert.That(closedTitle.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(closedTitle.TextTrimming, Is.EqualTo(TextTrimming.None));
            Assert.That(paidAlbum.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == OnlineSearchTexts.BandcampFree), Is.False);
            Assert.That(paidAlbum.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == OnlineSearchTexts.BandcampPurchase), Is.True);
        });
        shell.Window.Close();
    }

    [AvaloniaTest]
    public async Task BandcampCatalogTimeoutUsesTheSourceMessageAndCanRetry()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Route(Band("11"), _ => new(HttpStatusCode.RequestTimeout));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        await using var shell = ShellHarness.Create();
        await using var services = rig.Services().AddSingleton(shell.Shell).AddSingleton<INavigator>(shell.Navigator)
            .AddSingleton<INetworkStatus>(work.Network).BuildServiceProvider();
        NetworkPages.Register(shell.Navigator.Pages, services);
        shell.Navigator.Open(new NetworkArtistRef("11", "Atlas Field", Source: "Bandcamp"));
        ShellHarness.PumpUntil(() => HasText(shell, OnlineSearchTexts.BandcampUnreachable));
        Assert.That(HasText(shell, "Нет сети"), Is.False);
        var retry = shell.View.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, DiscographyText.Retry));
        shell.Click(retry);
        ShellHarness.PumpUntil(() => fixture.Web.Requests.Count >= 2 && HasText(shell, OnlineSearchTexts.BandcampUnreachable));

        work.Network.IsConnected = false;
        shell.Click(shell.View.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, DiscographyText.Retry)));
        ShellHarness.PumpUntil(() => HasText(shell, "Нет сети"));
        Assert.That(fixture.Web.Requests, Has.Count.EqualTo(2));
        shell.Window.Close();
    }

    [AvaloniaTest]
    public async Task MissingBandcampArtistPageShowsTheBackAction()
    {
        // DiscographyRig owns and disposes the download harness.
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Band("999"), Read("not-found"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        await using var shell = ShellHarness.Create();
        await using var services = rig.Services().AddSingleton(shell.Shell).AddSingleton<INavigator>(shell.Navigator).BuildServiceProvider();
        NetworkPages.Register(shell.Navigator.Pages, services);
        shell.Navigator.Open(new NetworkArtistRef("999", "No page", Source: "Bandcamp"));
        ShellHarness.PumpUntil(() => HasText(shell, OnlineSearchTexts.BandcampPageMissing));
        Assert.Multiple(() =>
        {
            Assert.That(HasText(shell, OnlineSearchTexts.BandcampPageMoved), Is.True);
            Assert.That(shell.View.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, OnlineSearchTexts.BackToSearch)), Is.True);
        });
        shell.Window.Close();
    }

    [AvaloniaTest]
    public void TrackOriginGivesTheBandcampHostAFullWidthLine()
    {
        const string host = "boardsofcanada.bandcamp.com";
        var info = new PocketMusic.Player.TrackInfo([], [], [])
        {
            Origin = $"Bandcamp · {host} · 10 декабря · поток · MP3 128",
            OriginHost = host,
        };
        var sheet = PocketMusic.Player.PlayerSheets.About(info);
        var origin = ((StackPanel)sheet.Body.Content!).Children.OfType<Grid>()
            .SelectMany(grid => grid.Children.OfType<TextBlock>()).Single(text => text.Name == "BandcampTrackOrigin");
        Assert.Multiple(() =>
        {
            Assert.That(origin.Text!.Split('\n')[1], Is.EqualTo(host));
            Assert.That(Grid.GetColumnSpan(origin), Is.EqualTo(2));
            Assert.That(origin.TextTrimming, Is.EqualTo(TextTrimming.None));
        });
    }

    private static bool HasText(ShellHarness shell, string text) => shell.View.GetVisualDescendants().OfType<TextBlock>()
        .Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text, StringComparison.Ordinal) == true);

    private sealed class Browser : ISourceLinkLauncher
    {
        internal List<Uri> Links { get; } = [];
        public void Open(Uri address) => Links.Add(address);
    }
}
