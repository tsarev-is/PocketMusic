using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Discography;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Bandcamp;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;
using static PocketMusic.Tests.Sources.Bandcamp.BandcampFixture;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The discography page of an artist without MusicBrainz over several catalogs, and the list of the candidates of an album.
/// </summary>
public sealed class FederatedDiscographyViewTests
{
    // The channel of the artist on YouTube Music has one release, «Signal Atlas», as the saved answers of the Bandcamp fixture do.
    private static void YouTubeCatalog(DiscographyRig rig)
    {
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_test","title":"Atlas Field"}]}"""]
            : ["""{"entries":[{"id":"OLAK5uyTest","title":"Signal Atlas"}]}"""];
    }

    private static async Task<(ShellHarness Shell, ServiceProvider Services, DiscographySection Section, DiscographyViewModel Model)> OpenAsync(
        DiscographyRig rig, DownloadHarness work)
    {
        var shell = ShellHarness.Create();
        var services = rig.Services().AddSingleton(shell.Shell).AddSingleton<INavigator>(shell.Navigator).AddSingleton(shell.Snackbars)
            .AddSingleton<INetworkStatus>(work.Network).BuildServiceProvider();
        var pages = services.GetRequiredService<DiscographyPages>();
        var model = pages.Artist(new DiscographyArtist("Atlas Field"));
        var page = new Grid();
        var section = new DiscographySection(model, pages, page);
        page.Children.Add(new ScrollViewer { Content = section });
        shell.Window.Content = page;
        await model.LoadAsync();
        shell.Pump();
        return (shell, services, section, model);
    }

    private static IEnumerable<TextBlock> Texts(Control root, string name) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == name && t.IsEffectivelyVisible);

    [AvaloniaTest]
    public async Task ReleaseOfTwoCatalogsIsOneCardThatNamesBoth()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-artists")).Json(Band("11"), Read("band-artist"));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        YouTubeCatalog(rig);

        var (shell, services, section, model) = await OpenAsync(rig, work);
        await using var _ = shell;
        await using var __ = services;
        ShellHarness.PumpUntil(() => Texts(section, "DiscographySources").Any());

        var signal = model.Catalog!.Releases.Single(r => r.Title == "Signal Atlas");
        Assert.That(signal.KnownSources, Is.EqualTo(new[] { "YouTubeMusic", SourceIds.Bandcamp }));
        Assert.That(Texts(section, "DiscographySources").Select(t => t.Text), Does.Contain("YouTube Music, Bandcamp"));
        Assert.That(section.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Каталоги YouTube Music и Bandcamp"), Is.True);
        Assert.That(Texts(section, "DiscographyPartial"), Is.Empty);
    }

    [AvaloniaTest]
    public async Task CatalogThatDidNotAnswerIsNamedAndTheRestIsShown()
    {
        var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Route(FakeWeb.Path(BandcampAddresses.Search), _ => new(HttpStatusCode.InternalServerError));
        await using var rig = new DiscographyRig(work, new BandcampDiscography(fixture.Client()));
        YouTubeCatalog(rig);

        var (shell, services, section, model) = await OpenAsync(rig, work);
        await using var _ = shell;
        await using var __ = services;
        ShellHarness.PumpUntil(() => Texts(section, "DiscographyPartial").Any());

        Assert.That(model.Catalog!.FailedSources, Is.EqualTo(new[] { SourceIds.Bandcamp }));
        Assert.That(Texts(section, "DiscographyPartial").Single().Text, Is.EqualTo("Bandcamp недоступен, показана часть каталога"));
        Assert.That(model.Catalog.Releases.Select(r => r.Title), Does.Contain("Signal Atlas"));
    }

    [AvaloniaTest]
    public async Task CandidatesListEveryFolderAsAWholeRowWithItsPeer()
    {
        await using var shell = ShellHarness.Create();
        var edition = Edition();
        AlbumCopy Folder(string id, int count, PeerState peer) => new(id, "OK Computer", "Radiohead",
            edition.Tracks.Take(count).Select((t, i) => new AlbumCopyTrack(i + 1, id + i, $"{t.Number:00} - {t.Title}", t.DurationMs)
                { Format = new AudioFormat("mp3", 320), Size = 9_000_000 }).ToList(),
            Officiality.TaggedFile, null, "Soulseek", CopyAvailability.Of(peer), false) { Peer = new Core.Sources.Soulseek.SoulseekPeer("peer", peer.FreeSlot, peer.QueueLength, (int)(peer.SpeedKBps * 1024)), Files = true };
        var candidates = DiscographyMatching.Rank(edition, [Folder("a", 12, new PeerState(true, 0, 900)), Folder("b", 11, new PeerState(false, 4, 300))]);
        var album = new PreparedAlbum(edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), 12), candidates);
        var host = shell.View.GetVisualDescendants().OfType<SheetHost>().First();
        var chosen = -1;

        DiscographyConfirmation.ShowCandidates(host, album, index => chosen = index);
        shell.Pump();

        var rows = shell.View.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "AlbumCandidate" && b.IsEffectivelyVisible).ToList();
        Assert.That(rows, Has.Count.EqualTo(2));
        Assert.That(rows.All(r => r.HorizontalAlignment == Avalonia.Layout.HorizontalAlignment.Stretch), Is.True);
        Assert.That(AutomationProperties.GetName(rows[0]), Does.Contain("Soulseek · MP3 320"));
        Assert.That(AutomationProperties.GetName(rows[0]), Does.Contain("треки 12/12"));
        Assert.That(AutomationProperties.GetName(rows[1]), Does.Contain("треки 11/12"));
        Assert.That(AutomationProperties.GetName(rows[1]), Does.Contain("очередь 4"));
        var peers = shell.View.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "AlbumCandidatePeer" && t.IsEffectivelyVisible).ToList();
        Assert.That(peers[0].Text, Does.StartWith(OnlineSearchTexts.FreeSlot + " · "));
        Assert.That(peers.All(p => !p.Text!.Contains('—')), Is.True);

        shell.Click(rows[1]);
        Assert.That(chosen, Is.EqualTo(1));
    }
}
