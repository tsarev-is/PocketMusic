using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// No app data goes to the cloud backup or to another phone through the system transfer.
/// </summary>
[Category("Smoke")]
public sealed class DataExtractionRulesTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    private static readonly string[] Domains =
    [
        "root", "file", "database", "sharedpref", "external",
        "device_root", "device_file", "device_database", "device_sharedpref",
    ];

    [TestCase("cloud-backup")]
    [TestCase("device-transfer")]
    public void Section_ExcludesEveryDomain(string section)
    {
        var rules = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "Resources", "xml", "data_extraction_rules.xml"));
        var element = rules.Root!.Element(section);
        Assert.That(element, Is.Not.Null, $"<{section}> is missing.");

        Assert.Multiple(() =>
        {
            Assert.That(element!.Elements("include"), Is.Empty, $"<{section}> must not include anything.");
            foreach (var domain in Domains)
            {
                Assert.That(
                    element.Elements("exclude").Any(e => e.Attribute("domain")?.Value == domain && e.Attribute("path")?.Value == "."),
                    Is.True,
                    $"<{section}> does not exclude the domain '{domain}'.");
            }
        });
    }

    [Test]
    public void Manifest_ReferencesTheRulesFile()
    {
        var manifest = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "AndroidManifest.xml"));
        var application = manifest.Root!.Element("application")!;

        Assert.That(application.Attribute(Android + "dataExtractionRules")?.Value, Is.EqualTo("@xml/data_extraction_rules"));
    }
}
