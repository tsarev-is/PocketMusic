using System.Collections;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// A language change while the app runs: Android makes a new activity, which builds the shell and its pages again over the same
/// view models; the tab, the open album and «Сейчас играет» stay, and the texts are in the new language. The sound going on and the
/// system surfaces (notification, widget, Android Auto) are checked on a device.
/// </summary>
public sealed class ShellLanguageSwitchTests
{
    [AvaloniaTest]
    public async Task ANewActivityShowsTheSameAlbumAndNowPlayingInTheNewLanguage()
    {
        await using var harness = ShellHarness.Create();
        var shell = harness.Shell;
        shell.SelectTab(TabId.Library);
        harness.Navigator.Open(new AlbumRef(1));
        harness.StartAlbum();
        shell.OpenNowPlaying();
        harness.Pump();
        var album = shell.SelectedTab.Stack.Top;
        var pages = shell.SelectedTab.Stack.Pages.ToList();
        var albumView = album.GetOrCreateView();
        Assert.That(Interface(harness.View, TestLanguage.Russian), Is.Not.Empty, "the shell and «Сейчас играет» speak Russian before the change");

        using (TestLanguage.Use("en"))
        {
            // What MainActivity does when it is created for another language: the cached page views go, a new shell view comes.
            shell.DropPageViews();
            var view = new ShellView { DataContext = shell, Clock = harness.Playback.Clock };
            harness.Window.Content = view;
            harness.Pump();

            Assert.Multiple(() =>
            {
                Assert.That(shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
                Assert.That(shell.SelectedTab.Stack.Pages, Is.EqualTo(pages));
                Assert.That(album.Target, Is.EqualTo(new AlbumRef(1)));
                Assert.That(shell.IsNowPlayingOpen, Is.True);
                Assert.That(harness.Playback.State.Queue.Current, Is.Not.Null, "the music goes on");

                var newAlbumView = album.GetOrCreateView();
                Assert.That(newAlbumView, Is.Not.SameAs(albumView), "the album page is built again");
                Assert.That(newAlbumView.DataContext, Is.SameAs(album.ViewModel));
                Assert.That(Interface(view, TestLanguage.Russian), Is.Empty, "no Russian interface text is left in the shell or «Сейчас играет»");
                Assert.That(Interface(view, TestLanguage.English), Is.Not.Empty);
                Assert.That(AutomationProperties.GetName(Find<Button>(view, "NextButton")), Is.EqualTo(Strings.ResourceManager.GetString("Shell.Next", TestLanguage.English)));
                Assert.That(AutomationProperties.GetName(Find<Button>(view, "TabButton.Library")),
                    Does.StartWith(Strings.ResourceManager.GetString("Shell.Library", TestLanguage.English)!));
            });
        }
    }

    private static T Find<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new AssertionException($"No {name}.");

    // The texts of the page that are interface texts of one language only (not the same in the other one).
    private static List<string> Interface(Control page, CultureInfo language)
    {
        var other = language.Name == TestLanguage.Russian.Name ? TestLanguage.English : TestLanguage.Russian;
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Strings.ResourceManager.GetResourceSet(language, true, true)!)
        {
            if (entry.Value is string { Length: > 2 } text && text.IndexOf('{') < 0 &&
                Strings.ResourceManager.GetString((string)entry.Key, other) != text)
                own.Add(text);
        }

        var shown = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)
            .Concat(page.GetVisualDescendants().OfType<Control>().Select(AutomationProperties.GetName))
            .OfType<string>();
        // «Исполнитель» is also the name of the artist of the test library, shown as data.
        return shown.Where(own.Contains).Where(text => text != "Исполнитель").Distinct().ToList();
    }
}
