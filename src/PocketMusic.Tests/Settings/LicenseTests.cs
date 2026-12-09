using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Settings;

public sealed class LicenseTests
{
    [AvaloniaTest]
    public void LicenseCatalogCoversAllCentrallyVersionedAppPackages()
    {
        var path = RepositoryPaths.File("src", "Directory.Packages.props");
        var packages = XDocument.Load(path).Root!.Elements("ItemGroup").Where(group =>
            !group.Elements("PackageVersion").Any(element => (string?)element.Attribute("Include") == "NUnit"))
            .SelectMany(group => group.Elements("PackageVersion"));
        var entries = LicenseViews.Entries().ToDictionary(entry => entry.Name);
        foreach (var package in packages)
        {
            var name = (string)package.Attribute("Include")!;
            Assert.That(entries.GetValueOrDefault(name)?.Version, Is.EqualTo((string?)package.Attribute("Version")), name);
        }
        Assert.That(entries["Inter"].Spdx, Is.EqualTo("OFL-1.1"));
        Assert.That(entries["SQLite"].Spdx, Is.EqualTo("Public Domain"));
    }

    [AvaloniaTest]
    public async Task OpeningALicenseInTheHomeStackShowsTheBundledText()
    {
        await using var shell = ShellHarness.Create();
        using var fixture = new SettingsViewFixture(shell.Navigator);
        using var services = Register(shell, fixture, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        shell.Click((Button)Row(shell.Shell.SelectedTab.Stack.Top.View!, "Лицензии").FocusTarget);
        shell.Click((Button)Row(shell.Shell.SelectedTab.Stack.Top.View!, "Inter").FocusTarget);

        var text = shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text);
        Assert.That(text.Any(value => value?.Contains("SIL OPEN FONT LICENSE", StringComparison.Ordinal) == true), Is.True);
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<SettingsLicensesRef>());
    }
}
