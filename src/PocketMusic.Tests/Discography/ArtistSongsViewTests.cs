using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Discography.ArtistSongRulesTests;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// «Ещё треки» on the page of an artist: when it looks by itself, what it shows, and that leaving the page stops it.
/// </summary>
public sealed class ArtistSongsViewTests
{
    private const string Name = ArtistSongSearchTests.Name;

    private sealed class Screen : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceProvider? _original = App.Services;

        internal Screen(DiscographyRig rig, FakeSource source)
        {
            Shell = ShellHarness.Create();
            Artwork = new FakeArtwork();
            _provider = rig.Services().AddSingleton(Shell.Shell).AddSingleton(Shell.Snackbars).AddSingleton<INavigator>(Shell.Navigator)
                .AddSingleton<Core.Playback.IPlaybackService>(Shell.Playback).AddSingleton<INetworkStatus>(rig.Work.Network)
                .AddSingleton<IArtworkSource>(Artwork).AddSingleton(rig.SongSearch(source))
                .AddSingleton(sp => new NetworkSearchActions(rig.Work.Coordinator, new PreviewController(Shell.Playback, Shell.Playback, new Silent(), NullLogger<PreviewController>.Instance),
                    rig.Wishlist, OnlineRig.Create(rig.Work.Library, source), Shell.Snackbars, sp))
                .BuildServiceProvider();
            App.Services = _provider;
            _provider.GetRequiredService<DiscographyPages>().Register(Shell.Navigator.Pages);
        }

        internal ShellHarness Shell { get; }

        internal FakeArtwork Artwork { get; }

        internal ArtistSongsSection Section => Shell.View.GetVisualDescendants().OfType<ArtistSongsSection>().Last();

        internal IReadOnlyList<NetworkTrackRow> Rows => Section.GetVisualDescendants().OfType<NetworkTrackRow>().ToList();

        internal string? Status => Find<TextBlock>("ArtistSongsStatus")?.Text;

        internal T? Find<T>(string name) where T : Control => Section.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

        internal void Open(string name = Name)
        {
            Shell.Navigator.Open(new NetworkArtistRef(string.Empty, name));
            Shell.View.FinishTransitions();
            Shell.Pump();
        }

        internal void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(() =>
            {
                Shell.Pump();
                return condition();
            });
            Assert.That(condition(), Is.True);
        }

        internal void ShowSection()
        {
            var scroll = Section.FindAncestorOfType<ScrollViewer>()!;
            scroll.Offset = new Vector(0, Section.TranslatePoint(default, (Visual)scroll.Content!)!.Value.Y);
            Shell.Pump();
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _original;
            await Shell.DisposeAsync();
            await _provider.DisposeAsync();
        }

        private sealed class Silent : IPreviewStreamResolver
        {
            public Task<Core.Playback.PreviewItem> ResolveAsync(Core.Search.Online.NormalizedCopy copy, CancellationToken token) => throw new NotSupportedException();
        }
    }

    // MusicBrainz and the channels know no such artist.
    private static void NoCatalog(DiscographyRig rig) => rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");

    private static FakeSource Songs(int count) => new()
    {
        Results = _ => Enumerable.Range(1, count).Select(i => Song($"song{i:D7}", $"Song {(char)('A' + i % 26)}{i:D3} {new string((char)('a' + i % 26), 6)}", "UCv", 150 + 20 * (i % 9), Name)).ToList(),
    };

    [AvaloniaTest]
    public async Task AnUnknownArtistIsLookedForAtOnceAndOnlyTheRowsOnTheScreenAreMade()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        NoCatalog(rig);
        var source = Songs(90);
        await using var view = new Screen(rig, source);
        view.Open();
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
        var list = view.Find<WindowedRows>("ArtistSongsRows")!;
        Assert.That(list.Rows.Count, Is.EqualTo(ArtistSongsSection.FirstRows));
        view.ShowSection();
        view.Until(() => view.Rows.Count > 0);
        Assert.That(view.Rows, Has.Count.LessThan(ArtistSongsSection.FirstRows));
        Assert.That(view.Artwork.Calls.Select(c => c.Intent?.Operation), Has.All.EqualTo(Core.Metadata.Outbound.OutboundOperation.ArtistCatalog));

        view.Shell.Click("ArtistSongsShowAll");
        Assert.That(list.Rows.Count, Is.GreaterThan(60));
        Assert.That(view.Rows, Has.Count.LessThan(30), "a long list is not made at once");
        Assert.That(view.Find<Button>("ArtistSongsShowAll"), Is.Null);
        Assert.That(source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ARowDownloadsItsSongAndOpensTheMenuOfTheSearch()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        NoCatalog(rig);
        await using var view = new Screen(rig, Songs(2));
        view.Open();
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
        view.ShowSection();
        view.Until(() => view.Rows.Count == 2);

        view.Shell.Click(view.Rows[0].GetVisualDescendants().OfType<Button>().First(b => b.Name == "NetworkTrackOpen"));
        var sheet = view.Shell.View.GetVisualDescendants().OfType<SheetHost>().Select(h => h.Current).OfType<BottomSheet>().Single();
        var labels = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.That(labels, Does.Contain(OnlineSearchTexts.Download).And.Contain(OnlineSearchTexts.Preview).And.Contain(OnlineSearchTexts.AddToWishlist)
            .And.Contain(OnlineSearchTexts.FindElsewhere));
        view.Shell.Shell.HandleBack();
        view.Shell.Pump();

        var row = view.Rows[0];
        view.Shell.Click(row.Button);
        view.Until(() => view.Shell.Snackbars.Current?.Text == OnlineSearchTexts.DownloadStarted);
        Assert.That((await rig.Work.Store.GetOverviewAsync()).Single().SourceId, Is.EqualTo(row.Card.Primary.Raw.Id));
    }

    [AvaloniaTest]
    public async Task ARichCatalogOffersTheSearchByAButton()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), """
            {"release-group-count":3,"release-groups":[{"id":"a","title":"One","primary-type":"Album"},{"id":"b","title":"Two","primary-type":"Album"},
            {"id":"c","title":"Three","primary-type":"Album"}]}
            """);
        await rig.Store.SaveOptionsAsync(new(Name, NetworkId: string.Empty), new(CatalogTests.Nirvana));
        var source = Songs(1);
        await using var view = new Screen(rig, source);
        view.Open();
        view.Until(() => view.Shell.View.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "DiscographyRelease.a"));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        Assert.That(source.Calls, Is.Empty);
        Assert.That(view.Find<Button>("ArtistSongsFind")!.Content, Is.EqualTo("Найти другие треки"));
        view.Shell.Click("ArtistSongsFind");
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
        Assert.That(source.Calls, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ASongOfTheDiscographyIsNotShownTwice()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), """
            {"release-group-count":1,"release-groups":[{"id":"a","title":"Dawn","primary-type":"Single"}]}
            """);
        await rig.Store.SaveOptionsAsync(new(Name, NetworkId: string.Empty), new(CatalogTests.Nirvana));
        var source = new FakeSource { Results = _ => [Song("dawn0000001", "Dawn", "UCv", 200, Name), Song("dusk0000001", "Dusk", "UCv", 230, Name)] };
        await rig.SongSearch(source).FindAsync(new(Name, NetworkId: string.Empty), default);
        await using var view = new Screen(rig, source);
        view.Open();
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows")?.Rows.Count == 1);
        view.ShowSection();
        view.Until(() => view.Rows.Count == 1);
        Assert.That(view.Rows[0].Card.Primary.Title, Is.EqualTo("Dusk"));
    }

    [AvaloniaTest]
    public async Task ANamesakeOfTheDiscographyIsNotShownTwiceEither()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await ArtistSongSearchTests.SeedAsync(rig);
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), """
            {"release-group-count":1,"release-groups":[{"id":"a","title":"Get to Shore","primary-type":"Album"}]}
            """);
        await rig.Store.SaveOptionsAsync(new(Name, NetworkId: string.Empty), new(CatalogTests.Nirvana));
        var source = new FakeSource
        {
            Results = _ => [Song("shore000001", "Like the Rain", "UCnamesake", 200, Name) with { Album = "Get to Shore" }, Song("club0000001", "Summer Club", "UCnamesake", 240, Name)],
        };
        await rig.SongSearch(source).FindAsync(new(Name, NetworkId: string.Empty), default);
        await using var view = new Screen(rig, source);
        view.Open();
        // The song of the collection's artist, the heading of the namesakes and the one song no release holds.
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows")?.Rows.Count == 3);
    }

    [AvaloniaTest]
    public async Task TheStatesOfTheSearchAreSaidWithARetry()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        NoCatalog(rig);
        var source = new FakeSource { Gate = new() };
        await using var view = new Screen(rig, source);
        view.Open();
        view.Until(() => view.Status == "Ищем другие треки…");
        Assert.That(view.Find<Skeleton>("ArtistSongsLoading"), Is.Not.Null);
        source.Gate.SetResult();
        view.Until(() => view.Status == "Других треков не нашлось");

        source.Failure = SourceFailure.Broken;
        view.Shell.Click("ArtistSongsFind");
        view.Until(() => view.Status == "Источники не ответили");
        rig.Work.Network.IsConnected = false;
        view.Shell.Click("ArtistSongsFind");
        view.Until(() => view.Status == "Нет сети");
        rig.Work.Network.IsConnected = true;
        source.IsEnabled = false;
        view.Shell.Click("ArtistSongsFind");
        view.Until(() => view.Status == "Источники музыки выключены в настройках");
        (source.IsEnabled, source.Failure, source.Results) = (true, null, Songs(1).Results);
        view.Shell.Click("ArtistSongsFind");
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
    }

    [AvaloniaTest]
    public async Task LeavingThePageStopsTheSearchAndReturningStartsItAgain()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        NoCatalog(rig);
        var source = Songs(1);
        source.Gate = new();
        await using var view = new Screen(rig, source);
        view.Open();
        view.Until(() => view.Status == "Ищем другие треки…" && source.Calls.Count == 1);
        var answered = 0;
        source.BeforeAnswer = (_, _) =>
        {
            answered++;
            return Task.CompletedTask;
        };
        view.Shell.Navigator.Open(new NetworkArtistRef(string.Empty, "Maple"));
        view.Shell.View.FinishTransitions();
        // The page under the top leaves the tree a moment after the transition.
        ShellHarness.Wait(TimeSpan.FromMilliseconds(600));
        Assert.That(source.Calls.Count(c => c.Query == Name), Is.EqualTo(1));
        source.Gate.SetResult();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.That(answered, Is.EqualTo(1), "only the page on the screen hears the answer");
        view.Shell.Shell.HandleBack();
        view.Shell.View.FinishTransitions();
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
        Assert.That(source.Calls.Count(c => c.Query == Name), Is.EqualTo(2), "the search the owner left goes on when the page is back");
    }

    [AvaloniaTest]
    public async Task ARememberedAnswerIsShownWithoutARequestAndNamesakesStandApart()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        NoCatalog(rig);
        await ArtistSongSearchTests.SeedAsync(rig);
        var source = new FakeSource { Results = _ => [Song("shore000001", "Get to Shore", "UCnamesake", 200, Name)] };
        await rig.SongSearch(source).FindAsync(new(Name, NetworkId: string.Empty), default);
        source.Calls.Clear();
        await using var view = new Screen(rig, source);
        rig.Work.Network.IsConnected = false;
        view.Open();
        view.Until(() => view.Find<WindowedRows>("ArtistSongsRows") is not null);
        view.ShowSection();
        view.Until(() => view.Rows.Count == 2);
        Assert.That(source.Calls, Is.Empty);
        Assert.That(view.Rows.Select(r => r.Card.Primary.Title), Is.EqualTo(new[] { "Engine", "Get to Shore" }));
        var heading = view.Find<TextBlock>("ArtistSongsNamesakes")!;
        Assert.That(heading.Text, Is.EqualTo("Возможно, другой исполнитель с тем же именем"));
        Assert.That(view.Shell.BoundsInWindow(heading).Top, Is.GreaterThanOrEqualTo(view.Shell.BoundsInWindow(view.Rows[0]).Bottom - 1));
        Assert.That(view.Shell.BoundsInWindow(view.Rows[0]).Width, Is.EqualTo(view.Shell.Window.Bounds.Width).Within(1), "the rows have the margins of the search");
    }
}
