using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library.Data;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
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

    [AvaloniaTest]
    public async Task ThePageOfAnArtistMovesExactlyAsFarAsTheFinger()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        catalog.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var source = new FakeSource
        {
            Results = _ => [.. Enumerable.Range(1, 60).Select(i => ArtistSongRulesTests.Song($"other{i:D6}", $"Other {(char)('A' + i % 26)}{i}", "UCv", 100 + 25 * (i % 12), name))],
        };
        using var provider = catalog.Services().AddSingleton(actions).AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Shell).AddSingleton(h.Snackbars)
            .AddSingleton(catalog.SongSearch(source)).BuildServiceProvider();
        LibraryPages.Register(h.Navigator.Pages, provider);
        Assert.That(h.Navigator.Open(new ArtistRef(id)), Is.True);
        var list = Find<ListBox>(Screen(h), _ => true)!;
        ArtistSongsSection? Section() => list.Items.OfType<ListSlot>().Select(slot => slot.Content).OfType<ArtistSongsSection>().FirstOrDefault();
        ShellHarness.PumpUntil(() => { h.Pump(); return Section()?.Children.Any(c => c.Name is "ArtistSongsRows") == true; });
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        h.Pump();

        var jumps = new List<string>();
        foreach (var step in Enumerable.Repeat(170.0, 24).Concat(Enumerable.Repeat(-170.0, 40)).Concat(Enumerable.Repeat(310.0, 14)).Concat(Enumerable.Repeat(-310.0, 24)))
        {
            var before = Texts();
            var offset = scroll.Offset.Y;
            var wanted = Math.Clamp(offset + step, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            scroll.Offset = scroll.Offset.WithY(wanted);
            h.Pump();
            h.Pump();
            var after = Texts();
            foreach (var (text, y) in before)
            {
                if (after.TryGetValue(text, out var now) && Math.Abs(y - now - (wanted - offset)) > 1)
                {
                    jumps.Add($"{offset:0}{step:+0;-0}: «{text.Text}» moved by {y - now:0}");
                    break;
                }
            }
        }

        Assert.That(jumps, Is.Empty);
        scroll.Offset = default;
        h.Pump();
        Assert.That(list.ContainerFromIndex(0)!.TranslatePoint(default, scroll)!.Value.Y, Is.EqualTo(0).Within(1), "nothing empty above the page");

        Dictionary<(TextBlock Block, string? Text), double> Texts() => list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Select(t => (Text: t, Y: t.TranslatePoint(default, scroll)?.Y)).Where(t => t.Y is > 0 and < 800).ToDictionary(t => (t.Text, t.Text.Text), t => t.Y.GetValueOrDefault());
    }

    [AvaloniaTest]
    public async Task ADownloadedTrackLeavesTheCardsOfTheOtherAlbumsInPlace([Values] bool grid)
    {
        await using var h = Start(height: 1400);
        var screen = Screen(h);
        ShellHarness.PumpUntil(() => { h.Pump(); return screen.LoadsFinished > 0; });
        var loads = screen.LoadsFinished;
        if (grid) h.Click(Button(screen, "Альбомы"));
        List<AlbumCard> Cards() => screen.GetVisualDescendants().OfType<AlbumCard>().ToList();
        ShellHarness.PumpUntil(() => { h.Pump(); return (!grid || screen.LoadsFinished > loads) && Cards().Count > 2; });
        var cards = Cards();
        var left = new List<AlbumCard>();
        foreach (var card in cards) card.DetachedFromVisualTree += (_, _) => left.Add(card);
        Control? liked = grid ? null : screen.GetVisualDescendants().OfType<ItemRow>().FirstOrDefault();

        await Change("UPDATE track SET added_at=added_at+1000 WHERE release_id=(SELECT release_id FROM track ORDER BY added_at DESC, id DESC LIMIT 1)");
        Assert.That(left, Is.Empty);
        Assert.That(Cards(), Is.EquivalentTo(cards));
        if (liked is not null) Assert.That(liked.IsAttachedToVisualTree(), Is.True);

        await Change("UPDATE release SET title='Новое имя' WHERE id=(SELECT min(id) FROM release)");
        ShellHarness.PumpUntil(() => { h.Pump(); return Find<TextBlock>(screen, t => t.Text == "Новое имя") is not null; });
        Assert.That(Find<TextBlock>(screen, t => t.Text == "Новое имя"), Is.Not.Null);
        Assert.That(Cards().Intersect(cards).Count(), Is.GreaterThanOrEqualTo(cards.Count - 2), "only the row of that album is made anew");

        async Task Change(string sql)
        {
            await h.Library.Writer.ExecuteAsync(c => c.Execute(sql));
            var done = screen.LoadsFinished;
            screen.RefreshCatalogue();
            ShellHarness.PumpUntil(() => { h.Pump(); return screen.LoadsFinished > done; });
            h.Pump();
        }
    }
}
