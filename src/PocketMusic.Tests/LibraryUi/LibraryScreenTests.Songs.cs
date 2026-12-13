using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library.Data;
using PocketMusic.DesignSystem;
using PocketMusic.Discography;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    public async Task CollectionArtistPageShowsTheOtherSongsUnderTheDiscographyAndKeepsThemWhileScrolledAway()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        catalog.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var source = new FakeSource
        {
            Results = _ => [.. Enumerable.Range(1, 30).Select(i => ArtistSongRulesTests.Song($"other{i:D6}", $"Other {(char)('A' + i % 26)}{i}", "UCv", 100 + 25 * (i % 12), name))],
        };
        using var provider = catalog.Services().AddSingleton(actions).AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Shell).AddSingleton(h.Snackbars)
            .AddSingleton(catalog.SongSearch(source)).BuildServiceProvider();
        LibraryPages.Register(h.Navigator.Pages, provider);
        Assert.That(h.Navigator.Open(new ArtistRef(id)), Is.True);

        var list = Find<ListBox>(Screen(h), _ => true)!;
        int Position(Type content) => list.Items.OfType<ListSlot>().ToList().FindIndex(slot => slot.Content?.GetType() == content);
        ShellHarness.PumpUntil(() => Position(typeof(ArtistSongsSection)) >= 0);
        Assert.That(Position(typeof(ArtistSongsSection)), Is.EqualTo(Position(typeof(DiscographySection)) + 1));
        ShellHarness.PumpUntil(() => source.Calls.Count > 0);
        Assert.That(source.Calls, Has.Count.EqualTo(1), "the section is below the screen and the search runs for the page");

        ArtistSongsSection Section() => (ArtistSongsSection)list.Items.OfType<ListSlot>().ElementAt(Position(typeof(ArtistSongsSection))).Content!;
        List<NetworkTrackRow> Rows() => Section().GetVisualDescendants().OfType<NetworkTrackRow>().ToList();
        list.ScrollIntoView(Position(typeof(ArtistSongsSection)));
        ShellHarness.PumpUntil(() => { h.Pump(); return Rows().Count > 0; });
        Assert.That(Rows(), Has.Count.InRange(1, ArtistSongsSection.FirstRows));
        list.ScrollIntoView(0);
        h.Pump();
        list.ScrollIntoView(Position(typeof(ArtistSongsSection)));
        ShellHarness.PumpUntil(() => { h.Pump(); return Rows().Count > 0; });
        Assert.That(Rows(), Is.Not.Empty);
        Assert.That(source.Calls, Has.Count.EqualTo(1));
    }
}
