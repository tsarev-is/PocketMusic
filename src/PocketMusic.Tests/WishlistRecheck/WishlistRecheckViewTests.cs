using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The recheck on the screen: the switch in «Желаемое» and in «Внешние сервисы», the sheet «Что уходит наружу», the limit, the states and the
/// modes of the rows, and the sheet of the choice.
/// </summary>
public sealed class WishlistRecheckViewTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [AvaloniaTest]
    public async Task TheSwitchTurnsOnOnlyByTheButtonOfTheSheet()
    {
        await using var scene = await Scene.CreateAsync(on: false);
        scene.OpenWishlist();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn, Is.False);
            Assert.That(scene.Shell.Get<TextBlock>("RecheckSummary").IsVisible, Is.False, "no pass, no line");
        });

        scene.Press("RecheckSwitch");
        var text = scene.TextOf("RecheckSheet");
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain(RecheckTexts.Sends).And.Contain(RecheckTexts.When).And.Contain(RecheckTexts.Downloads).And.Contain(RecheckTexts.Never));
            Assert.That(text, Has.Some.StartsWith("YouTube Music").And.Some.StartsWith("SoundCloud").And.Some.StartsWith("Bandcamp"));
            Assert.That(text, Does.Contain("Soulseek: вход не выполнен, не используется"));
        });
        // The gesture «назад» closes the sheet.
        Assert.That(scene.Shell.View.Sheets.TryCloseTop(), Is.True);
        scene.Settle();
        Assert.That((scene.Rig.Service.Enabled, scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn), Is.EqualTo((false, false)));
        scene.Press("RecheckSwitch");
        scene.Shell.Click("RecheckNotNow");
        scene.Settle();
        Assert.That(scene.Rig.Service.Enabled, Is.False);

        scene.Press("RecheckSwitch");
        scene.Shell.Click("RecheckAccept");
        ShellHarness.PumpUntil(() => scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn);
        Assert.That(scene.Rig.Service.Enabled, Is.True);

        scene.Press("RecheckSwitch");
        ShellHarness.PumpUntil(() => !scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn);
        Assert.That(scene.Rig.Service.Enabled, Is.False);
        scene.Press("RecheckSwitch");
        ShellHarness.PumpUntil(() => scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn);
        Assert.That(scene.Shell.View.Sheets.IsOpen, Is.False, "the sheet comes once");
    }

    [AvaloniaTest]
    public async Task TheSheetTellsThatAConnectedSoulseekIsAsked()
    {
        await using var scene = await Scene.CreateAsync(on: false);
        await scene.Rig.ConnectSoulseekAsync();
        scene.OpenWishlist();

        scene.Press("RecheckSwitch");

        Assert.That(scene.TextOf("RecheckSheet"), Does.Contain("Soulseek: используется, только пока приложение уже подключено к нему"));
    }

    [AvaloniaTest]
    public async Task ExternalServicesShowTheSameSwitchAndTheLimit()
    {
        await using var scene = await Scene.CreateAsync(on: false);
        scene.OpenWishlist();
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        var host = new SheetHost { Page = new ExternalServicesView(new ExternalServicesViewModel(scene.Rig.Services, runtime, recheck: scene.Recheck)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row(string name) => window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == name);
            var toggle = Row("WishlistRecheckSwitch");
            Assert.Multiple(() =>
            {
                Assert.That((toggle.Label, toggle.Description, toggle.IsOn), Is.EqualTo((RecheckTexts.Operation, RecheckTexts.ServiceHint, false)));
                Assert.That(Row("RecheckLimit").Value, Is.EqualTo("Экономный · 5 элементов, 50 МБ"));
            });

            Press(window, (Button)toggle.FocusTarget);
            Assert.That(host.IsOpen, Is.True, "the first time goes through the sheet here too");
            Press(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RecheckAccept"));
            ShellHarness.PumpUntil(() => toggle.IsOn);
            ShellHarness.PumpUntil(() => scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn);

            Press(window, (Button)Row("RecheckLimit").FocusTarget);
            var options = window.GetVisualDescendants().OfType<RadioButton>().Where(option => option.GroupName == "RecheckLimit").ToList();
            Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "Экономный · 5 элементов, 50 МБ", "Обычный · 20 элементов, 250 МБ" }));
            Press(window, options[1]);
            ShellHarness.PumpUntil(() => Row("RecheckLimit").Value == "Обычный · 20 элементов, 250 МБ");
            Assert.That(scene.Rig.Budget.Limit, Is.EqualTo(DailyLimitPreset.Normal));

            // Off here is off in «Желаемое».
            Press(window, (Button)toggle.FocusTarget);
            ShellHarness.PumpUntil(() => !scene.Shell.Get<SettingsRow>("RecheckSwitch").IsOn);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheChoiceIsMadeOrRefusedInTheSheet()
    {
        await using var scene = await Scene.CreateAsync();
        var rig = scene.Rig;
        await rig.WishAsync("Song", durationMs: null);
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "a", "Song"), RecheckRig.Copy("YouTubeMusic", "b", "Song", durationMs: 260_000)];
        await Task.Run(() => rig.RunAsync());
        scene.OpenWishlist();
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 1);
        scene.Settle();
        var item = scene.Model.WishlistItems[0];
        Assert.That(AutomationProperties.GetName(scene.Shell.Get<Control>("Wished." + item.Id)), Does.Contain("нужен ваш выбор · 2 варианта"));
        Assert.That(scene.Shell.Get<TextBlock>("RecheckSummary").Text, Does.Contain("проверено 1 · ждут выбора 1"));

        scene.Choose("WishedMenu." + item.Id, "Нужен ваш выбор");
        ShellHarness.PumpUntil(() => scene.Buttons.Any(b => ContentOf(b) == DownloadTexts.NoneFits));
        scene.Shell.Click(scene.Buttons.Single(b => ContentOf(b) == DownloadTexts.NoneFits));
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems is [{ SearchState: WishlistSearchState.NoSource }]);

        Assert.That((await rig.Wishlist.RejectedAsync(item.Id)).Select(copy => copy.SourceId), Is.EquivalentTo(new[] { "a", "b" }));
    }

    [AvaloniaTest]
    public async Task AnOpenRecheckSummaryFollowsEveryLanguageChange()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Rig.WishAsync("Song");
        await Task.Run(() => scene.Rig.RunAsync());
        scene.OpenWishlist();
        await scene.Recheck.RefreshAsync();
        var summary = scene.Shell.Get<TextBlock>("RecheckSummary");
        ShellHarness.PumpUntil(() => summary.IsVisible);

        var previous = UiLanguage.Of(System.Globalization.CultureInfo.CurrentUICulture.Name) ?? UiLanguage.Russian;
        try
        {
            UiLanguage.Apply(UiLanguage.English);
            Assert.That(summary.Text, Does.StartWith("Last recheck:").And.Contain("checked 1"));
            UiLanguage.Apply(UiLanguage.Russian);
            Assert.That(summary.Text, Does.StartWith("Последняя перепроверка:").And.Contain("проверено 1"));
            UiLanguage.Apply(UiLanguage.English);
            Assert.That(summary.Text, Does.StartWith("Last recheck:").And.Contain("checked 1"));
        }
        finally
        {
            UiLanguage.Apply(previous);
        }
    }

    [AvaloniaTest]
    public async Task TheAlbumSheetTellsWhatEachCopyIs_AndPlaysItsTrack()
    {
        await using var scene = await Scene.CreateAsync();
        var edition = scene.Rig.HoldMe(more: 2);
        await scene.Rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        await Task.Run(() => scene.Rig.RunAsync());
        scene.OpenWishlist();
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems is [{ SearchState: WishlistSearchState.NeedsChoice }]);
        scene.Settle();

        scene.Choose("WishedMenu." + scene.Model.WishlistItems[0].Id, "Нужен ваш выбор");
        ShellHarness.PumpUntil(() => scene.Shell.Find<StackPanel>("AlbumChoices") is not null);
        scene.Settle();

        var line = scene.TextOf("AlbumChoices").Single(text => text.Contains("YouTube Music", StringComparison.Ordinal));
        Assert.That(line, Does.Contain("Hold Me in Your Arms").And.Contain($"{edition.Tracks.Count - 2} из {edition.Tracks.Count}").And.Contain("качество не указано")
            .And.Match(@"\d+:\d\d$"));
        scene.Shell.Click(scene.Buttons.Single(b => AutomationProperties.GetName(b) == DownloadTexts.Preview));
        Assert.That(scene.Preview.Played.Select(c => c.Ref), Is.EqualTo(new[] { "YouTubeMusic:" + edition.Tracks[0].VideoId }));
        Assert.That(scene.Buttons.Any(b => ContentOf(b) == DownloadTexts.NoneFits), Is.True);
    }

    [AvaloniaTest]
    public async Task AFileOfAPeerHasNoFragmentInTheSheet()
    {
        await using var scene = await Scene.CreateAsync();
        var copies = new[]
        {
            new DownloadCandidate("Soulseek:x", "Song", null, "FLAC", SourceIds.Soulseek, 200_000, null),
            new DownloadCandidate("SoundCloud:1", "Song", null, "MP3 128", "SoundCloud", 200_000, null),
        };
        scene.Shell.View.Sheets.Show(CandidateSheet.Create(scene.Shell.View.Sheets, "Song", copies, scene.Preview, _ => Task.CompletedTask, () => Task.CompletedTask));
        scene.Settle();

        scene.Shell.Click(scene.Buttons.Single(b => AutomationProperties.GetName(b) == DownloadTexts.Preview));

        Assert.That(scene.Preview.Played.Select(c => c.Source), Is.EqualTo(new[] { "SoundCloud" }));
    }

    [AvaloniaTest]
    public async Task ACheckOfOneWishChangesOnlyItsRow_AndALongListKeepsTheRowsInSight()
    {
        await using var scene = await Scene.CreateAsync();
        for (var i = 0; i < 200; i++)
            await scene.Rig.WishAsync("Song " + i);
        scene.OpenWishlist();
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 200);
        scene.Settle();
        var shown = scene.Shell.Window.GetVisualDescendants().OfType<Control>().Where(c => c.Name?.StartsWith("Wished.", StringComparison.Ordinal) == true).ToList();
        Assert.That(shown, Has.Count.InRange(3, 40));
        var first = scene.Model.WishlistItems[0];
        var more = scene.Shell.Get<Button>("WishedMenu." + first.Id);
        more.Focus();

        await scene.Rig.Wishlist.SaveSearchAsync(first.Id, WishlistSearchState.NoSource, 0);
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems[0].SearchState == WishlistSearchState.NoSource);
        scene.Settle();

        var after = scene.Shell.Window.GetVisualDescendants().OfType<Control>().Where(c => c.Name?.StartsWith("Wished.", StringComparison.Ordinal) == true).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(shown), "the same controls");
            Assert.That(more.IsFocused, Is.True);
            Assert.That(AutomationProperties.GetName(scene.Shell.Get<Control>("Wished." + first.Id)), Does.Contain("нет источника"));
        });
    }

    [AvaloniaTest]
    public async Task TheModeIsInTheMenuOfATrack()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Rig.WishAsync("Song");
        scene.OpenWishlist();
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 1);
        scene.Settle();
        var id = scene.Model.WishlistItems[0].Id;

        scene.Choose("WishedMenu." + id, "Режим: Любая копия");
        ShellHarness.PumpUntil(() => scene.Shell.Find<RadioButton>("WishMode.Better") is not null);
        scene.Settle();
        Assert.That(scene.Shell.Get<RadioButton>("WishMode.Any").IsChecked, Is.True);
        scene.Shell.Click(scene.Shell.Get<RadioButton>("WishMode.Better"));
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems is [{ Mode: WishlistMode.Better }]);
        scene.Settle();

        Assert.That(AutomationProperties.GetName(scene.Shell.Get<Control>("Wished." + id)), Does.Contain("Копия лучше"));
    }

    [AvaloniaTest]
    public async Task AFindOfAnotherRecordingIsListedForTheCheck()
    {
        await using var scene = await Scene.CreateAsync();
        var rig = scene.Rig;
        await rig.WishAsync("Song");
        rig.Answers(titles: "Song");
        rig.H.Verifier.Probe = _ => new MediaProbe(true, 320_000);
        await Task.Run(() => rig.RunAsync());

        await scene.Model.RefreshAsync();

        var row = scene.Model.Items.SkipWhile(item => item is not DownloadsViewModel.ReviewHeading).Skip(1).OfType<DownloadRowModel>().First();
        Assert.Multiple(() =>
        {
            Assert.That(row.Title, Does.Contain("Song"));
            Assert.That(row.Actions, Is.EqualTo(new[] { DownloadAction.ListenNew, DownloadAction.AddAnyway, DownloadAction.Cancel }));
            Assert.That(DownloadTexts.ActionLabel(DownloadAction.AddAnyway), Is.EqualTo("Добавить в библиотеку"));
        });
    }

    [AvaloniaTest]
    public async Task AtTwoHundredPercentEveryLineStaysOnTheScreen()
    {
        await using var scene = await Scene.CreateAsync(fontScale: 2);
        await scene.Rig.WishAsync("Довольно длинное название песни, которое не помещается в строку", WishlistMode.Better);
        await Task.Run(() => scene.Rig.RunAsync());
        await scene.Rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE wishlist_recheck_run SET checked = 12, queued = 2, choice = 1, below_target = 3, bytes = 3100000, stop_reason = 'limit'"));
        await scene.Recheck.RefreshAsync();
        scene.OpenWishlist();
        ShellHarness.PumpUntil(() => scene.Model.WishlistItems.Count == 1 && scene.Shell.Get<TextBlock>("RecheckSummary").IsVisible);
        scene.Settle();
        Assert.That(scene.Shell.Get<TextBlock>("RecheckSummary").Text, Does.EndWith("остановлено: лимит на сегодня · трафик 3,1 МБ"));

        var toggle = scene.Shell.Get<SettingsRow>("RecheckSwitch");
        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetName(toggle.FocusTarget), Does.StartWith("Перепроверять ночью").And.Contain("включён"));
            foreach (var control in new Control[] { toggle, scene.Shell.Get<TextBlock>("RecheckSummary") })
            {
                var bounds = scene.Shell.BoundsInWindow(control);
                Assert.That(bounds.Left, Is.GreaterThanOrEqualTo(0), control.Name);
                Assert.That(bounds.Right, Is.LessThanOrEqualTo(scene.Shell.Window.Width), control.Name);
            }

            Assert.That(scene.Shell.Get<TextBlock>("RecheckSummary").TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False);
        });
        await scene.Rig.Service.DisableAsync();
        scene.Rig.Settings.Set("wishlist.recheck.sheet-seen", "");
        ShellHarness.PumpUntil(() => !toggle.IsOn);
        scene.Press("RecheckSwitch");
        var accept = scene.Shell.BoundsInWindow(scene.Shell.Get<Button>("RecheckAccept"));
        Assert.That((accept.Left >= 0, accept.Right <= scene.Shell.Window.Width, accept.Bottom <= scene.Shell.Window.Height, accept.Height >= 48),
            Is.EqualTo((true, true, true, true)));
    }

    [Test]
    public void TheRowTellsWhatTheNightFound()
    {
        var wish = new WishlistItem(1, "YouTubeMusic", "a", null, "Song", "Artist", null, 200_000, default);
        var night = Morning.AddHours(-6);
        string Text(WishlistItem item, bool below = false) => DownloadsView.WishlistStatus(item, finding: false, Morning, below);
        WishlistItem Found(WishlistSearchState state, int copies = 0) => wish with { SearchState = state, CopyCount = copies, RecheckedAt = night };
        Assert.Multiple(() =>
        {
            Assert.That(Text(wish), Is.EqualTo("ещё не искали"));
            Assert.That(Text(Found(WishlistSearchState.BelowTarget) with { Mode = WishlistMode.Better, FoundBelowTarget = "MP3 128" }),
                Is.EqualTo("Копия лучше · есть копия ниже цели: MP3 128 · искали ночью"));
            Assert.That(Text(Found(WishlistSearchState.NeedsChoice, 2)), Is.EqualTo("нужен ваш выбор · 2 варианта · искали ночью"));
            Assert.That(Text(Found(WishlistSearchState.Unavailable)), Is.EqualTo("источник недоступен · искали ночью"));
            Assert.That(Text(Found(WishlistSearchState.NoSource), below: true), Is.EqualTo("в коллекции ниже цели · искали ночью"));
            Assert.That(Text(Found(WishlistSearchState.NeedsChoice, 1), below: true), Is.EqualTo("в коллекции ниже цели · нужен ваш выбор · 1 вариант · искали ночью"));
            Assert.That(Text(wish with { SearchState = WishlistSearchState.Found, CopyCount = 2, LastSearchedAt = Morning.AddDays(-1) }), Is.EqualTo("найдено 2 копии · искали вчера"));
        });
    }

    [Test]
    public void TheLineOfThePassTellsItsOutcome()
    {
        var run = new RecheckRun(1, Guid.Empty, Morning.AddHours(-7), new DateTimeOffset(2026, 12, 10, 3, 12, 0, TimeSpan.Zero), 12, 2, 1, 0, 0, RecheckStop.Done);
        Assert.Multiple(() =>
        {
            Assert.That(RecheckTexts.Summary(run, running: false, Morning),
                Is.EqualTo("Последняя перепроверка: сегодня 03:12 · проверено 12 · скачивается 2 · ждут выбора 1"));
            Assert.That(RecheckTexts.Summary(run with { Checked = 4, Queued = 0, Choice = 0, Stop = RecheckStop.Music }, false, Morning),
                Does.EndWith("проверено 4 · остановлено: играла музыка"));
            Assert.That(RecheckTexts.Summary(run with { Stop = RecheckStop.Limit }, false, Morning), Does.EndWith("остановлено: лимит на сегодня"));
            Assert.That(RecheckTexts.Summary(run with { BelowTarget = 3, Bytes = 3_100_000, Stop = RecheckStop.Limit }, false, Morning),
                Does.EndWith("ждут выбора 1 · ниже цели 3 · остановлено: лимит на сегодня · трафик 3,1 МБ"));
            Assert.That(RecheckTexts.Summary(run, false, Morning.AddDays(1)), Does.StartWith("Последняя перепроверка: вчера 03:12"));
        });
    }

    private static string? ContentOf(Button button) => button.Content as string ?? (button.Content as TextBlock)?.Text ?? AutomationProperties.GetName(button);

    private static void Press(Window window, Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly IServiceProvider? _previous = App.Services;

        public required RecheckRig Rig { get; init; }

        public required ShellHarness Shell { get; init; }

        public required DownloadsViewModel Model { get; init; }

        public required WishlistRecheckViewModel Recheck { get; init; }

        public required PlayedCopies Preview { get; init; }

        public IEnumerable<Button> Buttons => Shell.Window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);

        public static async Task<Scene> CreateAsync(bool on = true, double fontScale = 1)
        {
            var rig = await RecheckRig.CreateAsync(on);
            var recheck = new WishlistRecheckViewModel(rig.Service, rig.Time, NullLogger<WishlistRecheckViewModel>.Instance);
            var preview = new PlayedCopies();
            DownloadsViewModel? model = null;
            var shell = ShellHarness.Create(fontScale: fontScale, configureRoots: (h, roots) =>
            {
                model = new DownloadsViewModel(rig.H.Coordinator, h.Navigator, h.Settings, rig.Library.Storage, announcer: h.Announcer, time: rig.Time,
                    wishlistStore: rig.Wishlist, wishlistDownloads: rig.Wishes, recheck: recheck, preview: preview);
                DownloadsPages.Root(roots, model);
            });
            var scene = new Scene { Rig = rig, Shell = shell, Model = model!, Recheck = recheck, Preview = preview };
            App.Services = new Layered(new ServiceCollection().AddSingleton(shell.Snackbars).BuildServiceProvider(), scene._previous);
            return scene;
        }

        public void OpenWishlist()
        {
            Shell.Click("TabButton.Downloads");
            Settle();
            Shell.Click("SegmentWishlist");
            Settle();
        }

        public void Press(string row)
        {
            Shell.Click((Button)Shell.Get<SettingsRow>(row).FocusTarget);
            Settle();
        }

        public void Choose(string menu, string action)
        {
            Shell.Click(menu);
            Settle();
            var button = Buttons.First(b => AutomationProperties.GetName(b) == action);
            if (button.Command is { } command)
                command.Execute(button.CommandParameter);
            else
                Shell.Click(button);
            Settle();
        }

        public IReadOnlyList<string> TextOf(string name) => Shell.Get<Control>(name).GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "").ToList();

        public void Settle()
        {
            Shell.View.FinishTransitions();
            Shell.Pump();
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _previous;
            Model.Dispose();
            await Shell.DisposeAsync();
            await Rig.DisposeAsync();
        }
    }

    private sealed class PlayedCopies : ICandidatePreview
    {
        public List<DownloadCandidate> Played { get; } = [];

        public void Play(DownloadCandidate candidate) => Played.Add(candidate);
    }

    private sealed class Layered(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }
}
