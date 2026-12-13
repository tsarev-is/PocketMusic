using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.WishlistRecheck;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// «Загрузки» and «Желаемое» in English and in Russian at the font scale of 200 %.
/// </summary>
public sealed class DownloadsLanguageTests
{
    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task DownloadsAndWishlistSpeakTheLanguageOfTheInterface(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var rig = await RecheckRig.CreateAsync(on: false);
        await rig.WishAsync("Кукушка");
        await rig.H.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Группа крови")));
        var recheck = new WishlistRecheckViewModel(rig.Service, rig.Time, NullLogger<WishlistRecheckViewModel>.Instance);
        DownloadsViewModel? model = null;
        await using var shell = ShellHarness.Create(fontScale: 2, configureRoots: (h, roots) =>
        {
            model = new DownloadsViewModel(rig.H.Coordinator, h.Navigator, h.Settings, rig.Library.Storage, announcer: h.Announcer, time: rig.Time,
                wishlistStore: rig.Wishlist, wishlistDownloads: rig.Wishes, recheck: recheck);
            DownloadsPages.Root(roots, model);
        });
        try
        {
            shell.Click("TabButton.Downloads");
            await model!.RefreshAsync();
            Settle(shell);
            Assert.That(Texts(shell), Does.Contain(Text("Downloads.Downloads", language)).And.Contain(Text("Downloads.Wishlist", language))
                .And.Contain(Text("Downloads.SectionWaiting", language)).And.Contain(Text("Downloads.Queued", language)));

            shell.Click("SegmentWishlist");
            Settle(shell);
            var wishlist = Texts(shell);
            Assert.Multiple(() =>
            {
                Assert.That(wishlist, Does.Contain(Text("Recheck.Switch", language)).And.Contain(Text("Wishlist.FindAll", language)));
                Assert.That(wishlist, Has.Some.Contains(Text("Wishlist.NotSearched", language)));
            });
        }
        finally
        {
            model?.Dispose();
        }

        if (language == "en")
        {
            foreach (var key in new[] { "Downloads.Wishlist", "Downloads.SectionWaiting", "Downloads.Queued", "Recheck.Switch", "Wishlist.FindAll" })
                Assert.That(Text(key, "en"), Is.Not.EqualTo(Text(key, "ru")), key);
        }
    }

    private static string Text(string key, string language) =>
        Strings.ResourceManager.GetString(key, language == "ru" ? TestLanguage.Russian : TestLanguage.English)!;

    private static List<string> Texts(ShellHarness shell)
    {
        var visible = shell.View.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible).ToList();
        return visible.OfType<TextBlock>().Select(text => text.Text ?? "")
            .Concat(visible.Select(control => AutomationProperties.GetName(control) ?? "")).Where(text => text.Length > 0).ToList();
    }

    private static void Settle(ShellHarness shell)
    {
        shell.View.FinishTransitions();
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        shell.Pump();
    }
}
