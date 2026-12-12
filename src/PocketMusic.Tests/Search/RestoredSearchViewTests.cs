using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using AlbumTile = PocketMusic.DesignSystem.Controls.AlbumCard;

namespace PocketMusic.Tests.Search;

public sealed class RestoredSearchViewTests
{
    private const string Query = "radiohead";
    private static readonly RawResult Artist = Raws.Artist("UCradiohead", "Radiohead");

    [AvaloniaTest]
    public async Task ReopeningLoadsVisibleArtistAndAlbumArtworkAndWaitsForShelfScroll()
    {
        var albums = Albums(10);
        await using var scene = new Scene([Artist, .. albums]);
        scene.Until(() => scene.ArtistPicture?.Source is not null && scene.Tiles.FirstOrDefault()?.Cover.Source is not null);
        var last = scene.Tiles.Last();

        Assert.Multiple(() =>
        {
            Assert.That(scene.View.Field.Box.Text, Is.EqualTo(Query));
            Assert.That(scene.Requested(Artist, 56), Is.True);
            Assert.That(scene.Requested(albums[0], 144), Is.True);
            Assert.That(scene.Requested(albums[^1], 144), Is.False);
            Assert.That(last.Cover.Source, Is.Null);
        });

        var shelf = scene.View.GetVisualDescendants().OfType<ScrollViewer>().Single(control => control.Name == "AlbumShelf");
        shelf.Offset = new Vector(shelf.Extent.Width, 0);
        scene.Until(() => last.Cover.Source is not null);
        Assert.That(scene.Requested(albums[^1], 144), Is.True);
        Assert.That(scene.Source.Calls, Is.Empty);
        Assert.That((await scene.Journal.ReadAsync()).Select(entry => entry.Operation),
            Is.EqualTo(new[] { OutboundOperation.RestoredSearchArtwork }));
    }

    [AvaloniaTest]
    public async Task FindAfterRestorePrefetchesFreshArtworkUnderTheSearchIntent()
    {
        await using var scene = new Scene(Albums(1));
        scene.Until(() => scene.Tiles.SingleOrDefault()?.Cover.Source is not null);
        var fresh = Enumerable.Range(0, 4)
            .Select(index => Raws.Album($"MPREb_fresh{index}", $"Fresh album {index}", "Radiohead")).ToArray();
        scene.Source.Results = _ => fresh;

        await scene.Rig.Model.SubmitAsync();
        scene.Until(() => scene.Tiles.Count() == fresh.Length && scene.Tiles.Last().Cover.Source is not null);

        var shelf = scene.View.GetVisualDescendants().OfType<ScrollViewer>().Single(control => control.Name == "AlbumShelf");
        var lastTileLeft = scene.Tiles.Last().TranslatePoint(default, shelf)!.Value.X;
        var operations = (await scene.Journal.ReadAsync()).Select(entry => entry.Operation).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Source.Calls, Is.EqualTo(new[] { (Query, OutboundOperation.SourceSearch) }));
            Assert.That(scene.Rig.Model.HasRestoredResults, Is.False);
            Assert.That(shelf.Offset.X, Is.Zero);
            Assert.That(lastTileLeft, Is.InRange(shelf.Viewport.Width, shelf.Viewport.Width * 2));
            Assert.That(scene.Requested(fresh[^1], 144), Is.True);
            Assert.That(operations, Is.EquivalentTo(new[] { OutboundOperation.RestoredSearchArtwork, OutboundOperation.SourceSearch }));
        });
    }

    [AvaloniaTest]
    public async Task RetryAfterRestartKeepsTheOpenedCopyLastAndMarked()
    {
        var original = Raws.Album("MPREb_okcomputer", "OK Computer", "Radiohead");
        var first = new FakeSource { Results = _ => [original] };
        var other = new FakeSource
        {
            Id = SourceIds.Bandcamp, DisplayName = SourceIds.Bandcamp, Provider = OutboundProvider.Bandcamp,
            Results = _ => [original with { Source = SourceIds.Bandcamp, Id = "123" }],
        };
        SearchSessionStore? store = null;
        var network = new FakeNetwork();
        var settings = new MemorySettings();
        var initial = SearchRig.Start(golden: false, settings: settings,
            online: library => OnlineRig.Create(library, [first, other], network),
            session: library => store = new(library.Writer, library.Time));
        await using var firstShell = initial.Harness;
        await initial.Model.SearchFromIntentAsync(SearchIntent.Album("Radiohead", "OK Computer", new(original.Source, original.Id)));
        Assert.That((await store!.LoadAsync())!.Results!.OpenedFrom?.Id, Is.EqualTo(original.Id));

        var reopened = SearchRig.Start(golden: false, settings: settings,
            online: library => OnlineRig.Create(library, [first, other], network), session: _ => store);
        await using var reopenedShell = reopened.Harness;
        ShellHarness.PumpUntil(() => reopened.Model.Online is { HasCards: true });
        Assert.That(reopened.Model.Chip, Is.EqualTo(SearchChip.Albums));
        Assert.That(first.Calls, Has.Count.EqualTo(1));

        await reopened.Model.RetryAsync();
        ShellHarness.PumpUntil(() => reopened.View.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsEffectivelyVisible && text.Text?.Contains("отсюда открыто", StringComparison.Ordinal) == true));
        Assert.That(first.Calls, Has.Count.EqualTo(2));
        Assert.That(reopened.Model.Online!.Albums.Single().AllSources.Select(copy => (copy.Source, copy.CopyOrigin)), Is.EqualTo(new[]
        {
            (SourceIds.Bandcamp, (SearchCopyReason?)null),
            (original.Source, (SearchCopyReason?)SearchCopyReason.Opened),
        }));
        Assert.That(reopened.View.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
            Has.Some.EndsWith("YouTube Music · отсюда открыто"));
    }

    [AvaloniaTest]
    public async Task RestoredScrollLoadsAlbumRowsInViewAndTabReturnKeepsTheResults()
    {
        var albums = Albums(40);
        const double savedOffset = 1400;
        await using var scene = new Scene(albums, SearchChip.Albums, savedOffset);
        scene.Until(() => scene.View.Scroller.Offset.Y == savedOffset &&
            scene.View.GetVisualDescendants().OfType<Artwork>().Any(artwork => artwork.Source is not null));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Rig.Model.Chip, Is.EqualTo(SearchChip.Albums));
            Assert.That(scene.Requested(albums[0], 48), Is.False);
            Assert.That(scene.Requested(albums[^1], 48), Is.False);
        });

        scene.View.Scroller.Offset = new Vector(0, scene.View.Scroller.Extent.Height);
        scene.Until(() => scene.Requested(albums[^1], 48));
        var offset = scene.View.Scroller.Offset.Y;
        var results = scene.Rig.Model.Online;
        var lastCover = scene.View.GetVisualDescendants().OfType<Artwork>().Last();
        scene.Until(() => lastCover.Source is not null);

        var shell = scene.Rig.Harness;
        shell.Shell.SelectTab(TabId.Home);
        shell.View.FinishTransitions();
        shell.Pump();
        shell.Shell.SelectTab(TabId.Search);
        shell.View.FinishTransitions();
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(scene.View.Field.Box.Text, Is.EqualTo(Query));
            Assert.That(scene.View.Scroller.Offset.Y, Is.EqualTo(offset));
            Assert.That(scene.Rig.Model.Online, Is.SameAs(results));
            Assert.That(scene.Requests.Count(url => url == YouTubeArtwork.Sized(albums[^1].ThumbnailUrl!, 48)), Is.EqualTo(1));
            Assert.That(scene.Source.Calls, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task OfflineRestoreShowsCachedArtworkAndPlaceholdersWithoutAnError()
    {
        var album = Albums(1).Single();
        await using var scene = new Scene([Artist, album], connected: false, cached: Artist);
        scene.Until(() => scene.ArtistPicture?.Source is not null && scene.Tiles.Any());
        var cover = scene.Tiles.Single().Cover;

        Assert.Multiple(() =>
        {
            Assert.That(scene.View.Field.Box.Text, Is.EqualTo(Query));
            Assert.That(scene.Rig.Model.OnlineState, Is.EqualTo(OnlineScreenState.Results));
            Assert.That(cover.Source, Is.Null);
            Assert.That(cover.ShownFallback, Is.Not.Null);
            Assert.That(scene.Requests, Is.Empty);
            Assert.That(scene.Source.Calls, Is.Empty);
            Assert.That(scene.Rig.Host.Messages, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task AnOfflineRestoreLoadsVisibleShelfArtWhenTheNetworkReturns()
    {
        var albums = Albums(10);
        await using var scene = new Scene(albums, connected: false);
        scene.Until(() => scene.Tiles.Count() == albums.Length);
        var tile = scene.Tiles.First();
        Assert.That(tile.Cover.ShownFallback, Is.Not.Null);
        Assert.That(scene.Requests, Is.Empty);

        scene.Network.IsConnected = true;
        await Task.Run(scene.Network.Raise);
        scene.Until(() => tile.Cover.Source is not null);

        Assert.Multiple(() =>
        {
            Assert.That(scene.Tiles.First(), Is.SameAs(tile));
            Assert.That(scene.Requested(albums[0], 144), Is.True);
            Assert.That(scene.Requested(albums[^1], 144), Is.False);
            Assert.That(scene.Source.Calls, Is.Empty);
            Assert.That(scene.Rig.Host.Messages, Is.Empty);
        });
    }

    private static RawResult[] Albums(int count) => Enumerable.Range(0, count)
        .Select(index => Raws.Album($"MPREb_{index}", $"Album {index:D2}", "Radiohead")).ToArray();

    private sealed class Scene : IAsyncDisposable
    {
        private readonly FakeWeb _web;

        public Scene(IReadOnlyList<RawResult> results, SearchChip chip = SearchChip.All, double offset = 0,
            bool connected = true, RawResult? cached = null)
        {
            var settings = new MemorySettings();
            settings.Set(SearchViewModel.ModeKey, nameof(SearchMode.FindAndDownload));
            Network = new FakeNetwork { IsConnected = connected };
            var png = FakeArtwork.Png;
            _web = new FakeWeb(TimeProvider.System).Route(_ => true, request =>
            {
                Requests.Enqueue(request.RequestUri!.AbsoluteUri);
                var content = new ByteArrayContent(png);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
            OutboundJournal? journal = null;
            Rig = SearchRig.Start(golden: false, settings: settings, online: library =>
            {
                journal = new OutboundJournal(library.Writer, library.Time);
                var boundary = new OutboundBoundary(journal, new ExternalServices(settings), () => true, NullLogger<OutboundBoundary>.Instance);
                var artwork = new YouTubeArtwork(new OutboundHttpClientFactory(boundary), NullLogger<YouTubeArtwork>.Instance, _ => _web);
                if (cached is not null)
                {
                    Task.Run(() => artwork.LoadAsync(OutboundIntent.RestoreSearchArtwork, cached.ThumbnailUrl!, 56, CancellationToken.None))
                        .GetAwaiter().GetResult();
                    Requests.Clear();
                }

                return OnlineRig.Create(library, Source, Network, artwork: artwork);
            }, session: library =>
            {
                var builder = new OnlineResultsBuilder(1, Query);
                foreach (var result in results)
                    builder.Add(result);
                var store = new SearchSessionStore(library.Writer, library.Time);
                Task.Run(() => store.SaveAsync(new SearchSession(Query, chip.ToString(), offset, builder.Publish()))).GetAwaiter().GetResult();
                return store;
            });
            Journal = journal!;
        }

        public SearchRig Rig { get; }
        public SearchView View => Rig.View;
        public FakeSource Source { get; } = new();
        public FakeNetwork Network { get; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public OutboundJournal Journal { get; }
        public Artwork? ArtistPicture => View.GetVisualDescendants().OfType<Artwork>()
            .SingleOrDefault(artwork => artwork.CornerRadius == new CornerRadius(28));
        public IEnumerable<AlbumTile> Tiles => View.GetVisualDescendants().OfType<AlbumTile>();

        public bool Requested(RawResult result, int size) => Requests.Contains(YouTubeArtwork.Sized(result.ThumbnailUrl!, size));

        public void Until(Func<bool> condition)
        {
            ShellHarness.PumpUntil(condition);
            Rig.Harness.Pump();
            Assert.That(condition(), Is.True);
        }

        public async ValueTask DisposeAsync()
        {
            await Rig.Harness.DisposeAsync();
            _web.Dispose();
        }
    }
}
