using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Search;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Results from the network whose picture is missing (or not loaded yet) show the placeholder of their album or artist.
/// </summary>
public sealed class NetworkPlaceholderTests
{
    private sealed class ArtistIdentity(Func<IReadOnlyList<ArtistIdentityChoice>> choices) : IRecordingIdentity
    {
        public Task<string?> MbidOfAsync(NormalizedCopy copy, CancellationToken token) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<ArtistIdentityChoice>> ArtistChoicesAsync(string name, CancellationToken token) => Task.FromResult(choices());
    }

    [AvaloniaTest]
    public void ATrackFromTheNetworkShowsThePictureOfItsAlbumByName()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid000000001", "Airbag", "Radiohead", album: "OK Computer"));
        var row = new NetworkTrackRow(new TrackCard("c1", copy, [], false, new OwnedMark(OwnedState.No)), null, _ => { }, (_, _) => { });
        var window = DesignTestApp.Show(row);
        try
        {
            Assert.That(row.Cover.Source, Is.Null);
            Assert.That(row.Cover.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer")));
            Assert.That(row.Cover.Bounds.Width, Is.EqualTo(48));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheNetworkAlbumPageShowsThePictureOfItsAlbumByName()
    {
        var album = DiscographySection.Picture(null, 220, ArtworkPlaceholders.ForAlbum("Radiohead", "OK Computer"));
        var window = DesignTestApp.Show(album);
        try
        {
            Assert.That(album.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForAlbum("radiohead", "OK  Computer")));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TenArtistsWithoutPhotosShowDifferentPicturesInNetworkSearch()
    {
        var artists = Enumerable.Range(1, 10)
            .Select(i => new RawResult(RawKind.Artist, "YouTubeMusic", $"UCartist{i}", $"Artist {i}", [], null, null, Officiality.ArtistAccount))
            .ToList();
        var source = new FakeSource
        {
            Id = "YouTubeMusic",
            DisplayName = "YouTube Music",
            Results = _ => artists,
        };
        var settings = new MemorySettings();
        settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, source), settings: settings);
        await using var harness = rig.Harness;
        using var model = rig.Model;
        await model.SubmitAsyncWith("artist");
        await model.SelectChipAsync(SearchChip.Artists);
        List<Artwork> Pictures() => rig.View.GetVisualDescendants().OfType<Artwork>().Where(a => a.Width == 56).ToList();
        ShellHarness.PumpUntil(() => Pictures().Count == artists.Count && Pictures().All(a => a.FallbackSource is not null));

        var pictures = Pictures();
        Assert.That(pictures, Has.Count.EqualTo(10));
        Assert.That(pictures.Select(a => a.ShownFallback), Is.EquivalentTo(artists.Select(artist =>
            ArtworkPlaceholders.ForArtist(artist.Title, source: artist.Source, sourceId: artist.Id))));
        Assert.That(pictures.Select(a => a.FallbackSource).Distinct().Count(), Is.GreaterThan(1));
    }

    [AvaloniaTest]
    public async Task AnArtistKeepsTheFirstPictureWhenAnotherSourceAndMbidArrive()
    {
        var first = Raws.Artist("11", "Radiohead") with { Source = "Bandcamp", ThumbnailUrl = null };
        var later = Raws.Artist("UCradiohead", first.Title) with { ThumbnailUrl = null };
        var late = new FakeSource { Results = _ => [later], Gate = new() };
        var early = new FakeSource { Id = first.Source, Results = _ => [first] };
        IReadOnlyList<ArtistIdentityChoice> choices = [];
        var identity = new ArtistIdentity(() => choices);
        var settings = new MemorySettings();
        settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
        var rig = SearchRig.Start(golden: false, settings: settings, online: library =>
            new OnlineSearch([early, late], new(library.Database, new AlbumTotals()), null, library.Time,
                NullLogger<OnlineSearch>.Instance, identity, new(TimeSpan.FromSeconds(5))));
        await using var harness = rig.Harness;
        using var model = rig.Model;
        var search = model.SubmitAsyncWith(first.Title);
        ShellHarness.PumpUntil(() => model.Online is { Artists.Count: 1 });
        var initial = Picture(rig.View).ShownFallback;
        Assert.That(initial, Is.EqualTo(ArtworkPlaceholders.ForArtist(first.Title, source: first.Source, sourceId: first.Id)));

        choices = [new(CatalogTests.Nirvana, "US"), new(CatalogTests.BritishNirvana, "GB")];
        late.Gate.SetResult();
        await search;
        harness.Pump();
        Assert.That(model.Online!.Artists.Single().Others.Single().Id, Is.EqualTo(later.Id));
        Assert.That(Picture(rig.View).ShownFallback, Is.EqualTo(initial));

        var store = new SearchSessionStore(harness.Library.Writer, harness.Library.Time);
        await store.SaveAsync(new(first.Title, nameof(SearchChip.Artists), 0, model.Online));
        Assert.That((await store.LoadAsync())!.Results!.Artists.Single().Placeholder, Is.EqualTo(initial));
    }

    [AvaloniaTest]
    public async Task ADisambiguatedSearchRowKeepsItsMbidPictureInTheDiscographyHeader()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(catalog);
        await using var services = catalog.Services().BuildServiceProvider();
        var raw = Raws.Artist("UCnirvana", "Nirvana") with { ThumbnailUrl = null };
        var source = new FakeSource { Results = _ => [raw] };
        var identity = new ArtistIdentity(() => [new(CatalogTests.Nirvana, "US"), new(CatalogTests.BritishNirvana, "GB")]);
        var settings = new MemorySettings();
        settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
        var rig = SearchRig.Start(golden: false, settings: settings, online: library =>
            new OnlineSearch([source], new(library.Database, new AlbumTotals()), null, library.Time,
                NullLogger<OnlineSearch>.Instance, identity, new(TimeSpan.FromSeconds(5))),
            configureRoots: (h, _) => NetworkPages.Register(h.Navigator.Pages, services));
        await using var harness = rig.Harness;
        using var model = rig.Model;
        await model.SubmitAsyncWith(raw.Title);
        harness.Pump();
        var row = rig.View.GetVisualDescendants().OfType<Button>().Single(button =>
            AutomationProperties.GetName(button)?.Contains("US", StringComparison.Ordinal) == true);
        var fallback = Picture(row).ShownFallback;
        Assert.That(fallback, Is.EqualTo(ArtworkPlaceholders.ForArtist(raw.Title, CatalogTests.Nirvana)));
        harness.Click(row);
        Assert.That(rig.Host.Opened.OfType<NetworkArtistRef>().Single().Mbid, Is.EqualTo(CatalogTests.Nirvana));
        Assert.That(rig.Host.Opened.OfType<NetworkArtistRef>().Single().BrowseId, Is.Null,
            "the shared channel cannot identify either namesake");
        ShellHarness.PumpUntil(() => Header() is not null);
        Assert.That(Header()?.GetVisualDescendants().OfType<Artwork>().Single().ShownFallback, Is.EqualTo(fallback));

        ContentControl? Header() => harness.View.GetVisualDescendants().OfType<ContentControl>()
            .FirstOrDefault(control => control.Name == "NetworkArtistHeader");
    }

    private static Artwork Picture(Control root) => root.GetVisualDescendants().OfType<Artwork>().Single(art => art.Width == 56);
}
