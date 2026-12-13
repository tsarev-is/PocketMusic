using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform;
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
    public void LicenseCatalogCoversThePinnedExtractorArchivesAndTheirComponents()
    {
        var archiveVersion = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AAR"] = "ExtractorAarVersion",
            ["Zipapp"] = "ExtractorYtDlpVersion",
        };
        var manifest = XDocument.Load(RepositoryPaths.File("build", "extractor.lock")).Root!;
        var versions = manifest.Element("PropertyGroup")!;
        var components = manifest.Descendants("ExtractorLicense").ToDictionary(element => (string)element.Attribute("Include")!);
        var entries = LicenseViews.Entries().ToDictionary(entry => entry.Name);
        Assert.That(components.Values.Select(component => (string)component.Attribute("Archive")!).Distinct(),
            Is.EquivalentTo(archiveVersion.Keys));
        Assert.That(components["youtubedl-android"].Attribute("Version")!.Value, Is.EqualTo("$(ExtractorAarVersion)"));
        Assert.That(components["yt-dlp"].Attribute("Version")!.Value, Is.EqualTo("$(ExtractorYtDlpVersion)"));

        foreach (var (name, component) in components)
        {
            Assert.That(entries.TryGetValue(name, out var entry), Is.True, name);
            var property = archiveVersion[(string)component.Attribute("Archive")!];
            var version = ((string)component.Attribute("Version")!).Replace($"$({property})", versions.Element(property)!.Value,
                StringComparison.Ordinal);
            Assert.That(entry!.Version, Is.EqualTo(version), name);
            Assert.That(entry.Spdx, Is.EqualTo(component.Attribute("Spdx")!.Value), name);
            Assert.That(entry.Resource, Does.StartWith("Licenses/"), name);
            var uri = new Uri($"avares://PocketMusic/Assets/{entry.Resource}");
            Assert.That(AssetLoader.Exists(uri), Is.True, name);
            using var reader = new StreamReader(AssetLoader.Open(uri));
            Assert.That(reader.ReadToEnd().Trim(), Is.Not.Empty, name);
        }
    }

    [AvaloniaTest]
    public async Task OpeningALicenseInTheHomeStackShowsTheBundledText()
    {
        await using var shell = ShellHarness.Create();
        using var fixture = new SettingsViewFixture(shell.Navigator);
        using var services = Register(shell, fixture, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var about = Open<AboutSettingsView>(shell, "Дополнительно", "О приложении");
        shell.Click((Button)Row(about, "Лицензии").FocusTarget);
        shell.Click((Button)Row(shell.Shell.SelectedTab.Stack.Top.View!, "Inter").FocusTarget);

        var text = shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text);
        Assert.That(text.Any(value => value?.Contains("SIL OPEN FONT LICENSE", StringComparison.Ordinal) == true), Is.True);
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<SettingsLicensesRef>());
    }
}
