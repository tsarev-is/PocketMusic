using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.LibraryViews;

/// <summary>
/// Scenarios «Находки видны по мере сканирования» and «Пустая коллекция» on the rendered screen.
/// </summary>
public sealed class LibraryOverviewViewTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync(options: new ScannerOptions { BatchSize = 1 });
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [AvaloniaTest]
    public void CommittedBatches_AppearOnScreenBeforeTheScanEnds()
    {
        AudioFiles.Tagged(_library.Lib("Кино", "01.mp3"), title: "Группа крови", artist: "Кино", album: "Группа крови", trackNo: 1);
        AudioFiles.Tagged(_library.Lib("Кино", "02.mp3"), title: "Закрой за мной дверь", artist: "Кино", album: "Группа крови", trackNo: 2);
        AudioFiles.Tagged(_library.Lib("Аквариум", "01.mp3"), title: "Город золотой", artist: "Аквариум", album: "Десять стрел", trackNo: 1);
        var view = Show();
        var paused = 0;
        _library.Events.Changed += (_, change) =>
        {
            // Hold the scan after its first committed batch.
            if (change.Kind == PocketMusic.Core.Library.LibraryChangeKind.Added && Interlocked.Exchange(ref paused, 1) == 0)
            {
                _ = _library.Scanner.PauseAsync();
            }
        };

        var scan = Task.Run(() => _library.ScanAsync());
        Pump(() => view.FindControl<TextBlock>("SummaryText")!.Text == "1 трек · 1 альбом");
        var albumsMidScan = Albums(view);
        var visibleMidScan = view.FindControl<StackPanel>("ContentPanel")!.IsEffectivelyVisible;
        var emptyMidScan = view.FindControl<ContentControl>("EmptyHost")!.IsEffectivelyVisible;
        var runningMidScan = !scan.IsCompleted;
        _library.Scanner.Resume();
        Pump(() => scan.IsCompleted);
        Pump(() => view.FindControl<TextBlock>("SummaryText")!.Text == "3 трека · 2 альбома");

        Assert.Multiple(() =>
        {
            Assert.That(runningMidScan, Is.True);
            Assert.That(visibleMidScan, Is.True);
            Assert.That(emptyMidScan, Is.False);
            Assert.That(albumsMidScan, Has.Count.EqualTo(1));
            Assert.That(Albums(view), Is.EquivalentTo(new[] { "Группа крови", "Десять стрел" }));
        });
    }

    [AvaloniaTest]
    public void CompletedEmptyScan_ShowsTheEmptyState()
    {
        var view = Show();
        var emptyBefore = view.FindControl<ContentControl>("EmptyHost")!.IsEffectivelyVisible;

        var scan = Task.Run(() => _library.ScanAsync());
        Pump(() => scan.IsCompleted);
        Pump(() => view.FindControl<ContentControl>("EmptyHost")!.IsEffectivelyVisible);

        Assert.Multiple(() =>
        {
            Assert.That(emptyBefore, Is.False, "No empty state before a scan has completed.");
            var texts = view.FindControl<ContentControl>("EmptyHost")!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.That(view.FindControl<ContentControl>("EmptyHost")!.Content, Is.TypeOf<PocketMusic.DesignSystem.Controls.EmptyState>());
            Assert.That(texts, Does.Contain("Библиотека пуста"));
            Assert.That(texts, Has.Some.Contains("Music/\u2060PocketMusic/Library"));
            Assert.That(view.FindControl<StackPanel>("ContentPanel")!.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void AlbumCover_IsShownAndComesBackAfterTheThumbnailCacheIsCleared()
    {
        AudioFiles.Tagged(_library.Lib("Кино", "01.mp3"), title: "Группа крови", artist: "Кино", album: "Группа крови", trackNo: 1);
        AudioFiles.Copy("cover-red.jpg", _library.Lib("Кино", "cover.jpg"));
        AudioFiles.Tagged(_library.Lib("Без обложки", "01.mp3"), title: "Песня", artist: "Б", album: "Без обложки", trackNo: 1);
        var view = Show();
        var scan = Task.Run(() => _library.ScanAsync());
        Pump(() => scan.IsCompleted && Covers(view).Count(c => c is not null) == 1);
        var firstShown = Covers(view).Count(c => c is not null);

        Directory.Delete(Path.Combine(_library.Root, "cache", "thumbnails"), recursive: true);
        var rendersBefore = _library.Renderer.Calls;
        var refresh = ((LibraryOverviewViewModel)view.DataContext!).RefreshAsync();
        Pump(() => refresh.IsCompleted && Covers(view).Count(c => c is not null) == 1);

        Assert.Multiple(() =>
        {
            Assert.That(firstShown, Is.EqualTo(1), "The album without a cover keeps the placeholder.");
            Assert.That(Covers(view).Count(c => c is not null), Is.EqualTo(1));
            Assert.That(_library.Renderer.Calls, Is.GreaterThan(rendersBefore), "The cleared thumbnail is rendered again from its source.");
        });
    }

    private static List<Avalonia.Media.IImage?> Covers(LibraryOverviewView view)
    {
        return view.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.Artwork>().Select(a => a.Source).ToList();
    }

    private LibraryOverviewView Show()
    {
        var viewModel = new LibraryOverviewViewModel(_library.Queries, _library.Events, _library.Progress, _library.Thumbnails, NullLogger<LibraryOverviewViewModel>.Instance);
        var view = new LibraryOverviewView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return view;
    }

    private static List<string> Albums(LibraryOverviewView view)
    {
        return view.FindControl<ItemsControl>("AlbumList")!.Items.Cast<OverviewAlbum>().Select(a => a.Title).ToList();
    }

    private static void Pump(Func<bool> condition)
    {
        // The condition is looked at right after the jobs ran and nothing runs between that look and the return: the screen rebuilds
        // its albums (without covers) on every refresh, so a condition seen true can be undone by the next job.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("The screen did not reach the expected state in time.");
            }

            Thread.Sleep(5);
        }
    }
}
