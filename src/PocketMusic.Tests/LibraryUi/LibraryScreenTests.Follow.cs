using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Imports;
using PocketMusic.Discography;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Imports.AccountTransferTests;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    public async Task CollectionArtistPageFollowsWithDefaultSettingsAndUnfollowsWithUndo()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        catalog.Metadata.Network.Offline = true;
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var follows = new ArtistFollows(h.Library.Writer, h.Library.Time, null);
        using var provider = FollowServices(h, catalog, follows);
        var original = App.Services;
        App.Services = provider;
        try
        {
            Assert.That(h.Navigator.Open(new ArtistRef(id)), Is.True);
            var button = FollowButton(h, "Подписаться");
            h.Click(button);
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "Вы подписаны на " + name);
            Assert.That(h.Snackbars.Current?.Text, Is.EqualTo("Вы подписаны на " + name));
            Assert.That(h.Snackbars.Current!.ActionLabel, Is.EqualTo("Настроить"));
            h.Snackbars.Dismiss(h.Snackbars.Current!);
            button = FollowButton(h, "Вы подписаны");
            Assert.That(follows.Find(id), Is.Not.Null);

            // «Вы подписаны» opens the settings: only the radar, albums and EP, each switch read with its state.
            h.Click(button);
            ShellHarness.PumpUntil(() => Find<RadioButton>(h.View.Sheets, r => r.Name == "FollowModeRadar") is not null);
            Assert.Multiple(() =>
            {
                Assert.That(Find<RadioButton>(h.View.Sheets, r => r.Name == "FollowModeRadar")!.IsChecked, Is.True);
                Assert.That(Find<RadioButton>(h.View.Sheets, r => r.Name == "FollowModeAuto")!.IsChecked, Is.False);
                Assert.That(AutomationProperties.GetName(Find<RadioButton>(h.View.Sheets, r => r.Name == "FollowModeAuto")!),
                    Is.EqualTo("Скачивать автоматически по Wi-Fi"));
                Assert.That(Toggle(h, ReleaseTypes.Album).IsOn, Is.True);
                Assert.That(Toggle(h, ReleaseTypes.Ep).IsOn, Is.True);
                Assert.That(Toggle(h, ReleaseTypes.Single).IsOn, Is.False);
                Assert.That(Named(h, "Альбомы, переключатель, включён"), Is.Not.Null);
                Assert.That(Named(h, "Синглы, переключатель, выключен"), Is.Not.Null);
            });

            h.Click(Find<RadioButton>(h.View.Sheets, r => r.Name == "FollowModeAuto")!);
            ShellHarness.PumpUntil(() => follows.Find(id)?.Mode == FollowMode.AutoDownload);
            h.Click(Toggle(h, ReleaseTypes.Single).GetVisualDescendants().OfType<ItemSurface>().First());
            ShellHarness.PumpUntil(() => Toggle(h, ReleaseTypes.Single).IsOn);
            Assert.Multiple(() =>
            {
                Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Name == "FollowSince")?.Text,
                    Is.EqualTo("Будут скачиваться релизы, вышедшие после 1 марта 2026"));
                Assert.That(follows.Find(id)!.Types, Is.EqualTo(ReleaseTypes.Album | ReleaseTypes.Ep | ReleaseTypes.Single));
                Assert.That(Named(h, "Синглы, переключатель, включён"), Is.Not.Null);
            });

            h.Click(Button(h.View.Sheets, "Отписаться"));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "Подписка снята");
            Assert.That(h.Snackbars.Current?.Text, Is.EqualTo("Подписка снята"));
            Assert.That(h.Snackbars.Current?.ActionLabel, Is.EqualTo("Отменить"));
            FollowButton(h, "Подписаться");
            Assert.That(follows.Find(id), Is.Null);

            h.Snackbars.Activate(h.Snackbars.Current!);
            FollowButton(h, "Вы подписаны");
            Assert.That(follows.Find(id)?.Mode, Is.EqualTo(FollowMode.AutoDownload));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ArtistMenuFollowsAndUnfollows()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var follows = new ArtistFollows(h.Library.Writer, h.Library.Time, null);
        using var provider = FollowServices(h, catalog, follows);
        var original = App.Services;
        App.Services = provider;
        try
        {
            await actions.MenuAsync(new ListRow(id, name, "", Section.Artists), null);
            h.Click(Button(h.View.Sheets, "Подписаться"));
            ShellHarness.PumpUntil(() => follows.Find(id) is not null);
            Assert.That(follows.Find(id)?.Mode, Is.EqualTo(FollowMode.RadarOnly));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "Вы подписаны на " + name);

            await actions.MenuAsync(new ListRow(id, name, "", Section.Artists), null);
            h.Click(Button(h.View.Sheets, "Отписаться"));
            ShellHarness.PumpUntil(() => follows.Find(id) is null);
            Assert.That(follows.Find(id), Is.Null);
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ArtistsEntryOpensTransferredRowsWithIndependentActionsAndFullPressFeedback()
    {
        await using var h = Start();
        var library = h.Library;
        var (id, name) = FirstArtist(h);
        var transfers = new AccountTransferService(library.Database, library.Writer, new WishlistStore(library.Writer, library.Time),
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var plan = await transfers.PlanAsync(Export(artists: [new("Absent", null), new(name, null)]));
        await transfers.ApplyAsync(plan, Select(plan));
        var follows = new ArtistFollows(library.Writer, library.Time);
        using var provider = new ServiceCollection().AddSingleton(transfers).AddSingleton(follows)
            .AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Snackbars)
            .AddSingleton(library.Log.For<TransferredArtistsViewModel>()).AddTransient<TransferredArtistsViewModel>()
            .BuildServiceProvider();
        var original = App.Services;
        App.Services = provider;
        AccountTransferPages.Register(h.Navigator.Pages, provider);
        try
        {
            h.Click(Button(Screen(h), "Исполнители"));
            const string entry = "Из Spotify / YouTube Music (2)";
            Rendered(h, entry);
            h.Click(Find<ItemSurface>(Screen(h), b => AutomationProperties.GetName(b)?.StartsWith(entry, StringComparison.Ordinal) == true)!);
            ShellHarness.PumpUntil(() => Find<Button>(h.View, b => b.Name == "ArtistFollowButton") is not null);
            var view = h.View.GetVisualDescendants().OfType<TransferredArtistsView>().Single();
            var row = view.GetVisualDescendants().OfType<ItemRow>().First();
            Assert.That(AutomationProperties.GetName(row.Surface), Does.StartWith(name + " · Spotify · в коллекции · "));
            Assert.That(Button(row, "Подписаться"), Is.Not.Null);
            Assert.That(Button(row, "Действия · " + name), Is.Not.Null);
            DesignControlTests.AssertItemFeedback(h.Window, row, row.Surface);
            Assert.That(follows.Current, Is.Empty);
            Assert.That(transfers.NetworkCreations, Is.Zero);
            h.Click(row.Surface);
            Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(id)));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ArtistsListLeadsToTheSubscriptions()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var follows = new ArtistFollows(h.Library.Writer, h.Library.Time, null);
        await follows.FollowAsync(new FollowTarget(name, id));
        using var provider = FollowServices(h, catalog, follows);
        var original = App.Services;
        App.Services = provider;
        try
        {
            h.Click(Button(Screen(h), "Исполнители"));
            Rendered(h, "Подписки (1)");
            h.Click(Find<ItemSurface>(Screen(h), b => AutomationProperties.GetName(b)?.StartsWith("Подписки (1)", StringComparison.Ordinal) == true)!);
            ShellHarness.PumpUntil(() => h.View.GetVisualDescendants().OfType<SettingsRow>().Any(r => r.Name == "FollowedArtist." + id));
            var row = h.View.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "FollowedArtist." + id);
            Assert.That(row.Description, Is.EqualTo("Только в радаре · Альбомы, EP\nЕщё не проверялось"));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task TheCountOfSubscriptionsFollowsTheMenuOfTheList()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        catalog.Metadata.Network.Offline = true;
        await using var h = Start();
        var (id, name) = FirstArtist(h);
        var follows = new ArtistFollows(h.Library.Writer, h.Library.Time, null);
        using var provider = FollowServices(h, catalog, follows);
        var original = App.Services;
        App.Services = provider;
        try
        {
            h.Click(Button(Screen(h), "Исполнители"));
            Rendered(h, "Подписки (0)");
            await actions.MenuAsync(new ListRow(id, name, "", Section.Artists), null);
            h.Click(Button(h.View.Sheets, "Подписаться"));
            ShellHarness.PumpUntil(() => follows.Find(id) is not null);
            Rendered(h, "Подписки (1)");
            Assert.That(Find<ItemSurface>(Screen(h), b => AutomationProperties.GetName(b)?.StartsWith("Подписки (1)", StringComparison.Ordinal) == true),
                Is.Not.Null, "the name read aloud counts too");
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ArtistMenuAsksForTheArtistOfMusicBrainzOfAnAmbiguousName()
    {
        await using var catalog = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(catalog);
        await using var h = Start();
        var (id, _) = FirstArtist(h);
        var follows = new ArtistFollows(h.Library.Writer, h.Library.Time, null);
        using var provider = FollowServices(h, catalog, follows);
        var original = App.Services;
        App.Services = provider;
        try
        {
            await actions.MenuAsync(new ListRow(id, "Nirvana", "", Section.Artists), null);
            h.Click(Button(h.View.Sheets, "Подписаться"));
            ShellHarness.PumpUntil(() => Find<BottomSheet>(h.View.Sheets, s => s.Name == "DiscographyArtistChoice" && s.IsEffectivelyVisible) is not null);
            Assert.That(follows.Find(id), Is.Null, "nothing is followed before the choice");
            h.Click(Find<Button>(h.View.Sheets, b => b.IsEffectivelyVisible && AutomationProperties.GetName(b)?.Contains("Великобритания", StringComparison.Ordinal) == true)!);
            ShellHarness.PumpUntil(() => follows.Find(id) is not null);
            Assert.That(follows.Find(id)!.Mbid, Is.EqualTo(CatalogTests.BritishNirvana));
        }
        finally
        {
            App.Services = original;
        }
    }

    private ServiceProvider FollowServices(ShellHarness h, DiscographyRig catalog, ArtistFollows follows)
    {
        var provider = catalog.Services().AddSingleton(actions).AddSingleton<INavigator>(h.Navigator).AddSingleton(h.Shell)
            .AddSingleton(h.Snackbars).AddSingleton(follows).AddSingleton<TimeProvider>(h.Library.Time).BuildServiceProvider();
        LibraryPages.Register(h.Navigator.Pages, provider);
        provider.GetRequiredService<DiscographyPages>().Register(h.Navigator.Pages);
        return provider;
    }

    private static (long Id, string Name) FirstArtist(ShellHarness h) => h.Library.Read(c => c.Query(
        "SELECT a.id, a.name FROM artist a WHERE a.id=(SELECT album_artist_id FROM release ORDER BY id LIMIT 1)",
        r => (r.GetInt64(0), r.GetString(1))).Single());

    private static Button FollowButton(ShellHarness h, string text)
    {
        Button? button = null;
        ShellHarness.PumpUntil(() => (button = Find<Button>(Screen(h), b => b.Name == "ArtistFollowButton" && b.Content as string == text)) is not null);
        return button ?? throw new AssertionException($"No follow button '{text}'");
    }

    private static SettingsRow Toggle(ShellHarness h, ReleaseTypes type) =>
        Find<SettingsRow>(h.View.Sheets, r => r.Name == "FollowType." + type) ?? throw new AssertionException($"No switch of {type}");

    private static Control? Named(ShellHarness h, string name) => Find<Control>(h.View.Sheets, c => AutomationProperties.GetName(c) == name);
}
