using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;
using PocketMusic.Resources;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.LibraryViews;

/// <summary>
/// Scenarios «Шаг первого запуска "Ваша музыка"», «Экран "Дайте доступ"» and «Папку не удалось создать».
/// </summary>
public sealed class AccessGateViewTests
{
    private TempLibrary _library = null!;
    private FakeCollectionStatus _status = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync(firstRunDone: false);
        _status = new FakeCollectionStatus();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [AvaloniaTest]
    public void FirstLaunchWithoutAccess_ShowsYourMusicWithTheAccessButton()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;

        var (view, viewModel) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Mode, Is.EqualTo(AccessGateMode.FirstRun));
            Assert.That(view.IsEffectivelyVisible, Is.True);
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Ваша музыка"));
            Assert.That(Text(view, "ExplanationText"), Is.EqualTo(Strings.LibraryFirstRunText));
            Assert.That(Button(view, "GrantAccessButton").IsEffectivelyVisible, Is.True);
            Assert.That(Button(view, "GrantAccessButton").Content, Is.EqualTo("Разрешить папку"));
            Assert.That(Button(view, "RetryButton").IsEffectivelyVisible, Is.False);
            Assert.That(IsSet(AppStateStore.AccessStepShown), Is.True);
        });
    }

    [AvaloniaTest]
    public void GateExplanationKeepsTheCollectionPathOnOneLine()
    {
        SetState(AppStateStore.AccessStepShown);
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var (view, _) = Show();
        var explanation = view.FindControl<TextBlock>("ExplanationText")!;
        var start = explanation.Text!.IndexOf("Music/", StringComparison.Ordinal);
        var end = explanation.Text.IndexOf("PocketMusic", start, StringComparison.Ordinal) + "PocketMusic".Length;

        // Vary the available width so the slash would otherwise fall at a line break.
        for (var width = 240; width <= 400; width += 4)
        {
            explanation.Measure(new Size(width, double.PositiveInfinity));
            var position = 0;
            foreach (var line in explanation.TextLayout.TextLines)
            {
                position += line.Length;
                Assert.That(position > start && position < end, Is.False, $"Path split at width {width}");
            }
        }
    }

    [AvaloniaTest]
    public void AccessButton_OpensTheSystemScreen_GrantedAccessMovesOn()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var (view, _) = Show();

        Button(view, "GrantAccessButton").Command!.Execute(null);
        _library.Storage.HasCollectionAccess = true;
        _library.Storage.RaiseChanged();
        _status.Set(CollectionStatus.Ready);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Storage.RequestCount, Is.EqualTo(1));
            Assert.That(view.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void ChoosingAnotherFolderExplainsHowToConfirmTheCollection()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var (view, _) = Show();
        Button(view, "GrantAccessButton").Command!.Execute(null);
        _library.Storage.WrongFolderSelected = true;
        _library.Storage.RaiseChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.That(Text(view, "ExplanationText"), Is.EqualTo(Strings.LibraryWrongFolder));
        Assert.That(Button(view, "GrantAccessButton").Content, Is.EqualTo("Разрешить папку"));
    }

    [AvaloniaTest]
    public void ReturnWithoutAccess_ExplainsAndKeepsTheButton()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var (view, _) = Show();

        Button(view, "GrantAccessButton").Command!.Execute(null);
        _library.Storage.RaiseChanged();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Ваша музыка"));
            Assert.That(Text(view, "ExplanationText"), Is.EqualTo("Без доступа к папке Pocket Music не видит музыку в Music/\u2060PocketMusic"));
            Assert.That(Button(view, "GrantAccessButton").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public void LaterLaunchWithoutAccess_ShowsGiveAccessScreen()
    {
        SetState(AppStateStore.AccessStepShown);
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;

        var (view, viewModel) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Mode, Is.EqualTo(AccessGateMode.Gate));
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Дайте доступ к папке"));
            Assert.That(Text(view, "ExplanationText"), Does.Contain("присланные файлы сохранятся"));
            Assert.That(Button(view, "GrantAccessButton").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public void AccessRevokedAfterFirstRun_ShowsGiveAccessScreen_ReturnWithoutAccessKeepsIt()
    {
        SetState(AppStateStore.AccessStepDone);
        _status.Status = CollectionStatus.Ready;
        var (view, _) = Show();
        var hiddenWhileReady = !view.IsEffectivelyVisible;

        _library.Storage.HasCollectionAccess = false;
        _status.Set(CollectionStatus.WaitingForAccess);
        Dispatcher.UIThread.RunJobs();
        Button(view, "GrantAccessButton").Command!.Execute(null);
        _library.Storage.RaiseChanged();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(hiddenWhileReady, Is.True);
            Assert.That(view.IsEffectivelyVisible, Is.True);
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Дайте доступ к папке"));
            Assert.That(Text(view, "ExplanationText"), Is.EqualTo(Strings.LibraryGateText));
            Assert.That(Button(view, "GrantAccessButton").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public void AccessGrantedBeforehand_StepIsSkipped()
    {
        _status.Status = CollectionStatus.Ready;

        var (view, viewModel) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Mode, Is.EqualTo(AccessGateMode.Hidden));
            Assert.That(view.IsEffectivelyVisible, Is.False);
            Assert.That(IsSet(AppStateStore.AccessStepShown), Is.False);
        });
    }

    [AvaloniaTest]
    public void FolderError_ShowsWhatToDoAndRetry()
    {
        _status.Status = CollectionStatus.FolderError;
        var (view, _) = Show();

        Button(view, "RetryButton").Command!.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(Text(view, "TitleText") + " " + Text(view, "ExplanationText"),
                Is.EqualTo("Не удалось создать папку Music/\u2060PocketMusic. Освободите место и повторите."));
            Assert.That(Button(view, "RetryButton").IsEffectivelyVisible, Is.True);
            Assert.That(Button(view, "RetryButton").Content, Is.EqualTo("Повторить"));
            Assert.That(Button(view, "GrantAccessButton").IsEffectivelyVisible, Is.False);
            Assert.That(_status.Retries, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void ScreenReader_HeadingFirstThenExplanationThenButton()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var (view, _) = Show();

        var panel = (StackPanel)view.Content!;
        var order = panel.Children.Where(c => c.IsVisible).Select(c => c.Name).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(order, Is.EqualTo(new[] { "TitleText", "ExplanationText", "GrantAccessButton" }));
            Assert.That(AutomationProperties.GetHeadingLevel(view.FindControl<TextBlock>("TitleText")!), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task ADiskThatIsNotConnected_IsNamedAsTheReason()
    {
        var before = HostFeatures.Current;
        HostFeatures.Current = new(IsPhone: false);
        try
        {
            await _library.AppState.SetAsync(AppStateStore.AccessStepDone, "1");
            _library.Storage.HasCollectionAccess = false;
            _library.Storage.FolderIsAway = true;
            _status.Status = CollectionStatus.WaitingForAccess;

            var (view, _) = Show();

            Assert.That(Text(view, "TitleText"), Is.EqualTo(Strings.LibraryGateTitleAway));
            Assert.That(Text(view, "ExplanationText"), Is.EqualTo(Strings.LibraryGateTextAway));
        }
        finally
        {
            HostFeatures.Current = before;
        }
    }

    [AvaloniaTest]
    public void GateAppearing_FocusesTheHeadingAndTakesTheCoveredContentOutOfReach()
    {
        SetState(AppStateStore.AccessStepDone);
        _status.Status = CollectionStatus.Ready;
        var gate = new AccessGateViewModel(_library.Storage, _status, _library.AppState, NullLogger<AccessGateViewModel>.Instance);
        WaitFor(gate.Initialization);
        var root = new ShellView { DataContext = ShellSupport.Model(new ScanStatusStripViewModel(_library.Progress, new SilentAnnouncer()), gate) };
        var window = new Window { Content = root, Width = 400, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var below = root.FindControl<Control>("Below")!;
        var reachableWhileReady = below.IsEffectivelyVisible;

        _library.Storage.HasCollectionAccess = false;
        _status.Set(CollectionStatus.WaitingForAccess);
        Dispatcher.UIThread.RunJobs();
        var title = root.FindControl<AccessGateView>("AccessGate")!.FindControl<TextBlock>("TitleText")!;

        Assert.Multiple(() =>
        {
            Assert.That(reachableWhileReady, Is.True);
            Assert.That(window.FocusManager?.GetFocusedElement(), Is.SameAs(title), "Focus starts on «Дайте доступ к папке».");
            Assert.That(below.IsEffectivelyVisible, Is.False);
            Assert.That(root.FindControl<ScanStatusStripView>("ScanStatus")!.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void AccessButton_LabelOnAccentMeetsContrastInBothThemes()
    {
        _library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var viewModel = new AccessGateViewModel(_library.Storage, _status, _library.AppState, NullLogger<AccessGateViewModel>.Instance);
        WaitFor(viewModel.Initialization);

        // The global accent follows the app's theme, like the phone's single window does.
        var themes = ((App)Application.Current!).Theme;
        foreach (var (choice, theme) in new[] { (Appearance.Dark, ThemeVariant.Dark), (Appearance.Light, ThemeVariant.Light) })
        {
            WaitFor(themes.ApplyAsync(choice));
            var view = new AccessGateView { DataContext = viewModel };
            var window = DesignTestApp.Show(view, theme);
            try
            {
                Dispatcher.UIThread.RunJobs();
                var button = Button(view, "GrantAccessButton");
                var face = button.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
                var background = ((ISolidColorBrush)face.Background!).Color;
                var label = ((ISolidColorBrush)face.Foreground!).Color;
                var contrast = Rgb.FromBytes(background.R, background.G, background.B).Contrast(Rgb.FromBytes(label.R, label.G, label.B));

                Assert.Multiple(() =>
                {
                    Assert.That(button.Classes, Does.Contain("primary"), theme.ToString());
                    Assert.That(contrast, Is.GreaterThanOrEqualTo(4.5), $"{theme}: {background} on {label}, button fg {button.Foreground}");
                    Assert.That(Math.Min(button.Bounds.Width, button.Bounds.Height), Is.GreaterThanOrEqualTo(48), theme.ToString());
                });
            }
            finally
            {
                window.Close();
                WaitFor(themes.ApplyAsync(Appearance.System));
            }
        }
    }

    private (AccessGateView View, AccessGateViewModel ViewModel) Show()
    {
        var viewModel = new AccessGateViewModel(_library.Storage, _status, _library.AppState, NullLogger<AccessGateViewModel>.Instance);
        WaitFor(viewModel.Initialization);
        var view = new AccessGateView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, viewModel);
    }

    private static void WaitFor(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }

        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    private bool IsSet(string key)
    {
        // The «shown» flag is written in the background.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool value;
        do
        {
            value = Task.Run(() => _library.AppState.IsSetAsync(key)).GetAwaiter().GetResult();
        }
        while (!value && DateTime.UtcNow < deadline && key == AppStateStore.AccessStepShown && _status.Status == CollectionStatus.WaitingForAccess);

        return value;
    }

    private void SetState(string key)
    {
        Task.Run(() => _library.AppState.SetAsync(key, "1")).GetAwaiter().GetResult();
    }

    private static string? Text(Control view, string name)
    {
        return view.FindControl<TextBlock>(name)!.Text;
    }

    private static Button Button(Control view, string name)
    {
        return view.FindControl<Button>(name)!;
    }

    private sealed class FakeCollectionStatus : ICollectionStatus
    {
        public CollectionStatus Status { get; set; } = CollectionStatus.Starting;

        public int Retries { get; private set; }

        public event EventHandler? StatusChanged;

        public void Set(CollectionStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task RetryAsync()
        {
            Retries++;
            return Task.CompletedTask;
        }
    }

    private sealed class SilentAnnouncer : PocketMusic.Core.Platform.IAccessibilityAnnouncer
    {
        public void Announce(string message)
        {
        }
    }
}
