using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Platform;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.LibraryViews;

/// <summary>
/// Scenarios «Полоска "Сканирование"»: visible only while reading, no layout shift, two announcements per scan.
/// </summary>
public sealed class ScanStatusStripViewTests
{
    private FakeTimeProvider _time = null!;
    private ScanProgressReporter _progress = null!;
    private RecordingAnnouncer _announcer = null!;
    private TempLibrary _library = null!;
    private LibraryOverviewViewModel _overview = null!;
    private ShellViewModel _shell = null!;
    private ShellView _root = null!;
    private Window _window = null!;

    [SetUp]
    public async Task Create()
    {
        _time = new FakeTimeProvider();
        _progress = new ScanProgressReporter(_time);
        _announcer = new RecordingAnnouncer();
        _library = await TempLibrary.CreateAsync();
        var gate = new AccessGateViewModel(_library.Storage, new ReadyStatus(), _library.AppState, NullLogger<AccessGateViewModel>.Instance);
        await gate.Initialization;
        Dispatcher.UIThread.RunJobs();

        // The synthetic scan drives the strip without starting a library refresh on scan completion.
        _overview = new LibraryOverviewViewModel(_library.Queries, _library.Events, _library.Progress, _library.Thumbnails,
            NullLogger<LibraryOverviewViewModel>.Instance);
        _shell = ShellSupport.Model(new ScanStatusStripViewModel(_progress, _announcer), gate, _overview);
        _root = new ShellView { DataContext = _shell };
        _window = DesignTestApp.Show(_root, width: 400);
        Dispatcher.UIThread.RunJobs();
    }

    [TearDown]
    public async Task Dispose()
    {
        _window.Close();
        _shell.Dispose();
        _shell.AccessGate.Dispose();
        _shell.ScanStatus.Dispose();
        _overview.Dispose();
        await _library.DisposeAsync();
    }

    [AvaloniaTest]
    public void Strip_VisibleOnlyWhileReading_WithNoBreakSpacesInNumbers()
    {
        var strip = _root.FindControl<ScanStatusStripView>("ScanStatus")!;
        var text = strip.FindControl<TextBlock>("StripText")!;

        _progress.Report(new ScanProgressState(ScanPhase.Checking, 0, 5000, true));
        Dispatcher.UIThread.RunJobs();
        var visibleWhileChecking = text.IsEffectivelyVisible;

        _progress.Report(new ScanProgressState(ScanPhase.Reading, 1240, 5000, true));
        Dispatcher.UIThread.RunJobs();
        var visibleWhileReading = text.IsEffectivelyVisible;
        var shown = text.Text;

        _progress.Report(new ScanProgressState(ScanPhase.Hashing, 0, 5000, true));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(visibleWhileChecking, Is.False);
            Assert.That(visibleWhileReading, Is.True);
            Assert.That(shown, Is.EqualTo("Сканирование: 1 240 из ~5 000"));
            Assert.That(text.IsEffectivelyVisible, Is.False, "Hashing runs in the background without the strip.");
            var peer = ControlAutomationPeer.CreatePeerForElement(text);
            Assert.That((peer.GetName(), peer.IsControlElement(), peer.IsContentElement()), Is.EqualTo((string.Empty, false, false)), "TalkBack does not read every count.");
        });
    }

    [AvaloniaTest]
    public void StripDisappearing_DoesNotMoveTheContentBelow()
    {
        var header = _root.GetVisualDescendants().OfType<RootHeader>().First(h => h.IsEffectivelyVisible);
        var strip = _root.FindControl<ScanStatusStripView>("ScanStatus")!;
        var hiddenHeight = header.Bounds.Height;

        _progress.Report(new ScanProgressState(ScanPhase.Reading, 1, 10, true));
        Dispatcher.UIThread.RunJobs();
        var shownHeight = header.Bounds.Height;
        var title = header.Title.TranslatePoint(new Point(0, header.Title.Bounds.Height), _root)!.Value.Y;
        var stripTop = strip.TranslatePoint(default, _root)!.Value.Y;

        _progress.Complete(new ScanResult(ScanSkipReason.None, AddedTracks: 10));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(strip.Bounds.Height, Is.GreaterThan(0), "The strip's place is reserved.");
            Assert.That(stripTop, Is.GreaterThanOrEqualTo(title - .5), "The strip stands under the title of the screen.");
            Assert.That(shownHeight, Is.EqualTo(hiddenHeight));
            Assert.That(header.Bounds.Height, Is.EqualTo(shownHeight));
        });
    }

    [AvaloniaTest]
    public void Announcements_ExactlyTwoPerScan()
    {
        _progress.Report(new ScanProgressState(ScanPhase.Checking, 0, 0, true));
        for (var i = 0; i <= 500; i += 10)
        {
            _time.Advance(TimeSpan.FromMilliseconds(300));
            _progress.Report(new ScanProgressState(ScanPhase.Reading, i, 500, true));
            Dispatcher.UIThread.RunJobs();
        }

        _progress.Complete(new ScanResult(ScanSkipReason.None, AddedTracks: 500));
        Dispatcher.UIThread.RunJobs();

        Assert.That(_announcer.Messages, Is.EqualTo(new[]
        {
            "Сканирование коллекции началось",
            "Сканирование завершено, добавлено 500 треков",
        }));
    }

    [AvaloniaTest]
    public void ScanWithoutChanges_ShowsNothingAndStaysSilent()
    {
        _progress.Report(new ScanProgressState(ScanPhase.Checking, 0, 100, false));
        _progress.Complete(new ScanResult(ScanSkipReason.None));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(_root.FindControl<ScanStatusStripView>("ScanStatus")!.FindControl<TextBlock>("StripText")!.IsEffectivelyVisible, Is.False);
            Assert.That(_announcer.Messages, Is.Empty);
        });
    }

    [AvaloniaTest]
    public void InterruptedScan_ThenSuccessfulScan_AnnouncesTheSecondStartAndItsEnd()
    {
        _progress.Report(new ScanProgressState(ScanPhase.Reading, 0, 10, true));
        _progress.Complete(new ScanResult(ScanSkipReason.Interrupted));
        _progress.Report(new ScanProgressState(ScanPhase.Reading, 0, 10, true));
        _progress.Complete(new ScanResult(ScanSkipReason.None, AddedTracks: 10));
        Dispatcher.UIThread.RunJobs();

        Assert.That(_announcer.Messages, Is.EqualTo(new[]
        {
            "Сканирование коллекции началось",
            "Сканирование коллекции началось",
            "Сканирование завершено, добавлено 10 треков",
        }));
    }

    [AvaloniaTest]
    public void OneAddedTrack_IsAnnouncedInTheSingular()
    {
        _progress.Report(new ScanProgressState(ScanPhase.Reading, 0, 1, false));
        _progress.Complete(new ScanResult(ScanSkipReason.None, AddedTracks: 1));
        Dispatcher.UIThread.RunJobs();

        Assert.That(_announcer.Messages.Last(), Is.EqualTo("Сканирование завершено, добавлен 1 трек"));
    }

    private sealed class ReadyStatus : ICollectionStatus
    {
        public CollectionStatus Status => CollectionStatus.Ready;

        public event EventHandler? StatusChanged
        {
            add
            {
            }

            remove
            {
            }
        }

        public Task RetryAsync()
        {
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAnnouncer : IAccessibilityAnnouncer
    {
        public List<string> Messages { get; } = [];

        public void Announce(string message)
        {
            Messages.Add(message);
        }
    }
}
