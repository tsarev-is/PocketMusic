using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Settings;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.DataSafety;

internal sealed class FakeCollectionStatus : ICollectionStatus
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

internal sealed class FakeProblem : IDatabaseProblemSource
{
    public MigrationResult? Problem { get; set; }
}

internal sealed class FakeDiagnostics : IDiagnosticsExport
{
    public bool? HideDetails { get; private set; }

    public List<string> Reports { get; } = [];

    public void Export(string report, bool hidePathsAndChannels = true)
    {
        HideDetails = hidePathsAndChannels;
        Reports.Add(report);
    }
}

internal sealed class FakeOffers : IRestoreOffers
{
    public RestoreOffer? Offer { get; set; }

    public int Declined { get; private set; }

    public int Restored { get; private set; }

    public Task DeclineAsync()
    {
        Declined++;
        return Task.CompletedTask;
    }

    public Task RestoredAsync()
    {
        Restored++;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Scenarios «Не удалось обновить базу», «База создана более новой версией PocketMusic».
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class DatabaseProblemViewTests
{
    private readonly FakeCollectionStatus _status = new();
    private readonly FakeProblem _problem = new();
    private readonly FakeDiagnostics _diagnostics = new();

    [AvaloniaTest]
    public void MigrationFailed_ShowsTheTextRetryAndDiagnosticsWithNames()
    {
        _problem.Problem = new MigrationResult(MigrationStatus.Failed, 1, 2, Error: "no such table");
        _status.Status = CollectionStatus.MigrationFailed;

        var (view, _) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(view.IsEffectivelyVisible, Is.True);
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Не удалось обновить базу"));
            Assert.That(Button(view, "RetryButton").IsEffectivelyVisible, Is.True);
            Assert.That(Button(view, "RetryButton").Content, Is.EqualTo("Повторить"));
            Assert.That(Button(view, "ExportButton").IsEffectivelyVisible, Is.True);
            Assert.That(Button(view, "ExportButton").Content, Is.EqualTo("Экспорт диагностики"));
            Assert.That(AutomationProperties.GetName(Button(view, "RetryButton")), Is.EqualTo("Повторить"), "screen reader name");
            Assert.That(AutomationProperties.GetName(Button(view, "ExportButton")), Is.EqualTo("Экспорт диагностики"));
        });
    }

    [AvaloniaTest]
    public void MigrationFailed_RetryAsksTheStartAgainAndDiagnosticsAreExported()
    {
        _problem.Problem = new MigrationResult(MigrationStatus.Failed, 1, 2, Error: "no such table");
        _status.Status = CollectionStatus.MigrationFailed;
        var (view, _) = Show();

        Button(view, "RetryButton").Command!.Execute(null);
        Button(view, "ExportButton").Command!.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(_status.Retries, Is.EqualTo(1));
            Assert.That(_diagnostics.Reports, Has.Count.EqualTo(1));
            Assert.That(_diagnostics.Reports[0], Does.Contain("no such table"));
        });
    }

    [AvaloniaTest]
    public void DiagnosticsExportDefaultsToHidingDetailsAndHonorsTheSelectedOption()
    {
        _status.Status = CollectionStatus.MigrationFailed;
        var (view, model) = Show();
        var choices = view.GetVisualDescendants().OfType<RadioButton>().ToArray();
        Assert.That(choices.Single(x => x.IsChecked == true).Content, Is.EqualTo(model.HideDetailsLabel));
        choices.Single(x => Equals(x.Content, model.KeepDetailsLabel)).IsChecked = true;
        model.ExportDiagnosticsCommand.Execute(null);
        Assert.That(_diagnostics.HideDetails, Is.False);
    }

    [AvaloniaTest]
    public async Task DiagnosticsExportUsesTheSavedPreferenceWhenAMigrationFails()
    {
        var settings = new TestSettingsStore();
        _status.Status = CollectionStatus.Ready;
        var (view, model) = Show(settings);
        await settings.SetAsync(SettingsKeys.ScrubExport, false);
        _status.Set(CollectionStatus.MigrationFailed);
        Dispatcher.UIThread.RunJobs();

        var choices = view.GetVisualDescendants().OfType<RadioButton>().ToArray();
        Assert.That(choices.Single(x => x.IsChecked == true).Content, Is.EqualTo(model.KeepDetailsLabel));
        model.ExportDiagnosticsCommand.Execute(null);
        Assert.That(_diagnostics.HideDetails, Is.False);
    }

    [AvaloniaTest]
    public void NewerSchema_ShowsTheTextWithoutAnyAction()
    {
        _problem.Problem = new MigrationResult(MigrationStatus.NewerSchema, 9, 2);
        _status.Status = CollectionStatus.NewerSchema;

        var (view, _) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(Text(view, "TitleText") + " " + Text(view, "ExplanationText"), Is.EqualTo("База создана более новой версией PocketMusic. Установите новую версию."));
            Assert.That(Button(view, "RetryButton").IsEffectivelyVisible, Is.False);
            Assert.That(Button(view, "ExportButton").IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void NoSpace_SaysHowMuchToFreeAndOffersRetryOnly()
    {
        _problem.Problem = new MigrationResult(MigrationStatus.NoSpace, 1, 2, BytesToFree: 120L * 1024 * 1024 + 1);
        _status.Status = CollectionStatus.MigrationNoSpace;

        var (view, _) = Show();

        Assert.Multiple(() =>
        {
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Не хватает места для обновления базы"));
            Assert.That(Text(view, "ExplanationText"), Is.EqualTo("Освободите около 121 МБ и повторите."));
            Assert.That(Button(view, "RetryButton").IsEffectivelyVisible, Is.True);
            Assert.That(Button(view, "ExportButton").IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void ReadyCollection_HidesTheScreen()
    {
        _status.Status = CollectionStatus.Ready;

        var (view, viewModel) = Show();
        Assert.That(view.IsEffectivelyVisible, Is.False);

        _problem.Problem = new MigrationResult(MigrationStatus.Failed, 1, 2);
        _status.Set(CollectionStatus.MigrationFailed);
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.IsVisible, Is.True);
    }

    private (DatabaseProblemView View, DatabaseProblemViewModel ViewModel) Show(ISettingsStore? settings = null)
    {
        var viewModel = new DatabaseProblemViewModel(_status, _problem, _diagnostics, settings ?? new TestSettingsStore());
        var view = new DatabaseProblemView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, viewModel);
    }

    private static string? Text(Control view, string name) => view.FindControl<TextBlock>(name)!.Text;

    private static Button Button(Control view, string name) => view.FindControl<Button>(name)!;
}

/// <summary>
/// Scenarios of the restore: «Восстановить?», the preview, the wrong password, the layers of back.
/// </summary>
public sealed class RestoreViewTests
{
    private BackupFixture _oldPhone = null!;
    private BackupFixture _newPhone = null!;
    private FakeOffers _offers = null!;
    private RestoreViewModel _viewModel = null!;
    private RestoreView _view = null!;
    private Window _window = null!;

    [SetUp]
    public async Task Create()
    {
        _oldPhone = await BackupFixture.CreateAsync();
        await _oldPhone.Service.RunNowAsync();
        _newPhone = await BackupFixture.CreateAsync(tracks: 0, password: false);
        Copy(_oldPhone.BackupDirectory, _newPhone.BackupDirectory);
        Copy(_oldPhone.Data.Library.LibraryRoot, _newPhone.Data.Library.LibraryRoot);
        Directory.Delete(_oldPhone.Data.Library.LibraryRoot, recursive: true);
        _offers = new FakeOffers();
    }

    [TearDown]
    public async Task Dispose()
    {
        _window?.Close();
        await _oldPhone.DisposeAsync();
        await _newPhone.DisposeAsync();
    }

    [AvaloniaTest]
    public void Preview_ShowsDateTracksPlaylistsFoundAndPrivatePartOfTheLatestGoodPair()
    {
        File.Delete(Directory.EnumerateFiles(_newPhone.Data.Library.LibraryRoot, "*", SearchOption.AllDirectories).First());
        Open();

        var date = DataSafetyTexts.Date(_newPhone.Catalog.Scan(_newPhone.BackupDirectory)[0].CreatedAt);
        Assert.Multiple(() =>
        {
            Assert.That(_view.IsEffectivelyVisible, Is.True);
            Assert.That(Text("TitleText"), Is.EqualTo("Восстановление из копии"));
            Assert.That(_viewModel.Snapshots, Has.Count.EqualTo(1));
            Assert.That(_viewModel.Selected, Is.Not.Null, "the latest good pair is selected");
            Assert.That(Text("DateText"), Is.EqualTo(date));
            Assert.That(Text("TracksText"), Is.EqualTo("3 трека"));
            Assert.That(Text("PlaylistsText"), Is.EqualTo("1 плейлист"));
            Assert.That(Text("FoundText"), Is.EqualTo("Найдено на диске: 2 из 3"));
            Assert.That(Text("PrivateText"), Does.EndWith("есть"));
            Assert.That(Button("RestoreButton").IsEnabled, Is.True);
        });
    }

    [AvaloniaTest]
    public void Preview_ChangesNothing()
    {
        Open();
        _viewModel.CloseCommand.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(_newPhone.Data.TrackCount(), Is.Zero);
            Assert.That(File.Exists(_newPhone.Data.Library.Database.Path), Is.True);
            Assert.That(File.Exists(Path.Combine(_newPhone.Data.Directories.DatabaseDirectory, RestoreBuilder.RestoreDatabaseName)), Is.False);
            Assert.That(_viewModel.IsOpen, Is.False);
            Assert.That(_view.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void NewPhone_AsksForThePasswordWrongOneSaysSoAndRightOneRestores()
    {
        Open();

        Button("RestoreButton").Command!.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);

        Assert.That(_viewModel.IsPasswordSheetOpen, Is.True, "this phone has no key for the private part");
        Assert.That(Sheets().IsOpen, Is.True);
        var box = Sheets().GetVisualDescendants().OfType<TextBox>().Single();

        Assert.That(box.IsFocused, Is.True);
        box.Text = "wrong password";
        _viewModel.SubmitPasswordCommand.Execute("wrong password");
        WaitFor(() => _viewModel.PasswordError is not null);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.PasswordError, Is.EqualTo("Неверный пароль"));
            Assert.That(Sheets().IsOpen, Is.True, "the field stays for another try");
            Assert.That(box.Text, Is.Empty);
            Assert.That(_newPhone.Data.TrackCount(), Is.Zero, "nothing changed");
        });

        _viewModel.SubmitPasswordCommand.Execute("correct horse");
        WaitFor(() => !_viewModel.IsOpen);

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsOpen, Is.False);
            Assert.That(_newPhone.Data.TrackCount(), Is.EqualTo(3));
            Assert.That(_newPhone.Data.Library.Count("SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public void RestoreWithoutHistory_SkipsThePrivatePart()
    {
        Open();
        Button("RestoreButton").Command!.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);

        // The first press only says what is lost; nothing is replaced yet.
        _viewModel.RestoreWithoutHistoryCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsHistoryWarningVisible, Is.True);
            Assert.That(Sheets().IsOpen, Is.True);
            Assert.That(_view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == DataSafetyTexts.OpenPartOnly && t.IsVisible), Is.True, "the owner sees the loss of history before it happens");
            Assert.That(_newPhone.Data.TrackCount(), Is.Zero, "nothing was replaced by the first press");
        });

        _viewModel.RestoreWithoutHistoryCommand.Execute(null);
        WaitFor(() => !_viewModel.IsOpen);

        Assert.Multiple(() =>
        {
            Assert.That(_newPhone.Data.TrackCount(), Is.EqualTo(3));
            Assert.That(_newPhone.Data.Library.Count("SELECT COUNT(*) FROM play_event"), Is.Zero);
        });
    }

    [AvaloniaTest]
    public void Back_ClosesExactlyOneLayerAndFocusReturnsToTheButton()
    {
        Open();
        Button("RestoreButton").Focus();
        Button("RestoreButton").Command!.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        Dispatcher.UIThread.RunJobs();

        Assert.That(_view.HandleBack(), Is.True);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsPasswordSheetOpen, Is.False, "the sheet closed");
            Assert.That(_viewModel.IsOpen, Is.True, "the screen is still there");
            Assert.That(Sheets().IsOpen, Is.False);
            Assert.That(_window.FocusManager!.GetFocusedElement(), Is.SameAs(Button("RestoreButton")), "focus is back on the button");
        });

        Assert.That(_view.HandleBack(), Is.True);
        Dispatcher.UIThread.RunJobs();
        Assert.That(_viewModel.IsOpen, Is.False);
        Assert.That(_view.HandleBack(), Is.False, "nothing is left to close");
    }

    [AvaloniaTest]
    public void RapidReselection_NeverLetsTheOwnerRestoreWithAPreviewOfAnotherSnapshot()
    {
        AddSecondSnapshot();
        Open();
        Assert.That(_viewModel.Snapshots, Has.Count.EqualTo(2));
        var first = _viewModel.Snapshots[0];
        var second = _viewModel.Snapshots[1];

        // The choice changes three times before any preview can come back.
        _viewModel.Selected = second;
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Preview, Is.Null, "the preview of the old choice is gone at once");
            Assert.That(_viewModel.CanRestore, Is.False);
        });

        _viewModel.RestoreCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsPasswordSheetOpen, Is.False, "the command does nothing without a preview of the chosen snapshot");
            Assert.That(_newPhone.Data.TrackCount(), Is.Zero);
        });

        _viewModel.Selected = first;
        _viewModel.Selected = second;
        WaitFor(() => _viewModel.Preview is not null);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Selected, Is.SameAs(second));
            Assert.That(_viewModel.Preview!.Snapshot.Id, Is.EqualTo(second.Entry.Id), "only the preview of the last choice is kept");
            Assert.That(_viewModel.CanRestore, Is.True);
        });
    }

    [AvaloniaTest]
    public void ALateFailureOfAnotherSnapshot_LeavesThePreviewOfTheChosenOne()
    {
        AddSecondSnapshot();
        using var release = new ManualResetEventSlim();
        Open();
        var first = _viewModel.Snapshots[0];
        var second = _viewModel.Snapshots[1];
        WaitFor(() => _viewModel.Selected == first && _viewModel.Preview is not null);
        var failed = false;
        _newPhone.Data.Files.ReadFailure = path =>
        {
            if (path != second.Entry.Open!.Path) return null;
            release.Wait(TimeSpan.FromSeconds(20));
            failed = true;
            return new IOException("The file went away.");
        };

        _viewModel.Selected = second;
        _viewModel.Selected = first;
        WaitFor(() => _viewModel.Preview is not null);
        release.Set();
        WaitFor(() => failed);
        var until = DateTime.UtcNow.AddMilliseconds(500);
        WaitFor(() => DateTime.UtcNow > until);

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Preview?.Snapshot.Id, Is.EqualTo(first.Entry.Id));
            Assert.That(_viewModel.Warnings, Does.Not.Contain("Копия повреждена"));
            Assert.That(_viewModel.CanRestore, Is.True);
        });
    }

    [AvaloniaTest]
    public void ThePassword_BelongsToTheSnapshotThatAskedForIt()
    {
        AddSecondSnapshot(tracks: 1);
        Open();
        var newest = _viewModel.Snapshots[0];
        var tracks = newest.Entry.Open!.Header!.Tracks;
        Assert.That(tracks, Is.EqualTo(4));
        var list = _view.FindControl<ItemsControl>("SnapshotList")!;
        Assert.That(list.IsEffectivelyEnabled, Is.True);

        _viewModel.RestoreCommand.Execute(null);
        Assert.That(list.IsEffectivelyEnabled, Is.False, "no other choice while the restore runs");
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        Assert.That(list.IsEffectivelyEnabled, Is.False, "nor while its password is asked for");
        _viewModel.Selected = _viewModel.Snapshots[1];
        WaitFor(() => _viewModel.Preview is not null);
        _viewModel.SubmitPasswordCommand.Execute("correct horse");
        WaitFor(() => !_viewModel.IsOpen);

        Assert.That(_newPhone.Data.TrackCount(), Is.EqualTo(tracks));
    }

    [AvaloniaTest]
    public void PasswordSheetStaysOpenAndDisabledWhileRestoring()
    {
        Open();
        _viewModel.RestoreCommand.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        var sheet = Sheets().Current!;
        _viewModel.SubmitPasswordCommand.Execute("wrong password");
        try
        {
            Assert.That(_viewModel.IsBusy, Is.True);
            Assert.That(sheet.Footer!.IsEffectivelyEnabled, Is.False);
            _viewModel.CancelPasswordCommand.Execute(null);
            _viewModel.RestoreWithoutHistoryCommand.Execute(null);
            Assert.That(_viewModel.IsHistoryWarningVisible, Is.False);
            Assert.That(Sheets().TryCloseTop(), Is.False);
            Assert.That(_viewModel.IsPasswordSheetOpen, Is.True);
        }
        finally { WaitFor(() => !_viewModel.IsBusy); }

        Assert.That(Sheets().Current, Is.SameAs(sheet));
        Assert.That(sheet.Footer.IsEffectivelyEnabled, Is.True);
        Assert.That(Sheets().TryCloseTop(), Is.True);
    }

    [AvaloniaTest]
    public void ATouchBesideThePasswordSheet_CancelsTheQuestion_AndTheNextOneIsSeen()
    {
        Open();
        _viewModel.RestoreCommand.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        var box = Sheets().GetVisualDescendants().OfType<TextBox>().Single();
        box.Text = "half a password";

        // What a touch on the shade and a swipe down do.
        Sheets().TryCloseTop();
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsPasswordSheetOpen, Is.False);
            Assert.That(box.Text, Is.Empty, "the password is not kept");
            Assert.That(_viewModel.CanRestore, Is.True);
        });

        _viewModel.RestoreCommand.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        Assert.That(Sheets().IsOpen, Is.True, "the question is asked again");
    }

    [AvaloniaTest]
    public void ARecreatedView_ShowsTheOpenQuestion_AndTheOldOneStopsListening()
    {
        Open();
        _viewModel.RestoreCommand.Execute(null);
        WaitFor(() => _viewModel.IsPasswordSheetOpen);
        var old = Sheets();

        _view = new RestoreView { DataContext = _viewModel };
        _window.Content = _view;
        Dispatcher.UIThread.RunJobs();
        Assert.That(Sheets().IsOpen, Is.True, "the new view shows the sheet that was open");

        _viewModel.CancelPasswordCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(Sheets().IsOpen, Is.False);
        Assert.That(old.IsOpen, Is.True, "the view of the activity that is gone hears nothing");
    }

    [AvaloniaTest]
    public void TheCopies_AreChoicesLikeEverywhere_WithTheChosenOneMarked()
    {
        AddSecondSnapshot();
        Open();
        var options = _view.GetVisualDescendants().OfType<RadioButton>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(options, Has.Count.EqualTo(2));
            Assert.That(options.All(option => option.Classes.Contains("choice") && option.Bounds.Height >= 48), Is.True);
            Assert.That(options.Select(option => option.IsChecked), Is.EqualTo(new bool?[] { true, false }));
            Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(_viewModel.Snapshots.Select(item => item.Label)));
            Assert.That(_view.GetVisualDescendants().OfType<ListBox>(), Is.Empty);
        });

        options[1].IsChecked = true;
        WaitFor(() => _viewModel.Preview is not null);
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Selected, Is.SameAs(_viewModel.Snapshots[1]));
            Assert.That(options.Select(option => option.IsChecked), Is.EqualTo(new bool?[] { false, true }));
            Assert.That(Text("DateText"), Is.EqualTo(DataSafetyTexts.Date(_viewModel.Snapshots[1].Entry.CreatedAt)));
        });
    }

    [AvaloniaTest]
    public void TheRoutedBackEvent_ClosesTheRestoreLayersOneAtATime()
    {
        var overlays = new SafetyOverlaysViewModel(
            new DatabaseProblemViewModel(new FakeCollectionStatus(), new FakeProblem(), new FakeDiagnostics(), new TestSettingsStore()),
            new RestoreOfferViewModel(new FakeCollectionStatus(), _offers, NewViewModel()),
            NewViewModel());
        var gate = new AccessGateViewModel(_newPhone.Data.Library.Storage, new FakeCollectionStatus(), _newPhone.Data.Library.AppState, NullLogger<AccessGateViewModel>.Instance);
        WaitFor(() => gate.Initialization.IsCompleted);
        var root = new ShellView
        {
            DataContext = ShellSupport.Model(new ScanStatusStripViewModel(_newPhone.Data.Library.Progress, new SilentAnnouncer()), gate, overlays),
        };
        _window = new Window { Content = root, Width = 400, Height = 800 };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        _ = overlays.Restore.OpenAsync();
        WaitFor(() => overlays.Restore.IsOpen && !overlays.Restore.IsLoading && overlays.Restore.Preview is not null);
        overlays.Restore.RestoreCommand.Execute(null);
        WaitFor(() => overlays.Restore.IsPasswordSheetOpen);

        // The password sheet stands on the edge of the window, and on the keyboard while it is open.
        var buttons = root.GetVisualDescendants().OfType<BottomSheet>().Single();
        root.Insets.Override(new Thickness(0, 24, 0, 16));
        Dispatcher.UIThread.RunJobs();
        Assert.That(Bottom(buttons), Is.EqualTo(800));
        root.Insets.Override(new Thickness(0, 24, 0, 16), keyboard: 300);
        Dispatcher.UIThread.RunJobs();
        Assert.That(Bottom(buttons), Is.EqualTo(500));
        root.Insets.Override(default, keyboard: 0);

        // The event the Android host raises on the back gesture, on the top level of the window.
        var first = RaiseBack();
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True, "the gesture was taken");
            Assert.That(overlays.Restore.IsPasswordSheetOpen, Is.False, "the sheet closed first");
            Assert.That(overlays.Restore.IsOpen, Is.True, "the screen is still open");
        });

        var second = RaiseBack();
        Assert.Multiple(() =>
        {
            Assert.That(second, Is.True);
            Assert.That(overlays.Restore.IsOpen, Is.False);
        });

        Assert.That(RaiseBack(), Is.False, "with nothing open the gesture goes on to the system");

        double Bottom(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height), root)!.Value.Y;

        bool RaiseBack()
        {
            var args = new Avalonia.Interactivity.RoutedEventArgs(TopLevel.BackRequestedEvent);
            _window.RaiseEvent(args);
            Dispatcher.UIThread.RunJobs();
            return args.Handled;
        }
    }

    [AvaloniaTest]
    public void DamagedSnapshot_IsMarkedAndCannotBeRestored()
    {
        var entry = _newPhone.Catalog.Scan(_newPhone.BackupDirectory)[0];
        var bytes = File.ReadAllBytes(entry.Open!.Path);
        bytes[^4] ^= 0xFF;
        File.WriteAllBytes(entry.Open.Path, bytes);

        Open();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Warnings, Does.Contain("Копия повреждена"));
            Assert.That(_viewModel.Snapshots[0].Label, Does.Contain("Копия повреждена"));
            Assert.That(Button("RestoreButton").IsEnabled, Is.False);
        });
    }

    [AvaloniaTest]
    public void NewerVersionSnapshot_IsMarkedAndCannotBeRestored()
    {
        var entry = _newPhone.Catalog.Scan(_newPhone.BackupDirectory)[0];
        var bytes = File.ReadAllBytes(entry.Open!.Path);
        bytes[5] = PartFile.FormatVersion + 1;
        File.WriteAllBytes(entry.Open.Path, bytes);

        Open();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Warnings, Does.Contain("Копия сделана более новой версией PocketMusic"));
            Assert.That(Button("RestoreButton").IsEnabled, Is.False);
        });
    }

    [AvaloniaTest]
    public void OpenPartOnly_WarnsThatHistoryIsNotRestored()
    {
        var entry = _newPhone.Catalog.Scan(_newPhone.BackupDirectory)[0];
        File.Delete(entry.Private!.Path);

        Open();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.Warnings, Does.Contain("История прослушиваний и поиска не будет восстановлена."));
            Assert.That(Text("PrivateText"), Does.EndWith("нет"));
            Assert.That(Button("RestoreButton").IsEnabled, Is.True, "the open part can still be restored");
        });
    }

    [AvaloniaTest]
    public void RestoreOffer_ShowsTheCopyAndBothActions()
    {
        var entry = _newPhone.Catalog.Scan(_newPhone.BackupDirectory)[0];
        _offers.Offer = new RestoreOffer(entry, entry.CreatedAt, 3);
        var status = new FakeCollectionStatus { Status = CollectionStatus.RestoreOffered };
        _viewModel = NewViewModel();
        var viewModel = new RestoreOfferViewModel(status, _offers, _viewModel);
        var view = new RestoreOfferView { DataContext = viewModel };
        _window = new Window { Content = view, Width = 400, Height = 800 };
        _window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(view.IsEffectivelyVisible, Is.True);
            Assert.That(view.FindControl<TextBlock>("TitleText")!.Text, Is.EqualTo("Восстановить?"));
            Assert.That(view.FindControl<TextBlock>("SummaryText")!.Text, Is.EqualTo(DataSafetyTexts.OfferText(entry.CreatedAt, 3)));
            Assert.That(view.FindControl<Button>("RestoreButton")!.Content, Is.EqualTo("Восстановить"));
            Assert.That(view.FindControl<Button>("StartOverButton")!.Content, Is.EqualTo("Начать заново"));
        });

        view.FindControl<Button>("StartOverButton")!.Command!.Execute(null);
        Assert.That(_offers.Declined, Is.EqualTo(1));

        view.FindControl<Button>("RestoreButton")!.Command!.Execute(null);
        WaitFor(() => _viewModel.IsOpen && !_viewModel.IsLoading);
        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsOpen, Is.True);
            Assert.That(viewModel.IsVisible, Is.False, "the restore screen covers the offer");
            Assert.That(_viewModel.Selected!.Entry.Id, Is.EqualTo(entry.Id));
        });
    }

    [AvaloniaTest]
    public void RestoreScreen_CoversTheContentUnderItInTheRoot()
    {
        var overlays = new SafetyOverlaysViewModel(
            new DatabaseProblemViewModel(new FakeCollectionStatus(), new FakeProblem(), new FakeDiagnostics(), new TestSettingsStore()),
            new RestoreOfferViewModel(new FakeCollectionStatus(), _offers, NewViewModel()),
            NewViewModel());
        var gate = new AccessGateViewModel(_newPhone.Data.Library.Storage, new FakeCollectionStatus(), _newPhone.Data.Library.AppState, NullLogger<AccessGateViewModel>.Instance);
        WaitFor(() => gate.Initialization.IsCompleted);
        var root = new ShellView
        {
            DataContext = ShellSupport.Model(new ScanStatusStripViewModel(_newPhone.Data.Library.Progress, new SilentAnnouncer()), gate, overlays),
        };
        _window = new Window { Content = root, Width = 400, Height = 800 };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        var below = root.FindControl<Control>("Below")!;
        Assert.That(below.IsVisible, Is.True);

        _ = overlays.Restore.OpenAsync();
        WaitFor(() => overlays.Restore.IsOpen && !overlays.Restore.IsLoading);

        Assert.Multiple(() =>
        {
            Assert.That(below.IsVisible, Is.False, "the content under the restore screen is out of reach");
        });

        // The page goes on below the system bars, and what stands on it stays off them.
        root.Insets.Override(new Thickness(0, 24, 0, 16));
        Dispatcher.UIThread.RunJobs();
        var restore = root.GetVisualDescendants().OfType<RestoreView>().Single();
        var scroller = restore.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.Multiple(() =>
        {
            Assert.That(restore.Bounds, Is.EqualTo(new Rect(0, 0, 400, 800)));
            Assert.That(scroller.TranslatePoint(default, root), Is.EqualTo(new Point(0, 24)));
            Assert.That(scroller.Bounds.Height, Is.EqualTo(760));
            Assert.That(restore.GetVisualDescendants().OfType<SheetHost>().Single().Bounds.Height, Is.EqualTo(800), "the password sheet reaches the edge");
        });

        overlays.HandleBack();
        Dispatcher.UIThread.RunJobs();
        Assert.That(below.IsVisible, Is.True);
    }

    /// <summary>
    /// A newer pair a day later, so that there is something to switch to.
    /// </summary>
    private void AddSecondSnapshot(int tracks = 0)
    {
        var data = _oldPhone.Data;
        data.Library.Time.Advance(TimeSpan.FromDays(1));
        Task.Run(async () =>
        {
            for (var i = 0; i < tracks; i++)
                await data.Publisher.PublishAsync(data.Share(data.Stage("Новая " + i)));
            await _oldPhone.Service.RunNowAsync();
        }).GetAwaiter().GetResult();
        Copy(_oldPhone.BackupDirectory, _newPhone.BackupDirectory);
    }

    private RestoreViewModel NewViewModel()
    {
        var rig = RestoreRig.For(_newPhone);
        return new RestoreViewModel(rig.Service, NullLogger<RestoreViewModel>.Instance, _offers);
    }

    private void Open()
    {
        _viewModel = NewViewModel();
        _view = new RestoreView { DataContext = _viewModel };
        _window = new Window { Content = _view, Width = 400, Height = 800 };
        _window.Show();
        _ = _viewModel.OpenAsync();
        WaitFor(() => _viewModel is { IsOpen: true, IsLoading: false } && (_viewModel.Selected is null || _viewModel.Preview is not null || _viewModel.Warnings.Count > 0));
    }

    private SheetHost Sheets() => (SheetHost)_view.Content!;

    private string? Text(string name) => _view.FindControl<TextBlock>(name)!.Text;

    private Button Button(string name) => _view.FindControl<Button>(name)!;

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private sealed class SilentAnnouncer : IAccessibilityAnnouncer
    {
        public void Announce(string message)
        {
        }
    }
}
