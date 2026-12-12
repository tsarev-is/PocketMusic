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
    public void Manifest_RequestsAudioForPhoneSearch()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.READ_MEDIA_AUDIO"));
    }

    [Test]
    public void Manifest_DeclaresTheMicrophoneForVoiceSearch()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.RECORD_AUDIO"));
    }

    [Test]
    public void VoiceSearch_AsksForTheMicrophoneOnlyWhenTheButtonIsTouched()
    {
        // RequestPermissions is called for the microphone in one place, the speech port, which only a touch of the microphone
        // reaches; the other caller asks only for notifications, when the owner starts a download.
        var android = Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Android"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains(".RequestPermissions(", StringComparison.Ordinal)).Select(Path.GetFileName).Order().ToList();
        Assert.That(android, Is.EqualTo(new[] { "AndroidBackgroundWork.cs", "AndroidPhoneMusic.cs", "AndroidSpeechInput.cs" }));
        var downloads = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Downloads", "AndroidBackgroundWork.cs"));
        Assert.That(downloads, Does.Contain(".RequestPermissions([Manifest.Permission.PostNotifications]").And.Not.Contain("RecordAudio"));
        var speech = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Search", "AndroidSpeechInput.cs"));
        Assert.That(speech, Does.Contain("CreateOnDeviceSpeechRecognizer"));
        Assert.That(speech, Does.Not.Contain("CreateSpeechRecognizer("), "the cloud recogniser is never used");
        Assert.That(speech, Does.Contain("settings.Get(AskedKey)"), "the dialog is not shown again after the first answer");
        Assert.That(speech, Does.Contain("WaitAsync(cancellationToken)"), "waiting for the permission and for the language check can be cancelled");
    }

    [Test]
    public void Manifest_KeepsTheNightlyBackupJobAcrossReboots()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.RECEIVE_BOOT_COMPLETED"));
    }

    [Test]
    public void Manifest_DeclaresUserInitiatedDownloadsAndTheirNotification()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName == "uses-permission")
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.RUN_USER_INITIATED_JOBS").And.Contain("android.permission.POST_NOTIFICATIONS"));
    }

    [Test]
    public void DownloadJobService_CanBeBoundOnlyByTheSystem()
    {
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Downloads", "DownloadJobService.cs"));

        Assert.That(source, Does.Contain("[Service(").And.Contain("Permission = \"android.permission.BIND_JOB_SERVICE\""));
        Assert.That(source, Does.Contain("SetNotification(").And.Contain("return true;"), "the notification is set at once and a stop asks for a retry");
    }

    [Test]
    public void MaintenanceJobService_CanBeBoundOnlyByTheSystem()
    {
        // The service is declared by its attribute (the manifest is merged at build): it must demand BIND_JOB_SERVICE.
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Work", "MaintenanceJobService.cs"));

        Assert.That(source, Does.Contain("[Service(").And.Contain("Permission = \"android.permission.BIND_JOB_SERVICE\""));
    }

    [Test]
    public void Manifest_OffersTheMusicToAndroidAuto()
    {
        var entry = Application().Elements("meta-data").Single(e => e.Attribute(Android + "name")?.Value == "com.google.android.gms.car.application");
        Assert.That(entry.Attribute(Android + "resource")?.Value, Is.EqualTo("@xml/automotive_app_desc"));
        var description = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "Resources", "xml", "automotive_app_desc.xml"));
        Assert.That(description.Root!.Elements("uses").Select(e => e.Attribute("name")?.Value), Is.EqualTo(new[] { "media" }));
    }

    [Test]
    public void ArtworkProvider_GivesNothingWithoutAGrant()
    {
        var provider = Application().Elements("provider").Single(e => e.Attribute(Android + "authorities")?.Value == Core.Playback.Car.CarArtwork.Authority);
        Assert.Multiple(() =>
        {
            Assert.That(provider.Attribute(Android + "name")?.Value, Is.EqualTo("com.pocketmusic.playback.ArtworkProvider"));
            Assert.That(provider.Attribute(Android + "exported")?.Value, Is.EqualTo("false"));
            Assert.That(provider.Attribute(Android + "grantUriPermissions")?.Value, Is.EqualTo("true"));
        });

        // The covers are granted in one place, to Android Auto alone, and taken back with the service.
        var callback = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Playback", "LibraryCallback.cs"));
        Assert.That(callback, Does.Contain("kind == ControllerKind.AndroidAuto").And.Contain("grants.Grant(").And.Not.Contain("GrantUriPermission("));
        Assert.That(File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Playback", "PlaybackService.cs")),
            Does.Contain("GrantUriPermission(ControllerPolicy.AndroidAutoPackage").And.Contain("_grants.Close()").And.Contain("RevokeUriPermission("));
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
