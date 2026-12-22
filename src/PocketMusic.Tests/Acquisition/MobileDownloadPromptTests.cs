using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The question about a download that «Только по Wi-Fi» holds on a mobile network.
/// </summary>
public sealed class MobileDownloadPromptTests
{
    private sealed class Scene : IAsyncDisposable
    {
        private readonly Window _window;

        private Scene(DownloadHarness downloads)
        {
            Downloads = downloads;
            Downloads.Settings.Set(DownloadCoordinator.WifiOnlyKey, "on");
            Downloads.Network.IsUnmetered = false;
            Presence.IsVisible = true;
            Sheets.Attach(Host);
            Prompt = new MobileDownloadPrompt(downloads.Coordinator, Sheets, Messages, Presence, downloads.Network, NullLogger<MobileDownloadPrompt>.Instance);
            _window = DesignTestApp.Show(Host);
        }

        public DownloadHarness Downloads { get; }
        public SheetHost Host { get; } = new() { Page = new Border() };
        public SheetPresenter Sheets { get; } = new();
        public SnackbarQueue Messages { get; } = new(new FakeTimeProvider(), new DesignBehaviorTests.Timeout());
        public AppPresence Presence { get; } = new();
        public MobileDownloadPrompt Prompt { get; }
        public bool Open => Host.Current?.Name == "MobileDownloadSheet";

        public static Scene Create() => new(Task.Run(DownloadHarness.CreateAsync).GetAwaiter().GetResult());

        public async Task<long> DownloadAsync(string id, bool automatic = false)
        {
            var job = await Downloads.Coordinator.EnqueueAsync(new(DownloadKind.Track, DownloadHarness.Item(id, "Song " + id)), automatic);
            Dispatcher.UIThread.RunJobs();
            return job;
        }

        public void Click(string name)
        {
            _window.UpdateLayout();
            Host.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            Prompt.Dispose();
            _window.Close();
            Messages.Dispose();
            await Downloads.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task ADownloadOnAMobileNetworkAsksAndStartsAfterTheAnswer()
    {
        await using var s = Scene.Create();
        var job = await s.DownloadAsync("one");
        Assert.That(s.Open, Is.True);
        var second = await s.DownloadAsync("two");

        s.Click("MobileDownloadNow");
        ShellHarness.PumpUntil(() => s.Downloads.Store.GetAsync(second).GetAwaiter().GetResult() is { WifiOnly: false });

        Assert.That(s.Open, Is.False);
        Assert.That((await s.Downloads.Store.GetAsync(job))!.WifiOnly, Is.False, "one question for both");
        Assert.That(s.Downloads.Coordinator.WifiOnly, Is.True, "the rule stays for the others");
    }

    [AvaloniaTest]
    public async Task AfterTheAnswerToWaitTheNextDownloadSaysItInALine()
    {
        await using var s = Scene.Create();
        await s.DownloadAsync("one");
        s.Click("MobileDownloadWait");
        var next = await s.DownloadAsync("two");

        Assert.That(s.Open, Is.False);
        Assert.That(s.Messages.Current!.Text, Is.EqualTo("Ждёт Wi-Fi"));
        s.Messages.Current.Action!();
        ShellHarness.PumpUntil(() => s.Downloads.Store.GetAsync(next).GetAwaiter().GetResult() is { WifiOnly: false });

        // A touch on the waiting row asks again.
        var waiting = await s.DownloadAsync("three");
        await s.Prompt.AskAsync(waiting);
        Assert.That(s.Open, Is.True);
    }

    [AvaloniaTest]
    public async Task AnActivityMadeAnewAsksAgain()
    {
        await using var s = Scene.Create();
        var first = await s.DownloadAsync("one");
        var next = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(next);
        s.Sheets.Attach(next);

        var second = await s.DownloadAsync("two");
        Assert.That(next.Current?.Name, Is.EqualTo("MobileDownloadSheet"));
        window.UpdateLayout();
        next.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MobileDownloadNow").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ShellHarness.PumpUntil(() => s.Downloads.Store.GetAsync(second).GetAwaiter().GetResult() is { WifiOnly: false });
        Assert.That((await s.Downloads.Store.GetAsync(first))!.WifiOnly, Is.True, "nobody has allowed the first one on a mobile network");
        window.Close();
    }

    [AvaloniaTest]
    public async Task AlwaysTurnsTheRuleOff()
    {
        await using var s = Scene.Create();
        var job = await s.DownloadAsync("one");
        s.Click("MobileDownloadAlways");
        ShellHarness.PumpUntil(() => !s.Downloads.Coordinator.WifiOnly && s.Downloads.Store.GetAsync(job).GetAwaiter().GetResult() is { WifiOnly: false });
    }

    [AvaloniaTest]
    public async Task NobodyIsAskedOnWifiInTheBackgroundOrForTheWorkOfTheApp()
    {
        await using var s = Scene.Create();
        await s.DownloadAsync("automatic", automatic: true);
        Assert.That(s.Open, Is.False);

        s.Presence.IsVisible = false;
        await s.DownloadAsync("background");
        Assert.That(s.Open, Is.False);

        s.Presence.IsVisible = true;
        s.Downloads.Network.IsUnmetered = true;
        await s.DownloadAsync("wifi");
        Assert.That(s.Open, Is.False);
    }

    [AvaloniaTest]
    public async Task TheQuestionGoesWhenWifiIsBack()
    {
        await using var s = Scene.Create();
        await s.DownloadAsync("one");
        Assert.That(s.Open, Is.True);

        s.Downloads.Network.IsUnmetered = true;
        s.Downloads.Network.Raise();
        Dispatcher.UIThread.RunJobs();

        Assert.That(s.Open, Is.False);
    }
}
