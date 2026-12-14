using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Metadata;

public sealed class AlbumCoverViewTests
{
    [AvaloniaTest]
    public async Task AlbumDetailsShowsGroupCreditAfterTakingCoverOfAnotherEdition()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await CoverPolicyTests.AlbumAsync(rig);
        CoverPolicyTests.Image(rig, $"/release-group/{CoverPolicyTests.Group}/front-1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([id]);

        var model = new AlbumCoverDetailsViewModel(id, rig.CoverPolicy);
        await model.LoadAsync();
        Task? pending = null;
        var sheet = AlbumCoverDetailsSheet.Create("Album", "Artist", model, work => pending = work());
        var window = DesignTestApp.Show(sheet);
        try
        {
            var label = Find<TextBlock>(sheet, "CoverOtherEdition");
            var button = Find<Button>(sheet, "UseOtherEditionCover");
            Assert.That(label.IsVisible, Is.False);
            Assert.That(button.Content, Is.EqualTo("Взять обложку другого издания"));

            button.Command!.Execute(null);
            await pending!;

            Assert.That(label.IsVisible, Is.True);
            Assert.That(label.Text, Is.EqualTo("Обложка другого издания"));
            Assert.That(button.IsVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task OtherEditionActionReportsWhenArchiveWasTurnedOff()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await CoverPolicyTests.AlbumAsync(rig);
        var model = new AlbumCoverDetailsViewModel(id, rig.CoverPolicy);
        await model.LoadAsync();
        Assert.That(model.Details.CanUseOtherEdition, Is.False);
        CoverPolicyTests.Image(rig, $"/release-group/{CoverPolicyTests.Group}/front-1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([id]);
        await model.LoadAsync();

        Task? pending = null;
        var sheet = AlbumCoverDetailsSheet.Create("Album", "Artist", model, work => pending = work());
        var window = DesignTestApp.Show(sheet);
        try
        {
            var button = Find<Button>(sheet, "UseOtherEditionCover");
            Assert.That(button.IsVisible, Is.True);
            rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
            button.Command!.Execute(null);
            await pending!;

            var feedback = Find<TextBlock>(sheet, "CoverActionFeedback");
            Assert.That(feedback.IsVisible, Is.True);
            Assert.That(feedback.Text, Is.EqualTo(Resources.Strings.CoverArchiveDisabled));
            Assert.That(button.IsVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task MatchingLargerCoverOffersExplicitReplacementForEmbeddedPicture()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var small = CoverFixtures.Image(300);
        var id = await CoverPolicyTests.AlbumAsync(rig, picture: small);
        CoverPolicyTests.Image(rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(1200));
        // A voluntarily opened catalog can already have placed the larger image in the cache.
        await rig.Covers.GetFrontAsync(CoverPolicyTests.Release, OutboundIntent.ArtistDiscography, default);
        var track = rig.Library.Read(c => Core.Metadata.CoverArt.CoverAlbum.Read(c, id))!.Tracks.Single();
        var hash = rig.Files.ComputeSha256(track.Path);

        var model = new AlbumCoverDetailsViewModel(id, rig.CoverPolicy);
        await model.LoadAsync();
        Task? pending = null;
        var sheet = AlbumCoverDetailsSheet.Create("Album", "Artist", model, work => pending = work());
        var window = DesignTestApp.Show(sheet);
        try
        {
            var button = Find<Button>(sheet, "ReplaceWithLargerCover");
            Assert.That(button.IsVisible, Is.True);
            Assert.That(button.Content, Is.EqualTo("Есть эта обложка крупнее · Заменить"));
            Assert.That(rig.Library.Read(c => Core.Metadata.CoverArt.CoverAlbum.Read(c, id))!.Side, Is.EqualTo(300));

            button.Command!.Execute(null);
            await pending!;

            Assert.That(rig.Library.Read(c => Core.Metadata.CoverArt.CoverAlbum.Read(c, id))!.Side, Is.EqualTo(1200));
            Assert.That(rig.Files.ComputeSha256(track.Path), Is.EqualTo(hash));
            Assert.That(button.IsVisible, Is.False);
            Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task PrivacySwitchDisclosesWhatCoverSearchSends()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        await rig.Services.CoverPermissionsReady;
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        var view = new ExternalServicesView(new ExternalServicesViewModel(rig.Services, runtime));
        var window = DesignTestApp.Show(view);
        try
        {
            var row = Find<SettingsRow>(view, "CoverFromSourcesSwitch");
            Assert.That(row.IsOn, Is.True);
            Assert.That(row.Description, Is.EqualTo("Исполнитель и название альбома без обложки, в YouTube Music"));
            ((Button)row.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => !row.IsOn);
            Assert.That(rig.Services.CoverFromSourcesEnabled, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task StorageCoversRowShowsCountsProgressAndIndependentSwitches()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        var small = await CoverPolicyTests.AlbumAsync(rig, album: "Small");
        CoverPolicyTests.Image(rig, $"/release/{CoverPolicyTests.Release}/front-500", CoverFixtures.Image(500));
        await rig.CoverPolicy.RefreshAsync([small]);
        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        rig.Network.Requests.Clear();
        var navigator = new Navigator();
        using var settings = new SettingsViewFixture(navigator, covers: rig.CoverPolicy, externalServices: rig.Services);
        var view = new StorageSettingsView(settings.Model);
        var window = DesignTestApp.Show(view);
        using var allowResponse = new ManualResetEventSlim();
        rig.Network.Route(FakeWeb.Path("/youtubei/v1/search"), _ =>
        {
            allowResponse.Wait(TimeSpan.FromSeconds(5));
            return FakeWeb.JsonAnswer(YouTubeCoverPolicyTests.Answer("search"));
        });
        rig.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), YouTubeCoverPolicyTests.Answer("browse"));
        CoverPolicyTests.Image(rig, "/album-art=w1200-h1200", CoverFixtures.Image(1200));
        try
        {
            var row = Find<SettingsRow>(view, "CoverStorageRow");
            var refresh = Find<Button>(view, "RefreshCovers");
            var progress = Find<ProgressIndicator>(view, "CoverRefreshProgress");
            ShellHarness.PumpUntil(() => row.Value is not null);
            Assert.That(row.Value, Is.EqualTo("Без обложки: 1 · Маленьких: 1"));
            Assert.That(refresh, Is.SameAs(row.FocusTarget));
            Assert.That(refresh.IsEnabled, Is.True);

            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => progress.IsVisible);
            Assert.That(refresh.IsEnabled, Is.False);
            Assert.That(refresh.Opacity, Is.EqualTo(1));
            allowResponse.Set();
            ShellHarness.PumpUntil(() => row.Value == "Без обложки: 0 · Маленьких: 1");
            Assert.That(progress.IsVisible, Is.False);
            Assert.That(rig.Network.CoverArtCalls, Is.Zero);
            Assert.That(refresh.IsEnabled, Is.True);

            await rig.Services.SetCoverFromSourcesAsync(false);
            ShellHarness.PumpUntil(() => row.Description == "Включите источники обложек в „Внешних сервисах“");
            Assert.That(refresh.IsEnabled, Is.True);
            Assert.That(refresh.Opacity, Is.EqualTo(1));
            var label = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("row-action-label"));
            Assert.That(label.Text, Is.EqualTo("Внешние сервисы"));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(navigator.Target, Is.TypeOf<SettingsExternalServicesRef>());
            Assert.That(progress.IsVisible, Is.False);
        }
        finally
        {
            allowResponse.Set();
            window.Close();
        }
    }

    private sealed class Navigator : INavigator
    {
        internal NavRef? Target { get; private set; }

        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target)
        {
            Target = target;
            return true;
        }
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
}
