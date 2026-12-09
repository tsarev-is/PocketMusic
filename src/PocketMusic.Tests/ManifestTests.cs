using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// The API levels and permissions the Android project declares.
/// </summary>
public sealed class ManifestTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    [Test]
    public void MinimumLevel_IsAndroid14InProjectAndManifest()
    {
        var project = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "PocketMusic.Android.csproj"));
        var supported = project.Descendants("SupportedOSPlatformVersion").Single().Value;

        Assert.Multiple(() =>
        {
            Assert.That(supported, Is.EqualTo("34"));
            Assert.That(UsesSdk().Attribute(Android + "minSdkVersion")?.Value, Is.EqualTo("34"));
        });
    }

    [Test]
    public void TargetLevel_IsExplicit36()
    {
        Assert.That(UsesSdk().Attribute(Android + "targetSdkVersion")?.Value, Is.EqualTo("36"));
    }

    [Test]
    public void Manifest_DoesNotRequestToInstallPackages()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName.StartsWith("uses-permission"))
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Not.Contain("android.permission.REQUEST_INSTALL_PACKAGES"));
    }

    [Test]
    public void Manifest_RequestsAllFilesAccessForTheCollection()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.MANAGE_EXTERNAL_STORAGE"));
    }

    [Test]
    public void Manifest_KeepsTheNightlyBackupJobAcrossReboots()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.RECEIVE_BOOT_COMPLETED"));
    }

    [Test]
    public void MaintenanceJobService_CanBeBoundOnlyByTheSystem()
    {
        // The service is declared by its attribute (the manifest is merged at build): it must demand BIND_JOB_SERVICE.
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Work", "MaintenanceJobService.cs"));

        Assert.That(source, Does.Contain("[Service(").And.Contain("Permission = \"android.permission.BIND_JOB_SERVICE\""));
    }

    [Test]
    public void Manifest_KeepsAllowBackupOff()
    {
        Assert.That(Application().Attribute(Android + "allowBackup")?.Value, Is.EqualTo("false"));
    }

    private static XElement UsesSdk()
    {
        return Manifest().Root!.Element("uses-sdk") ?? throw new AssertionException("AndroidManifest.xml has no <uses-sdk>.");
    }

    private static XElement Application()
    {
        return Manifest().Root!.Element("application")!;
    }

    private static XDocument Manifest()
    {
        return XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "AndroidManifest.xml"));
    }
}
