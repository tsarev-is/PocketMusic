using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Podcasts;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Podcasts;
using PocketMusic.Settings;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

/// <summary>
/// The pages of podcasts with channels of YouTube.
/// </summary>
public sealed class PodcastVideoViewTests
{
    private static async Task<(PodcastRig Rig, FakeTube Tube, long Show)> SubscribedAsync(int videos)
    {
        var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        return (rig, tube, (await rig.Store.ShowsAsync()).Single().Id);
    }

    private static string? Spoken(ItemRow row) => AutomationProperties.GetName(row.Surface);

    [AvaloniaTest]
    public async Task TheSubscriptionTellsHowManyVideosAreNewUntilItIsOpened()
    {
        var (rig, tube, show) = await SubscribedAsync(40);
        await using var _ = rig;
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.Add(tube.Videos, "one", "Первое");
        tube.Add(tube.Videos, "two", "Второе");
        using (var main = new PodcastScene(rig, new PodcastsRef()))
        {
            Assert.That(main.All<ItemRow>().Where(row => row.Name == "PodcastEpisode").Select(Spoken), Has.Exactly(2).Items);
            main.Click(main.All<Chip>().Single(chip => AutomationProperties.GetName(chip) == "Подписки" || chip.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Подписки")));
            Assert.That(main.All<ItemRow>().Select(Spoken), Does.Contain("Космос, 2 новых видео · Канал YouTube"));
        }

        using (var page = new PodcastScene(rig, new PodcastRef(show)))
        {
            Assert.That(page.All<ItemRow>().Count(row => Spoken(row)!.Contains(", Новое")), Is.EqualTo(2));
            // Nothing is downloaded by itself: there is no switch for it.
            Assert.That(page.All<SettingsRow>().Select(row => row.Label), Does.Not.Contain("Скачивать новые эпизоды"));
        }

        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
        using var again = new PodcastScene(rig, new PodcastRef(show));
        Assert.That(again.All<ItemRow>().Any(row => Spoken(row)!.Contains(", Новое")), Is.False);
    }

    [AvaloniaTest]
    public async Task SeveralChosenEpisodesAreDownloaded()
    {
        var (rig, _, show) = await SubscribedAsync(4);
        await using var _ = rig;
        using var scene = new PodcastScene(rig, new PodcastRef(show));
        scene.Wait(() => !rig.Model.IsLoadingOlder);
        scene.Click((Button)scene.Get<SettingsRow>("PodcastChoose").FocusTarget);
        Assert.That(scene.Get<Button>("PodcastDownloadChosen").IsEnabled, Is.False);
        foreach (var title in new[] { "Видео 1", "Видео 2", "Видео 0", "Видео 2" })
            scene.Click(scene.All<ItemRow>().Single(row => row.Name == "PodcastEpisode" && Spoken(row)!.Contains(title)).Surface);
        Assert.That(scene.All<ItemRow>().Count(row => Spoken(row)!.StartsWith("Выбрано")), Is.EqualTo(2));
        Assert.That(scene.Get<Button>("PodcastDownloadChosen").Content?.ToString() ?? "", Does.Contain("2 эпизода").Or.Empty);
        scene.Click(scene.Get<Button>("PodcastDownloadChosen"));
        scene.Wait(() => !rig.Model.Busy);
        Assert.That((await rig.Store.QueuedAsync(default)).Select(item => item.Title), Is.EquivalentTo(new[] { "Видео 0", "Видео 1" }));
        Assert.That(scene.All<StackPanel>().Any(panel => panel.Name == "PodcastChoice"), Is.False);
    }

    [AvaloniaTest]
    public async Task OlderVideosLoadAtTheEndOfTheList()
    {
        var (rig, tube, show) = await SubscribedAsync(45);
        await using var _ = rig;
        using var scene = new PodcastScene(rig, new PodcastRef(show));
        Assert.That(rig.Model.Episodes, Has.Count.EqualTo(30));
        var list = scene.Get<ListBox>("PodcastRows");
        list.ScrollIntoView(list.ItemCount - 1);
        scene.Wait(() => rig.Model.Episodes.Count > 30 && !rig.Model.IsLoadingOlder);
        for (var i = 0; i < 5 && rig.Model.HasOlder; i++)
        {
            list.ScrollIntoView(list.ItemCount - 1);
            scene.Pump();
            await rig.Model.OlderAsync();
            scene.Wait(() => !rig.Model.IsLoadingOlder);
        }
        Assert.That(rig.Model.Episodes.Select(item => item.Video), Is.EqualTo(tube.Videos.Select(video => video.Id)));
        list.ScrollIntoView(list.ItemCount - 1);
        scene.Pump();
        Assert.That(scene.All<ItemRow>().Select(Spoken), Has.Some.Contains("Видео 44"));
        Assert.That(scene.All<Border>().Any(row => row.Name == "PodcastOlder"), Is.False);
    }

    [AvaloniaTest]
    public async Task EveryRowKeepsItsLeftEdgeWhateverHasBeenLoadedAndScrolled()
    {
        var (rig, _, show) = await SubscribedAsync(300);
        await using var _ = rig;
        using var scene = new PodcastScene(rig, new PodcastRef(show));
        var list = scene.Get<ListBox>("PodcastRows");
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        var edges = new Dictionary<string, HashSet<double>>();
        var ends = new HashSet<string>();
        for (var portion = 0; portion < 4; portion++)
        {
            var before = rig.Model.Episodes.Count;
            for (var i = 0; i < 400 && rig.Model.Episodes.Count == before; i++)
                Move(300);
            scene.Wait(() => rig.Model.Episodes.Count > before && !rig.Model.IsLoadingOlder);
        }
        for (var i = 0; i < 400 && scroll.Offset.Y > 0; i++)
            Move(-300);
        Assert.That(edges, Has.Count.GreaterThan(100));
        Assert.That(edges.Where(row => !row.Value.SetEquals([16])).Select(row => $"{row.Key}: {string.Join(", ", row.Value)}"), Is.Empty);
        Assert.That(ends, Has.Count.EqualTo(1), string.Join("; ", ends));

        void Move(double by)
        {
            scroll.Offset = new(0, Math.Max(0, scroll.Offset.Y + by));
            scene.Pump();
            foreach (var row in scene.All<ItemRow>().Where(row => row is { Name: "PodcastEpisode", IsEffectivelyVisible: true }))
            {
                var title = row.GetVisualDescendants().OfType<TextBlock>().First();
                var edge = Math.Round(Avalonia.VisualExtensions.TranslatePoint(title, default, scene.Window)!.Value.X, 1);
                if (!edges.TryGetValue(title.Text!, out var known))
                    edges.Add(title.Text!, known = []);
                known.Add(edge);
            }
            // The row at the end leaves and comes back: it keeps its look too.
            if (scene.All<Button>().FirstOrDefault(button => button.Name == "PodcastOlderMore") is { } more)
                ends.Add($"{more.MinHeight}, {more.Padding}, {more.CornerRadius}, {more.FontSize}");
        }
    }

    [AvaloniaTest]
    public async Task WithYouTubeOffThePageTellsWhatToTurnOn()
    {
        var (rig, _, show) = await SubscribedAsync(3);
        await using var _ = rig;
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        rig.Runtime.Calls.Clear();
        rig.Http.Calls.Clear();
        using var scene = new PodcastScene(rig, new PodcastRef(show));
        Assert.That(scene.Get<StackPanel>("PodcastYouTubeOff").GetVisualDescendants().OfType<TextBlock>().First().Text, Does.Contain("«Источниках»"));
        scene.Click(scene.Get<Button>("PodcastOpenSources"));
        Assert.That(rig.Navigation.Opened.Single(), Is.EqualTo(new SettingsSourcesRef()));
        await rig.Model.DownloadAsync(rig.Model.Episodes[0]);
        Assert.That((rig.Model.NeedsYouTube, rig.Model.Message), Is.EqualTo((true, "")));
        Assert.That(rig.Runtime.Calls, Is.Empty);
        Assert.That(rig.Http.Calls, Is.Empty);
        rig.Services.SetEnabled(OutboundProvider.YouTube, true);
        scene.Wait(() => !scene.All<StackPanel>().Any(panel => panel.Name == "PodcastYouTubeOff"));
    }

    [AvaloniaTest]
    public async Task AnImportNamesTheChannelsItLeftOut()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 3);
        using var scene = new PodcastScene(rig, new PodcastsRef());
        scene.Wait(() => !rig.Model.Busy);
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        scene.Pump();
        IReadOnlyList<Subscription> list = [new("Космос", new(FakeTube.Page)), new("Лекции", new("https://www.youtube.com/c/lectures"))];
        await rig.Model.ImportAsync(list);
        Assert.That((rig.Model.Message, rig.Model.NeedsYouTube), Is.EqualTo(("Не добавлены, потому что YouTube выключен: Космос, Лекции", true)));

        rig.Services.SetEnabled(OutboundProvider.YouTube, true);
        scene.Pump();
        tube.Error = "x: This channel does not exist.";
        await rig.Model.ImportAsync(list);
        Assert.That((rig.Model.Message, rig.Model.NeedsYouTube), Is.EqualTo(("Не удалось добавить каналы: Космос, Лекции", false)));
        tube.Error = null;
        await rig.Model.ImportAsync(list);
        Assert.That(rig.Model.Message, Is.EqualTo("Подписки добавлены"));
        Assert.That(rig.Model.Shows, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ChannelsAreFoundByNameWithoutTheConsentForApple()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, 3);
        using var scene = new PodcastScene(rig, new PodcastSearchRef(Channels: true));
        var query = scene.Get<TextBox>("PodcastQuery");
        Assert.That(AutomationProperties.GetName(query), Is.EqualTo("Название канала"));
        query.Text = "космос";
        scene.Pump();
        Assert.That(rig.Runtime.Calls, Is.Empty);
        scene.Click(scene.Get<Button>("PodcastFind"));
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(scene.All<ItemRow>().Select(Spoken), Is.EqualTo(new[] { "Space Channel, @space, Канал YouTube, Подписаться", "Space Clips, @spaceclips, Канал YouTube, Подписаться" }));
        Assert.That(rig.Runtime.Calls.Single().Operation, Is.EqualTo(OutboundOperation.PodcastChannelSearch));
        Assert.That(tube.Pages.Single(), Does.Contain("search_query=%D0%BA%D0%BE%D1%81%D0%BC%D0%BE%D1%81"));
        tube.Error = "[youtube:tab] Sign in to confirm you’re not a bot";
        await rig.Model.FindAsync("космос");
        Assert.That(rig.Model.Message, Is.EqualTo("Поиск YouTube сейчас недоступен, канал можно добавить по ссылке"));
    }

    [AvaloniaTest]
    public async Task ASharedLinkIsOfferedOnceAndRefusalsAreSaidPlainly()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, 3);
        using var scene = new PodcastScene(rig, new PodcastsRef(FakeTube.Page));
        scene.Wait(() => scene.All<TextBox>().Any(box => box.Name == "PodcastAddress"));
        Assert.That(scene.Get<TextBox>("PodcastAddress").Text, Is.EqualTo(FakeTube.Page));
        Assert.That(rig.Runtime.Calls, Is.Empty);
        await rig.Model.SubscribeAsync(FakeTube.Page);
        Assert.That(rig.Model.Shows.Single().Title, Is.EqualTo("Космос"));
        tube.Error = "@nobody: YouTube said: This channel does not exist.";
        await rig.Model.SubscribeAsync("@nobody");
        Assert.That(rig.Model.Message, Is.EqualTo("Такого канала или плейлиста нет на YouTube"));
        await rig.Downloads.EnqueueAsync(rig.Model.Episodes[0]);
        tube.Error = "[youtube] x: The uploader has not made this video available in your country";
        await rig.Downloads.RunAsync(default);
        using var page = new PodcastScene(rig, new PodcastRef(rig.Model.Shows.Single().Id));
        Assert.That(page.All<ItemRow>().Select(Spoken), Has.Some.Contains("Видео недоступно в вашей стране"));
    }
}
