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
using PocketMusic.Tests.Library;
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

    [Test]
    public async Task TheStart_StopsWithTheApp_WithoutAWord_AndTheCloseWaitsForItsWork()
    {
        var log = new TestLog();
        using var lifetime = new CancellationTokenSource();
        var steps = new StartSteps(log.For<StartSteps>(), lifetime.Token);
        var scan = new TaskCompletionSource();
        var end = new TaskCompletionSource();
        var done = new List<string>();
        steps.Beside("the start", async () =>
        {
            await steps.RunAsync("a step that fails", Task () => throw new IOException("no space"));
            steps.Beside("work that ends by itself", async () =>
            {
                await end.Task;
                done.Add("work");
            });
            await steps.RunAsync("the end of the scan", () => scan.Task.WaitAsync(steps.Token));
            await steps.RunAsync("the maintenance", () => done.Add("maintenance"));
        });
        Assert.That(log.Entries.Single().Message, Does.Contain("a step that fails"), "it does not hold the others");

        lifetime.Cancel();
        var over = steps.WhenOverAsync();
        Assert.That(over.IsCompleted, Is.False);
        end.SetResult();
        await over;
        Assert.That(done, Is.EqualTo(new[] { "work" }), "nothing begins after the end of the app");
        Assert.That(log.Entries, Has.Count.EqualTo(1), "the end of the app is not a failure");

        steps.Beside("a network that came back", () =>
        {
            done.Add("too late");
            return Task.CompletedTask;
        });
        Assert.That(done, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheCloseWaitsForWork_ThatHasNotComeToItsFirstPause_AndItsClosedServicesAreNotAFailure()
    {
        var log = new TestLog();
        using var lifetime = new CancellationTokenSource();
        using var began = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var steps = new StartSteps(log.For<StartSteps>(), lifetime.Token);
        var network = Task.Run(() => steps.Beside("a network that came back", () =>
        {
            began.Set();
            release.Wait();
            throw new ObjectDisposedException("the services");
        }));
        began.Wait();

        lifetime.Cancel();
        var over = steps.WhenOverAsync();
        Assert.That(over.IsCompleted, Is.False);
        release.Set();
        await over.WaitAsync(TimeSpan.FromSeconds(10));
        await network;
        Assert.That(log.Entries, Is.Empty);
    }
}
