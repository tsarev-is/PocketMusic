using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Downloads;
using PocketMusic.Imports;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The mini player in a preview and the segment «Желаемое» of «Загрузки».
/// </summary>
public sealed class PreviewAndWishlistViewTests
{
    private static readonly PreviewItem Stream = new("YouTubeMusic:vid00000001", "https://stream.example/a", new Dictionary<string, string>(), "Creep", "Radiohead", 239_000);

    [AvaloniaTest]
    public async Task MiniPlayer_InAPreviewShowsTheBadgeTheCopyAndDownloadInsteadOfNext()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var badge = shell.Get<TextBlock>("MiniPreview");
        var close = shell.Get<Button>("MiniClosePreview");
        Assert.That(badge.IsEffectivelyVisible, Is.False);
        Assert.That(close.IsEffectivelyVisible, Is.False);
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("MiniNext")), Is.Not.EqualTo(OnlineSearchTexts.Download));

        shell.Playback.Engine.StartPreview(Stream);
        shell.Pump();

        Assert.That(badge.IsEffectivelyVisible, Is.True);
        Assert.That(badge.Text, Is.EqualTo(OnlineSearchTexts.PreviewBadge));
        Assert.That(close.IsEffectivelyVisible, Is.True);
        Assert.That(AutomationProperties.GetName(close), Is.EqualTo(OnlineSearchTexts.ClosePreview));
        Assert.That(shell.Get<TextBlock>("MiniTitle").Text, Is.EqualTo("Creep"));
        Assert.That(shell.Get<TextBlock>("MiniArtist").Text, Is.EqualTo("Radiohead"));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("MiniNext")), Is.EqualTo(OnlineSearchTexts.Download));
        Assert.That(shell.Session.IsPreview, Is.True);
    }

    private sealed class EnginePreview(PlaybackCoordinator engine) : IPreviewPlayback
    {
        public Task StartPreview(PreviewItem item)
        {
            engine.StartPreview(item);
            return Task.CompletedTask;
        }

        public Task ReplacePreviewStream(PreviewItem item) => Task.CompletedTask;

        public Task EndPreview(bool restore = true)
        {
            engine.EndPreview();
            return Task.CompletedTask;
        }
    }

    private sealed class StreamResolver : Core.Preview.IPreviewStreamResolver
    {
        public Task<PreviewItem> ResolveAsync(Core.Search.Online.NormalizedCopy copy, CancellationToken token) =>
            Task.FromResult(new PreviewItem(copy.Ref, "https://stream.example/a", new Dictionary<string, string>(), copy.Title, copy.Artists.FirstOrDefault(),
                copy.Raw.DurationMs));
    }

    private sealed class HeldResolver : Core.Preview.IPreviewStreamResolver
    {
        private TaskCompletionSource<PreviewItem> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PreviewItem> ResolveAsync(Core.Search.Online.NormalizedCopy copy, CancellationToken token)
        {
            _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _answer.Task.WaitAsync(token);
        }

        public void Fail() => _answer.TrySetException(new InvalidOperationException("no stream"));
    }

    [AvaloniaTest]
    public async Task APressedPreviewLoadsInBothPlayersFromThePressAndACancelOrAFailureLeavesNothing()
    {
        await using var shell = ShellHarness.Create();
        var resolver = new HeldResolver();
        using var controller = new Core.Preview.PreviewController(shell.Playback, new EnginePreview(shell.Playback.Engine), resolver,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Preview.PreviewController>.Instance);
        using var session = new PlaybackSession(shell.Playback, shell.TrackInfo, shell.Playback.Clock, previews: controller);
        using var mini = new MiniPlayerViewModel(session, shell.Playback.Clock, preview: controller);
        using var now = new NowPlayingViewModel(session, shell.NowPlaying.Favorite, shell.Navigator, shell.Queue, shell.Facts, shell.Haptics, shell.Menu,
            shell.Announcer);
        var miniView = new MiniPlayerView(mini);
        var nowView = new NowPlayingView(now);
        var window = new Window { Width = 360, Height = 800, Content = new Grid { RowDefinitions = new("Auto,*"), Children = { miniView, nowView } } };
        Grid.SetRow(nowView, 1);
        window.Show();
        var copy = Core.Search.Online.ResultNormalizer.Normalize(Raws.Track("vid00000003", "Creep", "Radiohead"));
        Assert.That(mini.IsVisible, Is.False, "the queue is empty");

        var cancelled = controller.StartAsync(copy);
        shell.Pump();

        AssertLoading();
        await controller.CloseAsync();
        await cancelled;
        shell.Pump();
        Assert.That((mini.IsVisible, session.IsLoading), Is.EqualTo((false, false)), "a cancel leaves nothing");

        var failed = controller.StartAsync(copy);
        shell.Pump();
        AssertLoading();
        resolver.Fail();
        await failed;
        shell.Pump();
        Assert.That((mini.IsVisible, session.IsLoading), Is.EqualTo((false, false)), "a failure leaves nothing");
        window.Close();

        void AssertLoading()
        {
            Assert.That(mini.IsVisible, Is.True, "the mini player shows the preview from the press");
            Assert.That(Text(miniView, "MiniTitle"), Is.EqualTo("Creep"));
            Assert.That(Text(miniView, "MiniArtist"), Is.EqualTo("Загружается"));
            var shown = nowView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.That(shown, Does.Contain("Creep").And.Contain("Загружается"), "«Сейчас играет» too");
        }

        static string? Text(Control view, string name) => view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == name).Text;
    }

    [AvaloniaTest]
    public async Task WhileAPreviewLoads_PauseCancelsIt_AndNothingSkipsTheMusicUnderIt()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        using var controller = new Core.Preview.PreviewController(shell.Playback, new EnginePreview(shell.Playback.Engine), new HeldResolver(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Preview.PreviewController>.Instance);
        using var session = new PlaybackSession(shell.Playback, shell.TrackInfo, shell.Playback.Clock, previews: controller);
        using var mini = new MiniPlayerViewModel(session, shell.Playback.Clock, menu: shell.Menu, preview: controller);
        using var now = new NowPlayingViewModel(session, shell.NowPlaying.Favorite, shell.Navigator, shell.Queue, shell.Facts, shell.Haptics, shell.Menu,
            shell.Announcer);
        var view = new MiniPlayerView(mini);
        var window = new Window { Width = 360, Height = 120, Content = view };
        window.Show();
        var copy = Core.Search.Online.ResultNormalizer.Normalize(Raws.Track("vid00000003", "Creep", "Radiohead"));
        var calls = shell.Playback.Calls.Count;

        foreach (var pause in new Action[] { mini.PlayPause, now.PlayPause })
        {
            var start = controller.StartAsync(copy);
            shell.Pump();
            Assert.That((session.Title, session.IsPreviewPending, session.CanSkipNext, session.CanSkipPrevious), Is.EqualTo(("Creep", true, false, false)));
            Assert.That(view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MiniNext").IsEnabled, Is.False);
            mini.Next();
            mini.Swiped(next: false);
            mini.ShowMenu();
            now.Next();
            now.Previous();
            now.Swiped(next: true);
            await now.DoubleTapCoverAsync();
            Assert.That(controller.PendingRef, Is.Not.Null, "nothing but the pause ends the wait");

            pause();
            ShellHarness.PumpUntil(() => controller.PendingRef is null);
            Assert.That(controller.PendingRef, Is.Null, "the pause cancels the preview");
            await start;
            shell.Pump();
            Assert.That((controller.PendingRef, session.IsPreviewPending, session.Title), Is.EqualTo(((string?)null, false, "Трек 1")));
        }

        Assert.That(shell.Playback.Calls.Skip(calls), Is.Empty, "the music under the preview neither paused nor moved on");
        Assert.That((shell.Menu.Shown.Count, shell.Playback.Player.WantsPlayback), Is.EqualTo((0, true)));
        window.Close();
    }

    [AvaloniaTest]
    public async Task MiniPlayer_FragmentOfAnotherCopyOfTheCardNamesItsSource()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        using var controller = new Core.Preview.PreviewController(shell.Playback, new EnginePreview(shell.Playback.Engine), new StreamResolver(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Preview.PreviewController>.Instance);
        using var model = new MiniPlayerViewModel(shell.Session, shell.Playback.Clock, preview: controller);
        var view = new MiniPlayerView(model);
        var window = new Window { Width = 360, Height = 120, Content = view };
        window.Show();
        var shown = Core.Search.Online.ResultNormalizer.Normalize(new Core.Sources.RawResult(Core.Sources.RawKind.Track, "Soulseek", "peer|Creep.mp3", "", [], null,
            239_000, 0.5) { FilePath = @"Radiohead\Pablo Honey\02 - Creep.mp3" });
        var fragment = Core.Search.Online.ResultNormalizer.Normalize(Raws.Track("vid00000003", "Creep", "Radiohead", officiality: 0.2));

        await controller.StartAsync(fragment, shown);
        shell.Pump();

        var badge = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "MiniPreview");
        Assert.That(badge.IsEffectivelyVisible, Is.True);
        Assert.That(badge.Text, Is.EqualTo("ПРЕВЬЮ · YouTube Music"));
        Assert.That(model.AccessibleName, Does.StartWith("превью · youtube music: "));
        Assert.That(controller.Current?.Ref, Is.EqualTo(shown.Ref), "«Скачать» takes the copy the card shows");
        window.Close();
    }

    [AvaloniaTest]
    public async Task MiniPlayer_AfterThePreviewTheOwnersTrackIsBackWithoutTheBadge()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Playback.Engine.StartPreview(Stream);
        shell.Pump();

        shell.Playback.Engine.EndPreview();
        shell.Pump();

        Assert.That(shell.Get<TextBlock>("MiniPreview").IsEffectivelyVisible, Is.False);
        Assert.That(shell.Get<Button>("MiniClosePreview").IsEffectivelyVisible, Is.False);
        Assert.That(shell.Get<TextBlock>("MiniTitle").Text, Is.EqualTo("Трек 1"));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("MiniNext")), Is.Not.EqualTo(OnlineSearchTexts.Download));
    }

    [AvaloniaTest]
    public async Task MiniPlayer_InAPreviewHasNoWayToTheQueueTrackMenu()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Playback.Engine.StartPreview(Stream);
        shell.Pump();
        var calls = shell.Playback.Calls.Count;

        shell.Click(shell.Get<Button>("MiniNext"));
        shell.Pump();

        Assert.That(shell.Playback.Calls, Has.Count.EqualTo(calls), "«Скачать» does not skip the queue");
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly IServiceProvider? _previous = App.Services;

        public required DiscographyRig Rig { get; init; }

        public required ShellHarness Shell { get; init; }

        public required DownloadsViewModel Model { get; init; }

        public required WishlistStore Store { get; init; }

        public static async Task<Scene> CreateAsync()
        {
            var rig = await DiscographyRig.CreateAsync();
            var downloads = rig.Work;
            DownloadsViewModel? model = null;
            WishlistStore? store = null;
            var shell = ShellHarness.Create(configureRoots: (h, roots) =>
            {
                store = rig.Wishlist;
                model = new DownloadsViewModel(downloads.Coordinator, h.Navigator, h.Settings, downloads.Library.Storage, announcer: h.Announcer,
                    time: h.Library.Time, wishlistStore: store, wishlistDownloads: rig.WishlistDownloads);
                h.AddDownloads(model);
            });
            var scene = new Scene { Rig = rig, Shell = shell, Model = model!, Store = store! };
            App.Services = new Layered(new ServiceCollection().AddSingleton(shell.Snackbars).BuildServiceProvider(), scene._previous);
            return scene;
        }

        public void Settle()
        {
            Shell.View.FinishTransitions();
            Shell.Pump();
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _previous;
            Model.Dispose();
            await Shell.DisposeAsync();
            await Rig.DisposeAsync();
        }
    }

    private sealed class Layered(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }

    private static WishlistItem Item(string id, string title) =>
        new(0, "YouTubeMusic", id, "https://music.youtube.com/watch?v=" + id, title, "Radiohead", "Pablo Honey", 239_000, DateTimeOffset.UnixEpoch);

    [AvaloniaTest]
    public async Task Wishlist_SegmentListsTheItemsAndShowsTheEmptyStateWhenThereAreNone()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Shell.OpenDownloads();
        scene.Settle();
        scene.Shell.Click("SegmentWishlist");
        scene.Settle();
        Assert.That(scene.Shell.Get<Control>("WishlistEmpty").IsEffectivelyVisible, Is.True);

        await scene.Store.AddAsync(Item("vid00000001", "Creep"));
        await scene.Store.AddAsync(Item("vid00000002", "Let Down"));
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 2);
        scene.Settle();

        var ids = scene.Model.WishlistItems.Select(i => i.Id).ToList();
        Assert.That(scene.Shell.Get<Control>("WishlistEmpty").IsEffectivelyVisible, Is.False);
        Assert.That(ids.All(id => scene.Shell.Find<Control>("Wished." + id) is not null), Is.True);
        Assert.That(AutomationProperties.GetName(scene.Shell.Get<Control>("Wished." + ids[0])), Does.StartWith("Let Down"), "the newest first");
        var wish = scene.Shell.Get<Control>("Wished." + ids[0]);
        var labels = wish.GetVisualDescendants().OfType<TextBlock>().ToList();
        var find = labels.Single(text => text.Text == "Найти копии");
        var title = labels.Single(text => text.Text == "Let Down");
        Assert.That(scene.Shell.BoundsInWindow(find.FindAncestorOfType<Button>()!).Left, Is.EqualTo(scene.Shell.BoundsInWindow(title).Left).Within(1));
        Assert.That(find.FindAncestorOfType<Button>()!.Bounds.Height, Is.GreaterThanOrEqualTo(48));
        var bounds = scene.Shell.BoundsInWindow(wish);
        foreach (var corner in new[] { new Point(bounds.Left + 2, bounds.Top + 2), new Point(bounds.Right - 2, bounds.Top + 2),
                     new Point(bounds.Left + 2, bounds.Bottom - 2), new Point(bounds.Right - 2, bounds.Bottom - 2) })
        {
            DesignControlTests.Tap(scene.Shell.Window, corner);
            Assert.That(scene.Shell.View.Sheets.IsOpen, Is.True, corner.ToString());
            scene.Shell.View.Sheets.TryCloseTop();
            scene.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ImportedWishUsesTheSameSegmentBulkActionsAndUndo()
    {
        await using var scene = await Scene.CreateAsync();
        var library = scene.Rig.Work.Library;
        var imports = new HistoryImportService(library.Database, library.Writer, new IdleImportNetworkFactory(),
            library.Log.For<HistoryImportService>(), scene.Store);
        var path = Path.Combine(library.Root, "playlist.json");
        await File.WriteAllTextAsync(path, """
            {"playlists":[{"name":"Morning","items":[{"track":{"artistName":"Radiohead","trackName":"Creep"}}]}]}
            """);
        var model = new HistoryImportViewModel(imports, downloads: scene.Rig.WishlistDownloads);
        await model.OpenFileAsync(path);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.That(model.CanImport, Is.True, $"{model.Phase} {model.Message} {model.Summary}");
        await model.ImportAsync();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.That(await scene.Store.ListAsync(), Has.Count.EqualTo(1), $"{model.Phase} {model.Message} {model.Summary}");
        scene.Shell.OpenDownloads();
        scene.Settle();
        scene.Shell.Click("SegmentWishlist");
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 1);
        scene.Settle();
        var item = scene.Model.WishlistItems.Single();
        Assert.That(AutomationProperties.GetName(scene.Shell.Get<Control>("Wished." + item.Id)), Does.Contain("Импорт из Spotify"));
        Assert.That(scene.Rig.Metadata.Network.Requests, Is.Empty);

        scene.Rig.RecordingSearch();
        await scene.Store.AddAsync(Item("unrelated", "Other"));
        var resultView = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            var find = ShellHarness.Find<Button>(resultView, "FindMissing")!;
            Assert.That(find.IsEffectivelyVisible, Is.True);
            find.Command!.Execute(find.CommandParameter);
            Assert.That(model.SearchNote, Is.EqualTo(HistoryImportTexts.SearchingCopy));
            await model.FindMissingCommand.ExecutionTask!;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(model.SearchNote, Is.EqualTo(HistoryImportTexts.SearchResults));
        }
        finally
        {
            resultView.Close();
        }
        var scoped = await scene.Store.ListAsync();
        Assert.That(scoped.Single(w => w.Id == item.Id).SearchState, Is.EqualTo(WishlistSearchState.Found));
        Assert.That(scoped.Single(w => w.SourceId == "unrelated").LastSearchedAt, Is.Null);

        await scene.Model.LoadWishlistAsync();
        await scene.Model.FindAllWishlistAsync();
        await scene.Model.DownloadAllWishlistAsync();
        Assert.That((await scene.Rig.Work.Store.GetAllAsync()).Single().Title, Is.EqualTo("Creep"));

        item = (await scene.Store.ListAsync(model.AppliedId)).Single();
        bool WishIsListed() => scene.Model.WishlistItems.Any(w => w.Source == item.Source && w.SourceId == item.SourceId);
        await scene.Model.RemoveWishlistAsync(item);
        Assert.That(await scene.Store.ListAsync(model.AppliedId), Is.Empty);
        ShellHarness.PumpUntil(() => !WishIsListed());
        Assert.That(WishIsListed(), Is.False, "the removed wish leaves the list before undo");
        await scene.Model.UndoRemoveWishlistAsync(item);
        ShellHarness.PumpUntil(WishIsListed);
        Assert.That(WishIsListed(), Is.True, "undo restores the wish to the list");
        var restored = (await scene.Store.ListAsync(model.AppliedId)).Single();
        Assert.That((restored.ImportLabels, restored.SearchState), Is.EqualTo((item.ImportLabels, item.SearchState)));
        Assert.That(restored.ActiveDownloadId, Is.EqualTo(item.ActiveDownloadId).And.Not.Null, "undo keeps the download of the wish");
        // A wish whose download is not finished outlives its import, so the download ends first.
        await scene.Rig.Work.Coordinator.CancelAsync(restored.ActiveDownloadId!.Value);
        await imports.DeleteAsync(model.AppliedId);
        Assert.That((await scene.Store.ListAsync()).Single().SourceId, Is.EqualTo("unrelated"));
    }

    [AvaloniaTest]
    public async Task Wishlist_MenuOffersDownloadAndRemoveAndRemoveEmptiesTheList()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Store.AddAsync(Item("vid00000001", "Creep"));
        scene.Shell.OpenDownloads();
        scene.Settle();
        scene.Shell.Click("SegmentWishlist");
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 1);
        scene.Settle();
        var id = scene.Model.WishlistItems[0].Id;
        await scene.Store.SaveSearchAsync(id, WishlistSearchState.Found, 1);
        await scene.Model.LoadWishlistAsync();
        scene.Settle();

        scene.Shell.Click("WishedMenu." + id);
        var buttons = scene.Shell.Window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.That(buttons.Any(b => AutomationProperties.GetName(b) == OnlineSearchTexts.WishlistDownload), Is.True);
        var remove = buttons.First(b => AutomationProperties.GetName(b) == OnlineSearchTexts.WishlistRemove);
        if (remove.Command is { } command)
            command.Execute(remove.CommandParameter);
        else
            scene.Shell.Click(remove);
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 0);
        scene.Settle();

        Assert.That(await scene.Store.ListAsync(), Is.Empty);
        Assert.That(scene.Shell.Get<Control>("WishlistEmpty").IsEffectivelyVisible, Is.True);
    }
}
