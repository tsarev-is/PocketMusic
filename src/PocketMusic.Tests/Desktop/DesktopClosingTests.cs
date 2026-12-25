using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Composition;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Platform;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Shell;
using PocketMusic.Player;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The end of the desktop client: one service that cannot be closed leaves all the others open.
/// </summary>
public sealed class DesktopClosingTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("pm-closing-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [AvaloniaTest]
    public async Task TheTray_IsClosedByTheWindow_AndOnceMoreWithTheServicesOnAnotherThread()
    {
        var playback = new CoordinatorPlayback(1);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        var settings = new FileSettings(Path.Combine(_folder, "settings.json"));
        var tray = new Tray(session, new DesktopLanguage(settings, "en"),
            new WindowBehavior(settings, NullLogger<WindowBehavior>.Instance, _folder, "/opt/app"), NullLogger<Tray>.Instance);
        tray.Show(() => { }, () => { });
        Assert.That(TrayIcon.GetIcons(Application.Current!), Has.Count.EqualTo(1));

        tray.Dispose();
        Assert.That(TrayIcon.GetIcons(Application.Current!), Is.Null);
        await Task.Run(tray.Dispose);
    }

    [Test]
    public async Task TheLog_HidesSecrets_AlsoAfterTheServicesAreClosed()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddPocketMusic(new AppFolders(_folder, _folder, _folder));
        services.AddSingleton(new SecretStore(Path.Combine(_folder, "secrets"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance));
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISecretStore>().Save("hunter-of-tunes");
        var privacy = provider.GetRequiredService<DiagnosticPrivacy>();
        Assert.That(privacy.ForLog("signed in with hunter-of-tunes"), Does.Not.Contain("hunter"));

        await provider.DisposeAsync();
        Assert.That(privacy.ForLog("closed with hunter-of-tunes"), Does.StartWith("closed with").And.Not.Contain("hunter"));
    }
}
