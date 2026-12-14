using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

public sealed class SearchScreenFindingsTests
{
    private const string Artist = "Radiohead";
    private const string Album = "Pablo Honey";
    private const string GroupId = "02d67752-8996-37de-acd7-5f07c092a75f";
    private const string SecondGroupId = "e6064ef6-48bf-43fc-9d6c-2059617abdb6";

    [Test]
    public void OnlineNoticesUseTheNetworkPagesAccessibleRetryControl()
    {
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic", "Search", "SearchView.Online.cs"));
        Assert.That(source, Does.Contain("NetworkPageParts.Notice(").And.Not.Contain("new EmptyState("));
    }

    [Test]
    public void SearchDownloadsOnlyTrackCopiesAndLeavesCollectionsToTheirAlbumPage()
    {
        var downloads = typeof(NetworkSearchActions).GetMethods().Where(method => method.Name.StartsWith("Download", StringComparison.Ordinal));
        Assert.That(downloads.Select(method => method.GetParameters().FirstOrDefault()?.ParameterType),
            Is.EqualTo(new[] { typeof(NormalizedCopy) }));
    }

    [AvaloniaTest]
    public async Task CachedThumbnailsArePreparedForDecodingOffTheUiThread()
    {
        var onUiThread = true;
        using var bitmap = await NetworkThumbnail.DecodeAsync(Task.FromResult<byte[]?>(FakeArtwork.Png), 48, default, bytes =>
        {
            onUiThread = Dispatcher.UIThread.CheckAccess();
            return bytes;
        });
        Assert.That(onUiThread, Is.False);
        Assert.That(bitmap?.PixelSize.Width, Is.EqualTo(48));
    }

    [AvaloniaTest]
    public async Task SoulseekTrackUsesTheSameCollectionCoverAsPlaybackEvenWithACopyThumbnail()
    {
        var soulseek = Soulseek();
        var youtube = YouTubeCopy();
        var artwork = new FakeArtwork();
        var rig = Start([soulseek, youtube], artwork);
        await using var harness = rig.Harness;
        var library = harness.Library;
        AudioFiles.Tagged(library.Lib(Artist, Album, "02 Creep.mp3"), title: "Creep", artist: Artist, album: Album, trackNo: 2,
            picture: File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg")));
        await library.ScanAsync();
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new LocalFileSystem());
        var info = new CatalogueTrackInfoSource(catalogue, library.Thumbnails, library.Log.For<CatalogueTrackInfoSource>());
        rig.Host.TrackArtwork = info;
        var trackId = (await library.Queries.GetAllTracksAsync()).Single().Id;
        var played = (await info.GetTracksAsync([trackId]))[trackId];
        foreach (var source in new[] { soulseek, youtube })
        {
            var raw = source.Results("").Single() with { DurationMs = played.DurationMs };
            source.Results = _ => [raw];
        }

        var search = rig.Model.SubmitAsyncWith("creep");
        ShellHarness.PumpUntil(() => Row(rig)?.Cover.Source is Bitmap);
        youtube.Gate!.SetResult();
        await search;
        ShellHarness.PumpUntil(() => Row(rig) is { Card.Alternatives.Count: 1, Cover.Source: Bitmap });

        var row = Row(rig)!;
        Assert.That(row.Card.Owned, Is.EqualTo(new OwnedMark(OwnedState.Yes, trackId)));
        Assert.That(played.ArtworkHash, Is.Not.Null);
        using var playerCover = await info.LoadCoverAsync(played.ArtworkHash, 48);
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        playerCover!.Save(expected, PngBitmapEncoderOptions.Default);
        ((Bitmap)row.Cover.Source!).Save(actual, PngBitmapEncoderOptions.Default);
        Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
        Assert.That(artwork.Calls, Is.Empty);
    }

    [AvaloniaTest]
    public async Task SoulseekTrackUsesThumbnailFromALateYouTubeMusicCopy()
    {
        var youtube = YouTubeCopy();
        var artwork = new FakeArtwork();
        var rig = Start([Soulseek(), youtube], artwork);
        await using var harness = rig.Harness;

        var search = rig.Model.SubmitAsyncWith("creep");
        ShellHarness.PumpUntil(() => Row(rig)?.Cover.ShownFallback is not null);
        youtube.Gate!.SetResult();
        await search;
        ShellHarness.PumpUntil(() => Row(rig)?.Cover.Source is not null);

        Assert.Multiple(() =>
        {
            Assert.That(Row(rig)!.Card.Owned.State, Is.EqualTo(OwnedState.No));
            Assert.That(Row(rig)!.Card.Primary.Raw.ThumbnailUrl, Is.Null);
            Assert.That(artwork.Calls.Select(call => call.Url), Is.EqualTo(new[] { youtube.Results("").Single().ThumbnailUrl }));
        });
    }

    [AvaloniaTest]
    public async Task SoulseekTracksWithoutCopyArtShareOneCatalogPageAndTheSearchJournalRun()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        AlbumRoutes(catalog);
        var source = Soulseek();
        var firstTrack = source.Results("").Single();
        source.Results = _ =>
        [
            firstTrack,
            firstTrack with { Id = "second-track", FilePath = @"Music\Radiohead\The Bends\02 - The Bends.mp3" },
        ];
        var searchRun = new TaskCompletionSource<Guid>();
        source.BeforeAnswer = (intent, _) =>
        {
            searchRun.TrySetResult(intent.RunId);
            return Task.CompletedTask;
        };
        var rig = Start([source]);
        await using var harness = rig.Harness;
        rig.Host.AlbumCover = catalog.Catalog.FindAlbumCoverAsync;

        await rig.Model.SubmitAsyncWith("creep");
        ShellHarness.RunUntil(() => rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Count(row => row.Cover.Source is Bitmap) == 2);

        Assert.That(catalog.Metadata.Network.Requests.Select(request => request.Uri.AbsolutePath), Is.EquivalentTo(new[]
        {
            "/ws/2/artist", "/ws/2/release-group", "/release-group/" + GroupId + "/front-250", "/release-group/" + SecondGroupId + "/front-250",
        }));
        var journal = await catalog.Metadata.Journal.ReadAsync();
        Assert.That(journal.Select(entry => entry.Provider), Is.EquivalentTo(new[] { OutboundProvider.MusicBrainz, OutboundProvider.CoverArtArchive }));
        Assert.That(journal.Select(entry => entry.Operation), Is.All.EqualTo(OutboundOperation.ArtistCatalog));
        var runIds = catalog.Work.Library.Read(c => c.Query("SELECT DISTINCT run_id FROM outbound_log", r => Guid.Parse(r.GetString(0))));
        Assert.That(runIds, Is.EqualTo(new[] { await searchRun.Task }));
        var calls = catalog.Metadata.Network.Requests.Count;
        Assert.That(await catalog.Catalog.CoverAsync(GroupId, default), Is.Not.Null);
        Assert.That(catalog.Metadata.Network.Requests, Has.Count.EqualTo(calls), "the album pages use the same cached file");
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FilteredSoulseekTrackOnlyUsesCachedAlbumArtwork(bool cached)
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        AlbumRoutes(catalog);
        if (cached)
            Assert.That(await catalog.Catalog.FindAlbumCoverAsync(Artist, Album, OutboundIntent.Search(true, SearchTrigger.Find, "creep"), default), Is.Not.Null);
        var requestsBefore = catalog.Metadata.Network.Requests.Count;
        var soulseek = Soulseek(new TaskCompletionSource());
        var rig = Start([soulseek]);
        await using var harness = rig.Harness;
        var lookup = new TaskCompletionSource<string?>();
        rig.Host.AlbumCover = async (artist, album, intent, token) =>
        {
            var path = await catalog.Catalog.FindAlbumCoverAsync(artist, album, intent, token);
            lookup.TrySetResult(path);
            return path;
        };

        var search = rig.Model.SubmitAsyncWith("creep");
        rig.Model.SetFilter(new ResultFilter(Source: "Soulseek"));
        soulseek.Gate!.SetResult();
        await search;
        ShellHarness.PumpUntil(() => lookup.Task.IsCompletedSuccessfully);
        if (cached)
            ShellHarness.PumpUntil(() => Row(rig)?.Cover.Source is Bitmap);

        Assert.Multiple(() =>
        {
            Assert.That(lookup.Task.Result is not null, Is.EqualTo(cached));
            Assert.That(Row(rig)!.Cover.ShownFallback is null, Is.EqualTo(cached));
            Assert.That(catalog.Metadata.Network.Requests, Has.Count.EqualTo(requestsBefore));
            Assert.That(soulseek.Calls, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ASharedAlbumLinkShowsOnlyCachedCatalogCoversForResultsWithoutAPicture(bool cached)
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        AlbumRoutes(catalog);
        if (cached)
            Assert.That(await catalog.Catalog.FindAlbumCoverAsync(Artist, Album, OutboundIntent.Search(true, SearchTrigger.Find, "creep"), default), Is.Not.Null);
        var requestsBefore = catalog.Metadata.Network.Requests.Count;
        var journalBefore = (await catalog.Metadata.Journal.ReadAsync()).Count;
        var soulseek = Soulseek();
        var youtube = new FakeSource { Results = _ => [Raws.Album("MPREb_a", Album, Artist)] };
        var settings = new MemorySettings();
        settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
        var rig = SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, [soulseek, youtube]), settings: settings,
            resolver: new AlbumLinkResolver());
        await using var harness = rig.Harness;
        harness.Navigator.Pages.Register<NetworkAlbumRef>(album => album, _ => new Border());
        var lookups = new List<OutboundIntent?>();
        var lookup = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Host.AlbumCover = async (artist, album, intent, token) =>
        {
            lookups.Add(intent);
            var path = await catalog.Catalog.FindAlbumCoverAsync(artist, album, intent, token);
            lookup.TrySetResult(path);
            return path;
        };

        const string link = "https://music.apple.com/gb/album/pablo-honey/1";
        await rig.Model.ShareMusicLinkAsync(PocketMusic.Core.Sources.Links.MusicLinks.Parse(link)!, link);
        Assert.That(rig.Host.Opened.OfType<NetworkAlbumRef>().Single().Title, Is.EqualTo(Album), "the link opened its album");
        harness.Shell.HandleBack();
        harness.View.FinishTransitions();
        ShellHarness.PumpUntil(() => lookup.Task.IsCompleted);
        if (cached)
            ShellHarness.PumpUntil(() => Row(rig)?.Cover.Source is Bitmap);

        var journal = await catalog.Metadata.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Row(rig)!.Card.Primary.Raw.ThumbnailUrl, Is.Null, "the result has no picture of its own");
            Assert.That(lookups, Is.Not.Empty.And.All.Null, "the catalog is read from the cache only");
            Assert.That(lookup.Task.Result is not null, Is.EqualTo(cached));
            Assert.That(catalog.Metadata.Network.Requests, Has.Count.EqualTo(requestsBefore), "no artist catalog is read");
            Assert.That(journal, Has.Count.EqualTo(journalBefore));
        });
    }

    private sealed class AlbumLinkResolver : PocketMusic.Core.Sources.Links.IMusicLinkResolver
    {
        public Task<PocketMusic.Core.Sources.Links.LinkResolution> ResolveAsync(PocketMusic.Core.Sources.Links.MusicLink link,
            CancellationToken token) =>
            Task.FromResult(new PocketMusic.Core.Sources.Links.LinkResolution(link, new(link.Service, link.Kind, Artist, Album)));
    }

    [AvaloniaTest]
    public async Task AlbumCoverLookupKeepsThePlaceholderWhenTheArchiveIsDisabled()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        AlbumRoutes(catalog);
        catalog.Metadata.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        var rig = Start([Soulseek()]);
        await using var harness = rig.Harness;
        var lookup = new TaskCompletionSource<string?>();
        rig.Host.AlbumCover = async (artist, album, intent, token) =>
        {
            var path = await catalog.Catalog.FindAlbumCoverAsync(artist, album, intent, token);
            lookup.TrySetResult(path);
            return path;
        };

        await rig.Model.SubmitAsyncWith("creep");
        ShellHarness.PumpUntil(() => lookup.Task.IsCompletedSuccessfully);

        Assert.Multiple(() =>
        {
            Assert.That(lookup.Task.Result, Is.Null);
            Assert.That(Row(rig)!.Cover.ShownFallback, Is.Not.Null);
            Assert.That(catalog.Metadata.Network.Requests, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task SelectingAFilterCancelsAnInProgressAlbumCoverLookup()
    {
        var rig = Start([Soulseek()]);
        await using var harness = rig.Harness;
        var pending = new TaskCompletionSource<CancellationToken>();
        var cacheOnlyRetry = false;
        rig.Host.AlbumCover = async (_, _, intent, token) =>
        {
            if (intent is null)
            {
                cacheOnlyRetry = true;
                return null;
            }

            pending.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        };

        await rig.Model.SubmitAsyncWith("creep");
        ShellHarness.PumpUntil(() => pending.Task.IsCompletedSuccessfully);
        var row = Row(rig);
        rig.Model.SetFilter(new ResultFilter(Source: "Soulseek"));
        ShellHarness.PumpUntil(() => cacheOnlyRetry);

        Assert.That(pending.Task.Result.IsCancellationRequested, Is.True);
        Assert.That(Row(rig), Is.SameAs(row));
        Assert.That(row!.Cover.ShownFallback, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ScrollingAwayCancelsAlbumArtworkAndTheReturnAsksAgain()
    {
        var source = Soulseek();
        var track = source.Results("").Single();
        source.Results = _ => Enumerable.Range(0, 35).Select(number => track with
        {
            Id = $"peer-{number}",
            FilePath = $@"Music\Radiohead\Album {number:D2}\01 - Track {number:D2}.mp3",
            DurationMs = 120_000 + 5_000 * number,
        }).ToList();
        var rig = Start([source]);
        await using var harness = rig.Harness;
        var attempts = new List<CancellationToken>();
        rig.Host.AlbumCover = async (_, album, _, token) =>
        {
            if (album != "Album 00")
                return null;
            attempts.Add(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        };

        await rig.Model.SubmitAsyncWith("creep");
        Assert.That(rig.Model.Online!.Tracks, Has.Count.EqualTo(35));
        await rig.Model.SelectChipAsync(SearchChip.Tracks);
        var scroll = rig.View.Scroller;
        ShellHarness.RunUntil(() => attempts.Count > 0 && scroll.Viewport.Height > 0 && scroll.Extent.Height > 3 * scroll.Viewport.Height);
        var row = rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Single(r => r.Card.Primary.Raw.Id == "peer-0");
        var initial = attempts[^1];
        scroll.Offset = new Vector(0, scroll.Extent.Height);
        ShellHarness.RunUntil(() => initial.IsCancellationRequested);
        Assert.That(row.IsAttachedToVisualTree(), Is.False, "a row far away is no control");

        scroll.Offset = default;
        ShellHarness.RunUntil(() => attempts.Count > 1 && !attempts[^1].IsCancellationRequested);
        var again = rig.View.GetVisualDescendants().OfType<NetworkTrackRow>().Single(r => r.Card.Primary.Raw.Id == "peer-0");
        Assert.That(again.Cover.ShownFallback, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task SelectedSourceChipUsesTheAccentLabelForTextAndChevronInBothThemes()
    {
        var rig = Start([Soulseek()]);
        await using var harness = rig.Harness;
        await rig.Model.SubmitAsyncWith("creep");
        rig.Model.SetFilter(new ResultFilter(Source: "Soulseek"));
        ShellHarness.PumpUntil(() => rig.View.GetVisualDescendants().OfType<Chip>().Any(chip => chip is { Name: "FilterSource", Selected: true }));
        var chip = Find<Chip>(rig, "FilterSource");
        var themeService = ((App)Application.Current!).Theme;
        var previous = themeService.Choice;
        try
        {
            foreach (var (appearance, theme) in new[] { (Appearance.Light, ThemeVariant.Light), (Appearance.Dark, ThemeVariant.Dark) })
            {
                await themeService.ApplyAsync(appearance);
                harness.Pump();
                var content = (StackPanel)chip.Content!;
                var label = (TextBlock)content.Children[0];
                var chevron = (PmIcon)content.Children[1];
                var face = chip.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
                var onAccent = (IBrush)chip.FindResource(theme, "Accent.Label")!;

                Assert.Multiple(() =>
                {
                    Assert.That(chip.ActualThemeVariant, Is.EqualTo(theme));
                    Assert.That(label.Text, Is.EqualTo("Источник: Soulseek"));
                    CheckColors();
                });
                var point = chip.TranslatePoint(new Point(chip.Bounds.Width / 2, chip.Bounds.Height / 2), harness.Window)!.Value;
                harness.Window.MouseDown(point, MouseButton.Left);
                try
                {
                    Assert.Multiple(() =>
                    {
                        Assert.That(chip.IsPressed, Is.True);
                        CheckColors();
                    });
                }
                finally
                {
                    harness.Window.MouseUp(new Point(1, 1), MouseButton.Left);
                }

                void CheckColors()
                {
                    Assert.That(label.Foreground, Is.EqualTo(onAccent));
                    Assert.That(chevron.Foreground, Is.EqualTo(onAccent));
                    Assert.That(ColorOf(label.Foreground).Contrast(ColorOf(face.Background)), Is.GreaterThanOrEqualTo(4.5), theme.ToString());
                    Assert.That(ColorOf(chevron.Foreground).Contrast(ColorOf(face.Background)), Is.GreaterThanOrEqualTo(4.5), theme.ToString());
                }
            }
        }
        finally
        {
            await themeService.ApplyAsync(previous);
        }
    }

    [AvaloniaTest]
    public async Task FourSourceStatusesFitInOneLineBetweenTheTypeChipsAndFiltersAt360Dp()
    {
        var rig = Start([
            new FakeSource { Id = "Bandcamp", DisplayName = "Bandcamp", Results = _ => [Raws.Album("bandcamp", "Bandcamp Album", Artist) with { Source = "Bandcamp" }] },
            Soulseek(),
            new FakeSource { Id = "SoundCloud", DisplayName = "SoundCloud", Results = _ => [Raws.Album("soundcloud", "SoundCloud Album", Artist) with { Source = "SoundCloud" }] },
            new FakeSource { Results = _ => Enumerable.Range(0, 60).Select(i => Raws.Album("album" + i, "Album " + i, Artist)).ToList() },
        ]);
        await using var harness = rig.Harness;
        await rig.Model.SubmitAsyncWith("creep");
        ShellHarness.PumpUntil(() => rig.Model.Online is { Searching: false, Sources.Count: 4 });
        harness.Pump();

        var status = Find<WrapPanel>(rig, "OnlineSourceStatus");
        var types = BoundsInView(Find<ChipStrip>(rig, "SearchChips"), rig);
        var filters = BoundsInView(Find<ChipStrip>(rig, "OnlineFilters"), rig);
        var items = status.Children.Select(child => BoundsInView(child, rig)).ToList();
        var statusBounds = BoundsInView(status, rig);
        Assert.Multiple(() =>
        {
            Assert.That(rig.View.Bounds.Width, Is.EqualTo(360));
            Assert.That(status.Children.Select(AutomationProperties.GetName), Is.EquivalentTo(new[]
                { "Bandcamp · 1", "Soulseek · 1", "SoundCloud · 1", "YouTube Music · 60" }));
            Assert.That(items.Select(item => item.Top).Distinct().Count(), Is.EqualTo(1));
            Assert.That(status.GetVisualDescendants().OfType<SourceIcon>().Count(), Is.EqualTo(4));
            foreach (var item in items)
            {
                Assert.That(item.Width, Is.Positive);
                Assert.That(item.Height, Is.Positive);
                Assert.That(statusBounds.Contains(item), Is.True, "source status is fully inside its row");
                Assert.That(item.Top, Is.GreaterThanOrEqualTo(types.Bottom));
                Assert.That(item.Bottom, Is.LessThanOrEqualTo(filters.Top));
            }
        });
    }

    private static SearchRig Start(FakeSource[] sources, FakeArtwork? artwork = null)
    {
        var settings = new MemorySettings();
        settings.Set(SearchViewModel.ModeKey, "FindAndDownload");
        return SearchRig.Start(golden: false, online: library => OnlineRig.Create(library, sources, artwork: artwork), settings: settings);
    }

    private static FakeSource Soulseek(TaskCompletionSource? gate = null) => new()
    {
        Id = "Soulseek", DisplayName = "Soulseek", Gate = gate,
        Results = _ =>
        [
            new(RawKind.Track, "Soulseek", "peer-track", "", [], null, 239_000, Officiality.OfFile(true))
            {
                FilePath = @"Music\Radiohead\Pablo Honey\02 - Creep.mp3", Format = new AudioFormat("mp3", 320), FullTags = true,
            },
        ],
    };

    private static FakeSource YouTubeCopy() => new()
    {
        Gate = new TaskCompletionSource(),
        Results = _ => [Raws.Track("vid00000001", "Creep", Artist, Album, durationMs: 239_000)],
    };

    private static void AlbumRoutes(DiscographyRig catalog)
    {
        catalog.Metadata.Network
            .Json(FakeWeb.Path("/ws/2/artist"),
                """{"artists":[{"id":"a74b1b7f-71a5-4011-9441-d0b5e4122711","name":"Radiohead","score":100}]}""")
            .Json(uri => uri.AbsolutePath == "/ws/2/release-group" && uri.Query.Contains("offset=0&", StringComparison.Ordinal),
                $$"""{"release-group-count":101,"release-groups":[{"id":"{{GroupId}}","title":"Pablo Honey","primary-type":"Album"},{"id":"{{SecondGroupId}}","title":"The Bends","primary-type":"Album"}]}""")
            .Route(uri => uri.AbsolutePath == "/release-group/" + GroupId + "/front-250" ||
                uri.AbsolutePath == "/release-group/" + SecondGroupId + "/front-250", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(CoverFixtures.Image(250)),
            });
    }

    private static NetworkTrackRow? Row(SearchRig rig) => rig.View.GetVisualDescendants().OfType<NetworkTrackRow>()
        .SingleOrDefault(row => row.IsEffectivelyVisible && row.Card.Primary.Raw.Source == "Soulseek");

    private static T Find<T>(SearchRig rig, string name) where T : Control => rig.View.GetVisualDescendants().OfType<T>()
        .Single(control => control.Name == name && control.IsEffectivelyVisible);

    private static Rect BoundsInView(Control control, SearchRig rig) => new(control.TranslatePoint(default, rig.View)!.Value, control.Bounds.Size);

    private static Rgb ColorOf(IBrush? brush)
    {
        var color = ((ISolidColorBrush)brush!).Color;
        return Rgb.FromBytes(color.R, color.G, color.B);
    }
}
