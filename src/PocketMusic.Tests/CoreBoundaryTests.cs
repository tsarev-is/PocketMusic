using System.Reflection;
using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// PocketMusic.Core stays free of Avalonia and Android so that its logic is testable on a PC.
/// </summary>
[Category("Smoke")]
public sealed class CoreBoundaryTests
{
    private static readonly string[] ForbiddenPrefixes = ["Avalonia", "Mono.Android", "Java.Interop", "Xamarin."];

    [Test]
    public void Assembly_DoesNotReferencePlatformAssemblies()
    {
        var references = Assembly.Load("PocketMusic.Core").GetReferencedAssemblies().Select(a => a.Name!);

        Assert.That(references.Where(IsForbidden), Is.Empty);
    }

    [Test]
    public void Project_TargetsPlainNet10WithoutPlatformPackages()
    {
        var project = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Core", "PocketMusic.Core.csproj"));
        var packages = project.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? "");
        var projects = project.Descendants("ProjectReference").Select(e => Path.GetFileNameWithoutExtension((string?)e.Attribute("Include") ?? ""));

        Assert.Multiple(() =>
        {
            Assert.That(project.Descendants("TargetFramework").Single().Value, Is.EqualTo("net10.0"));
            Assert.That(packages.Where(IsForbidden), Is.Empty);
            Assert.That(projects, Is.Empty, "Core must not reference other PocketMusic projects.");
        });
    }

    private static bool IsForbidden(string name)
    {
        return ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
