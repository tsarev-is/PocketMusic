using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// The API levels and permissions the Android project declares.
/// </summary>
[Category("Smoke")]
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
    public void Manifest_DeclaresTheInterfaceLanguages()
    {
        var application = Manifest().Root!.Element("application")!;
        Assert.That(application.Attribute(Android + "localeConfig")?.Value, Is.EqualTo("@xml/locales_config"));
        var config = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "Resources", "xml", "locales_config.xml"));
        var locales = config.Root!.Elements("locale").Select(e => e.Attribute(Android + "name")?.Value);
        Assert.That(config.Root.Name.LocalName, Is.EqualTo("locale-config"));
        Assert.That(locales, Is.EquivalentTo(PocketMusic.Core.Text.UiLanguage.All));
    }

    [Test]
    public void TargetLevel_IsExplicit36()
    {
        Assert.That(UsesSdk().Attribute(Android + "targetSdkVersion")?.Value, Is.EqualTo("36"));
    }

    [Test]
    public void Manifest_AsksTheOwnerForEveryInstallationOfAnUpdate()
    {
        var permissions = Manifest().Root!.Elements().Where(e => e.Name.LocalName.StartsWith("uses-permission"))
            .Select(e => e.Attribute(Android + "name")?.Value);

        Assert.That(permissions, Does.Contain("android.permission.REQUEST_INSTALL_PACKAGES"), "the update of the app from its releases");
        Assert.That(permissions, Does.Not.Contain("android.permission.INSTALL_PACKAGES").And.Not.Contain("android.permission.UPDATE_PACKAGES_WITHOUT_USER_ACTION"));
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
    public void TheCamera_IsAskedForOnlyByTheScannerOfTheSync_AndNoPhoneNeedsOne()
    {
        var root = Manifest().Root!;
        Assert.That(root.Elements("uses-permission").Select(e => e.Attribute(Android + "name")!.Value), Does.Contain("android.permission.CAMERA"));
        Assert.That(root.Elements("uses-feature").Where(e => e.Attribute(Android + "name")!.Value.StartsWith("android.hardware.camera", StringComparison.Ordinal))
            .Select(e => e.Attribute(Android + "required")?.Value), Is.EqualTo(new[] { "false", "false" }));
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Sync", "SyncScanActivity.cs"));
        Assert.That(source, Does.Contain("RequestPermissions([Manifest.Permission.Camera]").And.Contain("Exported = false"));
    }

    [Test]
    public void CarMode_RequestsOnlyBluetoothConnect()
    {
        var permissions = Manifest().Root!.Elements("uses-permission")
            .Select(e => e.Attribute(Android + "name")!.Value).Where(name => name.Contains("BLUETOOTH"));
        Assert.That(permissions, Is.EqualTo(new[] { "android.permission.BLUETOOTH_CONNECT" }));
        var source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Playback", "AndroidCarAccess.cs"));
        Assert.That(source, Does.Contain(".RequestPermissions([Manifest.Permission.BluetoothConnect]"));
    }

    [Test]
    public void VoiceSearch_AsksForTheMicrophoneOnlyWhenTheButtonIsTouched()
    {
        // RequestPermissions is called for the microphone in one place, the speech port, which only a touch of the microphone reaches.
        var android = Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Android"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains(".RequestPermissions(", StringComparison.Ordinal)).Select(Path.GetFileName).Order().ToList();
        Assert.That(android, Is.EqualTo(new[] { "AndroidBackgroundWork.cs", "AndroidCarAccess.cs", "AndroidPhoneMusic.cs", "AndroidSpeechInput.cs", "SyncScanActivity.cs" }));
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
    public void TheWorker_HasAProcessOfItsOwn_AndStartsNothingOfTheApp()
    {
        var root = RepositoryPaths.File("src", "PocketMusic.Android");
        var service = File.ReadAllText(Path.Combine(root, "Worker", "WorkerService.cs"));
        var application = File.ReadAllText(Path.Combine(root, "MainApplication.cs"));
        var onCreate = application[application.IndexOf("public override void OnCreate()", StringComparison.Ordinal)..];
        var beforeTheWorkerLeaves = onCreate[..onCreate.IndexOf("return;", StringComparison.Ordinal)];

        Assert.Multiple(() =>
        {
            Assert.That(service, Does.Contain("ProcessSuffix = \":worker\"").And.Contain("Process = ProcessSuffix, Exported = false"));
            Assert.That(beforeTheWorkerLeaves, Does.Contain("if (IsWorker)").And.Not.Contain("App.").And.Not.Contain("Services").And.Not.Contain("base."));
            Assert.That(File.ReadAllText(Path.Combine(root, "Diagnostics", "AndroidProcessExits.cs")), Does.Contain("WorkerService.ProcessSuffix"),
                "the end of the worker is no end of the app");
        });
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
    public void HomeWidgetUsesResponsiveLayoutsWithoutPeriodicUpdates()
    {
        var receiver = Application().Elements("receiver").Single(e =>
            (string?)e.Attribute(Android + "name") == "com.pocketmusic.widget.PlaybackWidgetProvider");
        var metadata = receiver.Elements("meta-data").Single(e =>
            (string?)e.Attribute(Android + "name") == "android.appwidget.provider");
        var info = Resource("xml", "playback_widget_info");
        Assert.Multiple(() =>
        {
            Assert.That((string?)receiver.Attribute(Android + "exported"), Is.EqualTo("true"));
            Assert.That((string?)receiver.Attribute(Android + "label"), Is.EqualTo("@string/widget_name"));
            Assert.That(receiver.Descendants("action").Select(e => (string?)e.Attribute(Android + "name")),
                Is.EqualTo(new[] { "android.appwidget.action.APPWIDGET_UPDATE" }));
            Assert.That((string?)metadata.Attribute(Android + "resource"), Is.EqualTo("@xml/playback_widget_info"));
            Assert.That((string?)info.Attribute(Android + "widgetCategory"), Is.EqualTo("home_screen"));
            Assert.That((string?)info.Attribute(Android + "updatePeriodMillis"), Is.EqualTo("0"));
            Assert.That((string?)info.Attribute(Android + "targetCellWidth"), Is.EqualTo("4"));
            Assert.That((string?)info.Attribute(Android + "targetCellHeight"), Is.EqualTo("1"));
            Assert.That((string?)info.Attribute(Android + "resizeMode"), Is.EqualTo("horizontal|vertical"));
            Assert.That((string?)info.Attribute(Android + "previewLayout"), Is.EqualTo("@layout/widget_small"));
            Assert.That((string?)info.Attribute(Android + "initialLayout"), Is.EqualTo("@layout/widget_small"));
        });
    }

    [TestCase("widget_small", "48dp", false)]
    [TestCase("widget_large", "match_parent", true)]
    public void HomeWidgetShowsTheTrackAndDescribesEveryButton(string layout, string artHeight, bool heart)
    {
        var view = Resource("layout", layout);
        var strings = Resource("values-ru", "strings").Elements("string").ToDictionary(e => "@string/" + e.Attribute("name")!.Value, e => e.Value);
        var english = Resource("values", "strings").Elements("string").ToDictionary(e => "@string/" + e.Attribute("name")!.Value, e => e.Value);
        var buttons = view.Descendants("ImageButton").ToArray();
        var expected = new List<string> { "Предыдущий трек", "Играть", "Следующий трек" };
        var expectedEnglish = new List<string> { "Previous track", "Play", "Next track" };
        if (heart)
        {
            expected.Insert(0, "Добавить в любимое");
            expectedEnglish.Insert(0, "Add to Liked");
        }

        Assert.Multiple(() =>
        {
            Assert.That(strings["@string/widget_name"], Is.EqualTo("Pocket Music"));
            Assert.That(english["@string/widget_name"], Is.EqualTo("Pocket Music"));
            Assert.That(strings["@string/widget_empty"], Is.EqualTo("Нажмите, чтобы выбрать музыку"));
            Assert.That(english["@string/widget_empty"], Is.EqualTo("Tap to choose music"));
            Assert.That(strings["@string/widget_pause"], Is.EqualTo("Пауза"));
            Assert.That(strings["@string/widget_unlike"], Is.EqualTo("Убрать из любимого"));
            Assert.That(buttons.Select(b => strings[(string)b.Attribute(Android + "contentDescription")!]), Is.EqualTo(expected));
            Assert.That(buttons.Select(b => english[(string)b.Attribute(Android + "contentDescription")!]), Is.EqualTo(expectedEnglish));
            Assert.That(view.Descendants("TextView").Select(t => (string?)t.Attribute(Android + "id")),
                Is.EqualTo(new[] { "@+id/widget_title", "@+id/widget_artist" }));
            Assert.That((string?)view.Descendants("ImageView").Single().Attribute(Android + "layout_height"), Is.EqualTo(artHeight));
            Assert.That(view.Descendants("ProgressBar"), Is.Empty);
            Assert.That((string?)view.Attribute(Android + "background"), Is.EqualTo("@drawable/widget_background"));
        });
    }

    [Test]
    public void LargeWidgetFitsTheWholeCoverAndReservesOneRowForTransport()
    {
        var layout = Resource("layout", "widget_large");
        var cover = layout.Descendants("ImageView").Single();
        var transport = layout.Descendants("ImageButton").Single(e => (string?)e.Attribute(Android + "id") == "@+id/widget_play").Parent!;
        Assert.Multiple(() =>
        {
            Assert.That((string?)cover.Attribute(Android + "layout_width"), Is.EqualTo("wrap_content"));
            Assert.That((string?)cover.Attribute(Android + "adjustViewBounds"), Is.EqualTo("true"));
            Assert.That((string?)cover.Attribute(Android + "maxWidth"), Is.EqualTo("180dp"));
            Assert.That((string?)cover.Attribute(Android + "scaleType"), Is.EqualTo("fitCenter"));
            Assert.That(transport.Elements("ImageButton").Select(e => (string?)e.Attribute(Android + "id")),
                Is.EqualTo(new[] { "@+id/widget_previous", "@+id/widget_play", "@+id/widget_next" }));
        });
    }

    [Test]
    public void WidgetSkipsUseAPrivateControllerBindingAndLeaveTheServiceRunning()
    {
        var root = RepositoryPaths.File("src", "PocketMusic.Android");
        var receiver = File.ReadAllText(Path.Combine(root, "Widget", "PlaybackWidgetProvider.cs"));
        var renderer = File.ReadAllText(Path.Combine(root, "Widget", "WidgetRenderer.cs"));
        var controller = File.ReadAllText(Path.Combine(root, "Playback", "MediaControllerPlaybackService.cs"));
        var service = File.ReadAllText(Path.Combine(root, "Playback", "PlaybackService.cs"));
        Assert.Multiple(() =>
        {
            Assert.That(receiver, Does.Contain("WidgetActionReceiver\", Exported = false").And.Contain("SkipFromWidgetAsync("));
            Assert.That(renderer, Does.Contain("typeof(WidgetActionReceiver)").And.Not.Contain("PendingIntent.GetService("));
            Assert.That(controller, Does.Contain("InvokeOnApplicationThreadAsync(BuildControllerOnLooper)").And.Contain("MediaController.ReleaseFuture(connection)"));
            Assert.That(service, Does.Contain("case PlaybackSessionCommand.WidgetNext:").And.Contain("case PlaybackSessionCommand.WidgetPrevious:").And.Not.Contain("StopSelfResult("));
        });
    }

    [Test]
    public void WidgetIntentsAreBuiltAgainAtEveryStartOfTheProcessAndPlayStartsTheServiceItself()
    {
        // A force stop cancels the PendingIntents of the widget: any start of the process draws them anew.
        var root = RepositoryPaths.File("src", "PocketMusic.Android");
        var application = File.ReadAllText(Path.Combine(root, "MainApplication.cs"));
        var receivers = File.ReadAllText(Path.Combine(root, "Widget", "PlaybackWidgetProvider.cs"));
        var renderer = File.ReadAllText(Path.Combine(root, "Widget", "WidgetRenderer.cs"));
        var onCreate = application[application.IndexOf("public override void OnCreate()", StringComparison.Ordinal)..];
        var start = application[application.IndexOf("private static async Task StartLibraryAsync(", StringComparison.Ordinal)..];
        var redraw = application[application.IndexOf("private static async Task RedrawWidgetAsync(", StringComparison.Ordinal)..];
        var playPause = renderer[renderer.IndexOf("private PendingIntent? PlayPause()", StringComparison.Ordinal)..];
        var service = File.ReadAllText(Path.Combine(root, "Playback", "PlaybackService.cs"));
        string Body(string signature)
        {
            var body = service[service.IndexOf(signature, StringComparison.Ordinal)..];
            return body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
        }
        var permissions = Manifest().Root!.Elements("uses-permission").Select(e => (string?)e.Attribute(Android + "name"));
        Assert.Multiple(() =>
        {
            Assert.That(onCreate[..onCreate.IndexOf("CustomizeAppBuilder", StringComparison.Ordinal)], Does.Contain("await StartLibraryAsync(Services)"));
            Assert.That(start[..start.IndexOf("\n    }", StringComparison.Ordinal)], Does.Contain("_ = RedrawWidgetAsync(services, logger);"));
            Assert.That(redraw[..redraw.IndexOf("catch (Exception", StringComparison.Ordinal)],
                Does.Contain("LibraryDbWriter>().Ready").And.Contain("Widget.WidgetRenderer>().Updates.RefreshAsync()"));
            Assert.That(receivers, Does.Contain("WidgetRestartReceiver\", Exported = false")
                .And.Contain("[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]"));
            Assert.That(permissions, Does.Contain("android.permission.RECEIVE_BOOT_COMPLETED"));
            Assert.That(playPause[..playPause.IndexOf("\n    }", StringComparison.Ordinal)], Does.Contain("typeof(Playback.PlaybackService)")
                .And.Contain(".SetAction(Playback.PlaybackService.WidgetPlayAction)")
                .And.Contain("PendingIntent.GetForegroundService(_context, Resource.Id.widget_play, intent, Flags)"));
            Assert.That(renderer, Does.Not.Contain("MediaButtonReceiver"), "no receiver between ▶ and the service");

            // The service holds the foreground before anything else and passes the press on as a media button; a queue that cannot
            // be resumed lets the foreground go, stops the service and draws the widget again.
            var command = Body("public override StartCommandResult OnStartCommand(");
            Assert.That(command.IndexOf("PromoteForWidget();", StringComparison.Ordinal), Is.GreaterThan(0)
                .And.LessThan(command.IndexOf("return base.OnStartCommand(press, flags, startId);", StringComparison.Ordinal)));
            Assert.That(command, Does.Contain("SetAction(Intent.ActionMediaButton)").And.Contain("Keycode.MediaPlayPause")
                .And.Contain("_handler.PostDelayed(_widgetStartCheck"));
            Assert.That(Body("private void PromoteForWidget()"), Does.Contain("DefaultMediaNotificationProvider.DefaultNotificationId")
                .And.Contain("NotificationForegroundService.Deferred").And.Contain("ForegroundService.TypeMediaPlayback"));
            Assert.That(Body("private void EndWidgetStart(bool resumed)"), Does.Contain("StopForeground(StopForegroundFlags.Remove);")
                .And.Contain("StopSelf(startId);").And.Contain("_widget.Updates.RefreshAsync()"));
            Assert.That(Body("internal Task<MediaSession.MediaItemsWithStartPosition> ResumeAsync("),
                Does.Contain("Post(() => EndWidgetStart(resumed: false));"));
        });
    }

    [Test]
    public void HomeWidgetUsesSystemCornersAndBothPalettes()
    {
        var corners = Resource("drawable", "widget_background").Element("corners")!;
        Assert.That((string?)corners.Attribute(Android + "radius"), Is.EqualTo("@android:dimen/system_app_widget_background_radius"));
        foreach (var values in new[] { "values", "values-night" })
        {
            var colors = Resource(values, "colors").Elements("color").ToDictionary(e => e.Attribute("name")!.Value, e => e.Value);
            Assert.That(colors["widget_surface"], Is.EqualTo(values == "values" ? "#F4F5F7" : "#14161B"));
            Assert.That(colors["widget_primary"], Is.EqualTo(values == "values" ? "#111318" : "#F2F3F5"));
            Assert.That(colors["widget_secondary"], Is.EqualTo(values == "values" ? "#4A5160" : "#A9AFBA"));
        }
    }

    private static XElement Resource(string folder, string name) =>
        XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "Resources", folder, name + ".xml")).Root!;

    [Test]
    public void Manifest_KeepsAllowBackupOff()
    {
        Assert.That(Application().Attribute(Android + "allowBackup")?.Value, Is.EqualTo("false"));
    }

    [Test]
    public void PlainHttp_IsAllowedBySystemForTheStationsAndTheConfigIsReferenced()
    {
        var config = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "Resources", "xml", "network_security_config.xml"));

        Assert.Multiple(() =>
        {
            Assert.That(Application().Attribute(Android + "networkSecurityConfig")?.Value, Is.EqualTo("@xml/network_security_config"));
            Assert.That(config.Root!.Element("base-config")?.Attribute("cleartextTrafficPermitted")?.Value, Is.EqualTo("true"));
            Assert.That(config.Root.Elements().Select(e => e.Name.LocalName), Is.EqualTo(new[] { "base-config" }),
                "no domain gets rules of its own: the outbound boundary decides which request may use http");
        });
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
