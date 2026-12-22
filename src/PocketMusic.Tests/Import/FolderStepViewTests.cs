using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Import;

/// <summary>
/// The step «Где музыка» of the first run and its rescan mode.
/// </summary>
public sealed class FolderStepViewTests
{
    private ImportFixture _fx = null!;
    private FakeCollectionStatus _status = null!;
    private string _phone = null!;

    [SetUp]
    public void Create()
    {
        _fx = Task.Run(() => ImportFixture.CreateAsync()).GetAwaiter().GetResult();
        _status = new FakeCollectionStatus { Status = CollectionStatus.Ready };
        _phone = Path.Combine(Path.GetTempPath(), "pocketmusic-phone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_phone);
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
        Directory.Delete(_phone, recursive: true);
    }

    [AvaloniaTest]
    public void DecliningPhoneSearchLeavesThePickerAndSkipAvailable()
    {
        var phone = new PhoneMusicStub { Granted = false };
        var (step, view, _) = Show(phone);
        PumpUntil(() => step.AwaitingSearch && step.IsVisible);
        Assert.That(phone.Requests, Is.Zero);
        Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Найти музыку на телефоне")), Is.True);
        step.FindMusicCommand.Execute(null);
        PumpUntil(() => step.ReadDenied);
        Assert.That(phone.Requests, Is.EqualTo(1));
        Assert.That(step.IsVisible, Is.True);
        Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && Equals(b.Content, "Добавить файлы")), Is.True);
        Assert.That(view.FindControl<Button>("SkipButton")!.IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task APickerThatFails_LeavesTheStepOpenInsteadOfEndingTheApp()
    {
        var picker = new FakePicker { Failure = new InvalidOperationException("No app can open the documents.") };
        using var messages = new SnackbarQueue(_fx.Library.Time, new DesignBehaviorTests.Timeout());
        var step = NewStep(new PhoneMusicStub { Granted = false }, picker, messages);
        PumpUntil(() => step.IsVisible);

        await step.PickFilesCommand.ExecuteAsync(null);
        PumpUntil(() => messages.Current is not null);

        Assert.Multiple(() =>
        {
            Assert.That(picker.Asked, Is.EqualTo(1));
            Assert.That(step.IsVisible, Is.True, "the other ways on stay");
            Assert.That(IsDone(), Is.False);
            Assert.That(messages.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        });
    }

    [AvaloniaTest]
    public async Task FoldersThatCannotBeQueued_LeaveTheStepOpenAndSaySo()
    {
        Put("Album", 2);
        using var messages = new SnackbarQueue(_fx.Library.Time, new DesignBehaviorTests.Timeout());
        var step = NewStep(messages: messages);
        PumpUntil(() => step.AwaitingSearch || step.Folders.Count > 0);
        if (step.AwaitingSearch) step.FindMusicCommand.Execute(null);
        PumpUntil(() => step.Folders.Count > 0 && !step.IsSearching);
        step.Folders.Single().IsCopy = true;
        PumpUntil(() => step.CanStart);
        await _fx.Library.Writer.ExecuteAsync(c => Sql.Execute(c, "ALTER TABLE import_batch RENAME TO import_batch_gone"));

        await step.StartCommand.ExecuteAsync(null);
        PumpUntil(() => messages.Current is not null);

        Assert.That(messages.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        Assert.That(step.IsVisible, Is.True);
        Assert.That(IsDone(), Is.False);
    }

    [AvaloniaTest]
    public void FirstRun_TheQuestionSaysWhatTheSearchDoes_AndItsButtonsAreOneWidth()
    {
        var (step, view, _) = Show(new PhoneMusicStub { Granted = false });
        PumpUntil(() => step.AwaitingSearch && step.IsVisible);
        Pump();
        var find = view.FindControl<Button>("FindMusicButton")!;
        var skip = view.FindControl<Button>("SkipButton")!;

        Assert.Multiple(() =>
        {
            Assert.That(view.FindControl<TextBlock>("SearchHintText")!.IsEffectivelyVisible, Is.True);
            Assert.That(Text(view, "SearchHintText"), Does.Contain("вне коллекции").And.Contain("если пропустить"));
            Assert.That(find.Bounds.Width, Is.EqualTo(skip.Bounds.Width).And.GreaterThan(300));
            Assert.That(Math.Abs(view.FindControl<StackPanel>("Step")!.Bounds.Center.Y - view.Bounds.Center.Y), Is.LessThan(2),
                "in the middle, like the first step");
        });

        step.FindMusicCommand.Execute(null);
        PumpUntil(() => step.ReadDenied);
        Pump();
        Assert.That(view.FindControl<TextBlock>("SearchHintText")!.IsEffectivelyVisible, Is.False);
        Assert.That(view.FindControl<Button>("AddFilesButton")!.Bounds.Width, Is.EqualTo(skip.Bounds.Width));
    }

    [AvaloniaTest]
    public void FirstRun_AFailedSearch_IsNotRememberedAndCanBeTriedAgain()
    {
        Put("Download/Music", 2);
        var phone = new BrokenOncePhone(Directory.GetFiles(Path.Combine(_phone, "Download", "Music")));
        var (step, view, _) = Show(phone);
        PumpUntil(() => step.IsVisible);
        step.FindMusicCommand.Execute(null);
        PumpUntil(() => !step.IsSearching);
        Pump();
        var error = view.GetVisualDescendants().OfType<ErrorState>().Single();
        var failed = (step.IsVisible, step.SearchFailed, error.IsEffectivelyVisible, step.ShowNothingFound, IsDone());

        var retry = error.GetVisualDescendants().OfType<Button>().Single();
        retry.Command!.Execute(null);
        PumpUntil(() => step.AwaitingSearch || step.Folders.Count > 0);
        step.FindMusicCommand.Execute(null);
        PumpUntil(() => step.Folders.Count > 0 && !step.IsSearching);
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.EqualTo((true, true, true, false, false)), "the step stays and the answer is not stored");
            Assert.That(step.Folders, Has.Count.EqualTo(1));
            Assert.That(error.IsEffectivelyVisible, Is.False);
            Assert.That(IsDone(), Is.False);
        });
    }

    private sealed class BrokenOncePhone(string[] files) : IPhoneMusic
    {
        private int _queries;

        public Task<bool> RequestReadAsync() => Task.FromResult(true);

        public IReadOnlyList<FoundFile> Query(CancellationToken token) =>
            _queries++ == 0 ? throw new InvalidOperationException("The media index does not answer.") : [.. files.Select(path => new FoundFile(path, 10))];

        public Task<IReadOnlySet<string>?> DeleteAsync(IReadOnlyList<string> paths) => Task.FromResult<IReadOnlySet<string>?>(null);
    }

    [AvaloniaTest]
    public void FirstRun_SearchesThenListsTheFoldersWithCountsAndChoices()
    {
        Put("Download/Music", 3);
        Put("Telegram/Telegram Audio", 2);

        var (step, view, shown) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Single(), Is.EqualTo((true, true)), "the step opens in the «ищем» state");
            Assert.That(step.Folders.Select(f => f.Folder.FileCount).Order().ToArray(), Is.EqualTo(new[] { 2, 3 }));
            Assert.That(step.Folders.Select(f => f.Line).Order(), Has.All.Contain("файл"));
            Assert.That(Text(view, "TitleText"), Is.EqualTo("Где музыка"));
            Assert.That(view.FindControl<ProgressIndicator>("SearchProgress")!.IsEffectivelyVisible, Is.False, "the search is over");
            Assert.That(Buttons(view, "MoveButton").Select(b => b.Content), Is.All.EqualTo("Перенести в коллекцию"));
            Assert.That(Buttons(view, "CopyButton").Select(b => b.Content), Is.All.EqualTo("Скопировать в коллекцию"));
            Assert.That(view.FindControl<Button>("SkipButton")!.Content, Is.EqualTo("Пропустить"));
            Assert.That(view.FindControl<Button>("StartButton")!.IsEnabled, Is.False, "nothing is chosen yet");
        });
    }

    [AvaloniaTest]
    public void FirstRun_NothingFound_TheStepIsSkippedAndNotAskedAgain()
    {
        var (step, _, shown) = Show();
        PumpUntil(() => IsDone());

        Assert.Multiple(() =>
        {
            Assert.That(shown.Single(), Is.EqualTo((true, true)));
            Assert.That(step.IsVisible, Is.False);
            Assert.That(IsDone(), Is.True);
        });
    }

    [AvaloniaTest]
    public void Choices_AreRadioButtonsWhoseCheckedStateAndNameReachAccessibility()
    {
        Put("Download/Music", 2);
        var (step, view, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching && step.Folders.Count == 1);
        var folder = step.Folders.Single();
        var move = view.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "MoveButton");
        var copy = view.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "CopyButton");
        var leave = view.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "LeaveButton");
        var before = (move.IsChecked, copy.IsChecked, leave.IsChecked);

        move.IsChecked = true;
        Pump();
        var afterMove = (move.IsChecked, copy.IsChecked, leave.IsChecked, folder.Action);
        copy.IsChecked = true;
        Pump();
        var afterCopy = (move.IsChecked, copy.IsChecked, leave.IsChecked, folder.Action);
        var toggle = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(copy).GetProvider<Avalonia.Automation.Provider.IToggleProvider>();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo((false, false, true)), "nothing is moved or copied until the owner chooses");
            Assert.That(afterMove, Is.EqualTo((true, false, false, FolderAction.Move)));
            Assert.That(afterCopy, Is.EqualTo((false, true, false, FolderAction.Copy)));
            Assert.That(toggle?.ToggleState.ToString(), Is.EqualTo("On"), "the accessibility tree says which one is chosen");
            Assert.That(Avalonia.Automation.AutomationProperties.GetName(copy), Is.EqualTo("Download/Music: Скопировать в коллекцию"));
            Assert.That(copy.Classes.Contains("primary"), Is.False, "the chosen option is not drawn as the primary action");
            Assert.That(view.FindControl<Button>("StartButton")!.Classes.Contains("primary"), Is.True);
        });
    }

    [AvaloniaTest]
    public void Folders_HaveMoreSpaceBetweenThemThanBetweenTheirOwnChoices()
    {
        Put("Download/Music", 2);
        Put("Telegram/Telegram Audio", 3);
        var (step, view, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching && step.Folders.Count == 2);
        Pump();
        var moves = view.GetVisualDescendants().OfType<RadioButton>().Where(b => b.Name == "MoveButton").ToList();
        var copies = view.GetVisualDescendants().OfType<RadioButton>().Where(b => b.Name == "CopyButton").ToList();
        var leaves = view.GetVisualDescendants().OfType<RadioButton>().Where(b => b.Name == "LeaveButton").OrderBy(b => b.TranslatePoint(default, view)!.Value.Y).ToList();
        var headings = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("TextHeadline")).OrderBy(t => t.TranslatePoint(default, view)!.Value.Y).ToList();
        double Top(Control c) => c.TranslatePoint(default, view)!.Value.Y;
        double Bottom(Control c) => Top(c) + c.Bounds.Height;
        var first = moves.OrderBy(Top).First();
        var insideGroup = Top(copies.OrderBy(Top).First()) - Bottom(first);
        var betweenGroups = Top(headings[1]) - Bottom(leaves[0]);

        Assert.That(betweenGroups, Is.GreaterThanOrEqualTo(insideGroup * 2), $"between {betweenGroups}, inside {insideGroup}");
    }

    [AvaloniaTest]
    public void FirstRun_TheSearchWaitsForTheImportQueue_SoFilesBeingImportedAreNotCounted()
    {
        Put("Download/Music", 1);
        var path = Path.Combine(_phone, "Download", "Music", "01.mp3");
        using var gate = new ManualResetEventSlim(false);
        _fx.Publishing.BeforePublish = _ => gate.Wait(TimeSpan.FromSeconds(20));
        Run(_fx.Service.ReceiveAsync(ImportOrigin.Share, [_fx.Source("01.mp3", File.ReadAllBytes(path))]));

        var (step, _, _) = Show();
        var until = DateTime.UtcNow.AddMilliseconds(500);
        PumpUntil(() => step.Folders.Count > 0 || DateTime.UtcNow > until);
        var whileBusy = (step.IsSearching, step.Folders.Count);
        gate.Set();
        PumpUntil(() => IsDone());
        Run(_fx.Service.WaitIdleAsync());

        Assert.Multiple(() =>
        {
            Assert.That(whileBusy, Is.EqualTo((true, 0)), "the folder is not counted while its file is still being published");
            Assert.That(step.Folders, Is.Empty, "once the file is in the collection the folder has nothing left to offer");
            Assert.That(_fx.Tracks(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void FirstRun_AFilledLibrary_StillOffersTheStep_WhenAFolderIsFound()
    {
        // A restored or earlier library does not hide the step: the offer depends on what lies in the folders, not on the library.
        Run(_fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Песня"))));
        Put("Download/Music", 2);

        var (step, _, shown) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Single(), Is.EqualTo((true, true)));
            Assert.That(step.Folders, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void FirstRun_AFilledLibrary_WithNothingFound_HasNoStep()
    {
        Run(_fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Песня"))));

        var (step, _, shown) = Show();
        PumpUntil(() => IsDone());

        Assert.Multiple(() =>
        {
            Assert.That(shown.Single(), Is.EqualTo((true, true)));
            Assert.That(step.IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void FirstRun_Skip_LeavesEverythingAndRemembersTheAnswer()
    {
        Put("Download/Music", 2);
        var (step, _, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        step.SkipCommand.Execute(null);
        PumpUntil(() => IsDone());

        Assert.Multiple(() =>
        {
            Assert.That(step.IsVisible, Is.False);
            Assert.That(Run(_fx.Store.GetBatchesAsync()), Is.Empty);
            Assert.That(Directory.EnumerateFiles(_phone, "*.mp3", SearchOption.AllDirectories).Count(), Is.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public void FirstRun_MoveAndCopy_MakeTwoBatches_OnlyTheMovedFolderLosesItsFiles()
    {
        Put("Download/Music", 2);
        Put("Telegram/Telegram Audio", 3);
        var (step, view, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching && step.Folders.Count == 2);
        var music = step.Folders.Single(f => f.Folder.FileCount == 2);
        var telegram = step.Folders.Single(f => f.Folder.FileCount == 3);

        music.MoveCommand.Execute(null);
        telegram.CopyCommand.Execute(null);
        var start = view.FindControl<Button>("StartButton")!;
        Pump();
        var enabled = start.IsEnabled;
        start.Command!.Execute(null);
        PumpUntil(() => IsDone());
        PumpUntil(() => _fx.Tracks() == 5);
        Run(_fx.Service.WaitIdleAsync());

        var batches = Run(_fx.Store.GetBatchesAsync());
        Assert.Multiple(() =>
        {
            Assert.That(enabled, Is.True);
            Assert.That(step.IsVisible, Is.False);
            Assert.That(batches.Select(b => b.Origin).Order(), Is.EqualTo(new[] { ImportOrigin.FirstRunMove, ImportOrigin.FirstRunCopy }.Order()));
            Assert.That(_fx.Tracks(), Is.EqualTo(5));
            Assert.That(Directory.EnumerateFiles(Path.Combine(_phone, "Download", "Music"), "*.mp3").Count(), Is.Zero, "moved");
            Assert.That(Directory.Exists(Path.Combine(_phone, "Download", "Music")), Is.True, "the folder stays");
            Assert.That(Directory.EnumerateFiles(Path.Combine(_phone, "Telegram", "Telegram Audio"), "*.mp3").Count(), Is.EqualTo(3), "copied");
        });
    }

    [AvaloniaTest]
    public void FirstRun_NotEnoughSpaceToCopy_WarnsAndOffersTheMove()
    {
        Put("Download/Music", 3, sparseMegabytes: 60);
        _fx.Data.Files.FreeSpace = 330L * 1024 * 1024;
        var (step, view, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching && step.Folders.Count == 1);
        var folder = step.Folders.Single();

        folder.CopyCommand.Execute(null);
        Pump();
        var warning = (step.SpaceWarning, step.CanStart, view.FindControl<TextBlock>("SpaceWarningText")!.IsEffectivelyVisible);
        folder.MoveCommand.Execute(null);
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(warning.SpaceWarning, Does.StartWith("Не хватает места: нужно ").And.Contain("свободно 346 МБ.").And.Contain("Перенести"));
            Assert.That(warning.CanStart, Is.False);
            Assert.That(warning.Item3, Is.True);
            Assert.That(step.SpaceWarning, Is.Empty, "a move needs only the largest file");
            PumpUntil(() => step.CanStart);
        });
    }

    [AvaloniaTest]
    public void FirstRun_Back_LeavesTheStepOnce()
    {
        Put("Download/Music", 2);
        var (step, _, _) = Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        var first = step.HandleBack();
        PumpUntil(() => IsDone());
        var second = step.HandleBack();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(step.IsVisible, Is.False);
            Assert.That(second, Is.False);
        });
    }

    [AvaloniaTest]
    public void Rescan_Found_ClosesInsteadOfSkipping_AndLeavesTheFirstRunAnswerAlone()
    {
        Run(_fx.Library.AppState.SetAsync(AppStateStore.FoldersStepDone, "1"));
        Put("Download/Music", 2);
        var (step, view, _) = Show();

        step.OpenRescan();
        PumpUntil(() => step.IsVisible && !step.IsSearching && step.Folders.Count == 1);

        Assert.Multiple(() =>
        {
            Assert.That(step.IsRescan, Is.True);
            Assert.That(view.FindControl<Button>("SkipButton")!.Content, Is.EqualTo("Закрыть"));
            Assert.That(view.FindControl<Button>("DoneButton")!.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void Rescan_NothingFound_SaysSoAndOffersDone()
    {
        Run(_fx.Library.AppState.SetAsync(AppStateStore.FoldersStepDone, "1"));
        var (step, view, _) = Show();

        step.OpenRescan();
        PumpUntil(() => step.IsVisible && !step.IsSearching);
        var done = view.FindControl<Button>("DoneButton")!;
        var skip = view.FindControl<Button>("SkipButton")!;
        var state = (Text(view, "NothingFoundText"), done.Content, done.IsEffectivelyVisible, skip.IsEffectivelyVisible);
        done.Command!.Execute(null);
        PumpUntil(() => !step.IsVisible);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(("Музыки вне коллекции не найдено", "Готово", true, false)));
            Assert.That(step.IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void Rescan_SearchingState_ShowsTheSearchText()
    {
        Run(_fx.Library.AppState.SetAsync(AppStateStore.FoldersStepDone, "1"));
        var (step, view, shown) = Show();

        step.OpenRescan();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Single(), Is.EqualTo((true, true)));
            Assert.That(Avalonia.Automation.AutomationProperties.GetName(view.FindControl<ProgressIndicator>("SearchProgress")!), Is.EqualTo("Ищем музыку на телефоне…"));
        });
    }

    [AvaloniaTest]
    public void Shell_TheFirstRunStepCoversTheContent_AndBackMovesTheAppToTheBackground()
    {
        Put("Download/Music", 2);
        var step = NewStep();
        var lifecycle = new ShellSupport.Lifecycle();
        var model = MainModel(step, lifecycle);
        var view = new ShellView { DataContext = model };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        var covered = !view.FindControl<Control>("Below")!.IsEffectivelyVisible;

        // «Назад» on a step of the first run goes to the previous step; the steps before «Где музыка» are answered, so the
        // app goes to the background and the step stays (the app shell, «Первый запуск»).
        var first = view.HandleBack();
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(covered, Is.True);
            Assert.That(first, Is.True);
            Assert.That(lifecycle.Moves, Is.EqualTo(1));
            Assert.That(step.IsVisible, Is.True);
        });

        Assert.That(model.Onboarding.Current, Is.EqualTo(PocketMusic.Onboarding.OnboardingStep.Folders));
        step.SkipCommand.Execute(null);
        PumpUntil(() => IsDone() && !model.Onboarding.IsActive);
        Pump();
        Assert.Multiple(() =>
        {
            Assert.That(step.IsVisible, Is.False);
            Assert.That(view.FindControl<Control>("Below")!.IsEffectivelyVisible, Is.True);
            Assert.That(model.Onboarding.IsActive, Is.False);
            Assert.That(model.SelectedTab.Id, Is.EqualTo(TabId.Library), "the first run ends in «Библиотека»");
        });
    }

    [AvaloniaTest]
    public void Shell_TheRescanIsAModalLayer_BackClosesItOnly()
    {
        Run(_fx.Library.AppState.SetAsync(PocketMusic.Core.Library.Data.AppStateStore.FoldersStepDone, "1"));
        Put("Download/Music", 2);
        var step = NewStep();
        var lifecycle = new ShellSupport.Lifecycle();
        var model = MainModel(step, lifecycle);
        var view = new ShellView { DataContext = model };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Pump();
        step.OpenRescan();
        PumpUntil(() => step.IsVisible && !step.IsSearching);

        var first = view.HandleBack();
        PumpUntil(() => !step.IsVisible);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(lifecycle.Moves, Is.Zero, "the rescan closes, the app stays");
            Assert.That(view.FindControl<Control>("Below")!.IsEffectivelyVisible, Is.True);
        });
    }

    private (FolderStepViewModel Step, FolderStepView View, List<(bool Visible, bool Searching)> Shown) Show(IPhoneMusic? phone = null)
    {
        var step = NewStep(phone);
        var shown = new List<(bool, bool)>();
        step.PropertyChanged += (_, e) => Seen(step, e, shown);
        var view = new FolderStepView { DataContext = step };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Pump();
        return (step, view, shown);
    }

    private static void Seen(FolderStepViewModel step, PropertyChangedEventArgs e, List<(bool, bool)> shown)
    {
        if (e.PropertyName == nameof(FolderStepViewModel.IsVisible) && step.IsVisible)
        {
            shown.Add((step.IsVisible, step.IsSearching));
        }
    }

    private FolderStepViewModel NewStep(IPhoneMusic? phone = null, PocketMusic.Core.Platform.IImportPicker? picker = null, SnackbarQueue? messages = null)
    {
        return new FolderStepViewModel(
            _status,
            _fx.Library.AppState,
            new FolderFinder(new FakeStorageAccess(Path.Combine(_phone, "Music", "PocketMusic")), NullLogger<FolderFinder>.Instance, _fx.Library.Database, phone),
            _fx.Service,
            _fx.Library.Storage,
            _fx.Data.Files,
            NullLogger<FolderStepViewModel>.Instance,
            picker: picker, messages: messages);
    }

    private ShellViewModel MainModel(FolderStepViewModel step, IAppLifecycle? lifecycle = null)
    {
        var gate = new AccessGateViewModel(_fx.Library.Storage, _status, _fx.Library.AppState, NullLogger<AccessGateViewModel>.Instance, _fx.Progress);
        Run(gate.Initialization);
        return ShellSupport.Model(
            new ScanStatusStripViewModel(_fx.Library.Progress, new RecordingAnnouncer()), gate, folderStep: step, lifecycle: lifecycle,
            firstRunDone: false);
    }

    private void Put(string folder, int count, int sparseMegabytes = 0)
    {
        Directory.CreateDirectory(Path.Combine(_phone, folder));
        for (var i = 1; i <= count; i++)
        {
            var path = Path.Combine(_phone, folder, $"{i:00}.mp3");
            if (sparseMegabytes > 0)
            {
                using var file = File.Create(path);
                file.SetLength(sparseMegabytes * 1024L * 1024);
            }
            else
            {
                File.WriteAllBytes(path, _fx.Mp3($"Песня {folder} {i}", "Кино", folder, i));
            }
        }
    }

    private bool IsDone()
    {
        return Run(_fx.Library.AppState.IsSetAsync(AppStateStore.FoldersStepDone));
    }

    private static string? Text(Control view, string name) => view.FindControl<TextBlock>(name)!.Text;

    private static IEnumerable<Button> Buttons(Control view, string name)
    {
        return view.GetVisualDescendants().OfType<Button>().Where(b => b.Name == name);
    }

    private static T Run<T>(Task<T> task)
    {
        PumpUntil(() => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private static void Run(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
