using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Downloads;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Shell;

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
                DownloadsPages.Root(roots, model);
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
        scene.Shell.Click("TabButton.Downloads");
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
    }

    [AvaloniaTest]
    public async Task Wishlist_MenuOffersDownloadAndRemoveAndRemoveEmptiesTheList()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Store.AddAsync(Item("vid00000001", "Creep"));
        scene.Shell.Click("TabButton.Downloads");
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
