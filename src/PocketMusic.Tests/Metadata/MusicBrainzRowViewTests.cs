using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The MusicBrainz row of the sheet «О треке», one test for every state.
/// </summary>
public sealed class MusicBrainzRowViewTests
{
    private sealed class FakeEnrichment : ITrackEnrichment
    {
        public EnrichmentStatus? Status { get; set; }

        public List<string> Calls { get; } = [];

        public event EventHandler? Changed;

        public TaskCompletionSource? Gate { get; set; }

        public EnrichmentCandidate? Chosen { get; private set; }

        /// <summary>
        /// The choice cannot be applied, as without the network.
        /// </summary>
        public bool Refuse { get; set; }

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

        public Task<EnrichmentStatus?> GetStatusAsync(long trackId) => Task.FromResult(Status);

        public Task SearchAgainAsync(long trackId)
        {
            Calls.Add("search-again");
            Status = Status! with { Outcome = EnrichmentOutcome.Pending, Candidates = [] };
            return Task.CompletedTask;
        }

        public async Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate)
        {
            Chosen = candidate;
            Calls.Add("choose:" + Status!.Candidates.ToList().IndexOf(candidate));
            if (Gate is { } gate)
            {
                await gate.Task;
            }

            if (Refuse)
            {
                Raise();
                return false;
            }

            Status = Status! with { Outcome = EnrichmentOutcome.Found, Summary = "OK Computer (1997)" };
            return true;
        }

        public Task KeepAsync(long trackId)
        {
            Calls.Add("keep");
            Status = Status! with { Outcome = EnrichmentOutcome.Kept };
            return Task.CompletedTask;
        }

        public void EnableMusicBrainz() => Calls.Add("enable");

        public void EnableCoverArt()
        {
            Calls.Add("enable-cover");
            Status = Status! with { CoverPending = false };
        }
    }

    private static readonly EnrichmentCandidate Studio = new(MusicBrainzAnswers.KarmaPoliceRecording, MusicBrainzAnswers.OkComputerRelease, "Karma Police", "Radiohead", "OK Computer", 1997, 261000, null);
    private static readonly EnrichmentCandidate Radio = new("5c1d0b7e-6a2f-4b9d-8e3a-7b4c9d2f1a06", null, "Karma Police", "Radiohead", "Singles", 1996, 258000, "radio edit");

    private static (Window Window, FakeEnrichment Actions, BottomSheet Sheet) Show(EnrichmentOutcome outcome, string? summary = null, params EnrichmentCandidate[] candidates)
    {
        var actions = new FakeEnrichment { Status = new EnrichmentStatus(1, outcome, summary, candidates) };
        var info = TrackInfo.Build(null, null, PocketMusic.Core.Playback.LoudnessMode.Off) with { MusicBrainz = new MusicBrainzRowModel(7, actions.Status, actions) };
        var sheet = PlayerSheets.About(info);
        return (DesignTestApp.Show(sheet), actions, sheet);
    }

    private static T Find<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static T? Maybe<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().SingleOrDefault(c => c.Name == name);

    private static string State(Control root) => Find<TextBlock>(root, "MusicBrainzState").Text!;

    [AvaloniaTest]
    public void Found_ShowsTheStatusTheRecordingAndTheRelease_InTheTwoColumnStyleOfTheOtherSections()
    {
        var actions = new FakeEnrichment { Status = new EnrichmentStatus(1, EnrichmentOutcome.Found, "OK Computer (1997)", [], false, MusicBrainzAnswers.KarmaPoliceRecording, "Karma Police") };
        var info = TrackInfo.Build(null, null, PocketMusic.Core.Playback.LoudnessMode.Off) with { MusicBrainz = new MusicBrainzRowModel(7, actions.Status, actions) };
        var sheet = PlayerSheets.About(info);
        var window = DesignTestApp.Show(sheet);
        try
        {
            var lines = sheet.GetVisualDescendants().OfType<Grid>().Where(g => g.Children.OfType<TextBlock>().Any(t => t.Name is "MusicBrainzState" or "MusicBrainzRecording" or "MusicBrainzRelease"))
                .Select(g => (Label: g.Children.OfType<TextBlock>().First().Text, Value: g.Children.OfType<TextBlock>().Last().Text)).ToList();

            Assert.That(lines, Is.EqualTo(new[] { ("Статус", "Найдено"), ("Запись", "Karma Police (0a9ec1b1)"), ("Релиз", "OK Computer (1997)") }));
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Has.None.StartWith("MusicBrainz:"), "the header is not repeated in the value");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Pending_SaysWaits_WithoutActions()
    {
        var (window, _, sheet) = Show(EnrichmentOutcome.Pending);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Ожидает"));
            Assert.That(sheet.GetVisualDescendants().OfType<Button>().Select(b => b.Name), Does.Not.Contain("MusicBrainzSearchAgain").And.Not.Contain("MusicBrainzKeep"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Found_ShowsTheEditionWithItsYear()
    {
        var (window, _, sheet) = Show(EnrichmentOutcome.Found, "OK Computer (1997)");
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Найдено"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void NotFound_OffersSearchAgain_WhichQueuesTheTrack()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.NotFound);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Не найдено"));
            var button = Find<Button>(sheet, "MusicBrainzSearchAgain");
            Assert.That(button.Content, Is.EqualTo("Искать снова"));
            Assert.That(button.Bounds.Height, Is.GreaterThanOrEqualTo(48));

            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => State(sheet) == "Ожидает");

            Assert.That(actions.Calls, Is.EqualTo(new[] { "search-again" }));
            Assert.That(State(sheet), Is.EqualTo("Ожидает"));
            Assert.That(Maybe<Button>(sheet, "MusicBrainzSearchAgain"), Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Unavailable_SaysTryingLater()
    {
        var (window, _, sheet) = Show(EnrichmentOutcome.Unavailable);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Недоступен, попробуем позже"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void NeedsReview_ShowsTheCandidatesWithLabels_AndKeepAsIs()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.NeedsReview, null, Studio, Radio);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Нужна проверка"));
            Assert.That(Find<Button>(sheet, "MusicBrainzCandidate0").Content, Is.EqualTo("Radiohead, OK Computer (1997), 4:21"));
            Assert.That(Find<Button>(sheet, "MusicBrainzCandidate1").Content, Is.EqualTo("Radiohead, Singles (1996), 4:18, radio edit"));
            Assert.That(Maybe<Button>(sheet, "MusicBrainzCandidate2"), Is.Null);
            Assert.That(Find<Button>(sheet, "MusicBrainzKeep").Content, Is.EqualTo("Оставить как есть"));

            Find<Button>(sheet, "MusicBrainzCandidate1").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => State(sheet) == "Найдено");

            Assert.That(actions.Calls, Is.EqualTo(new[] { "choose:1" }));
            Assert.That(State(sheet), Is.EqualTo("Найдено"));
            Assert.That(Maybe<Button>(sheet, "MusicBrainzKeep"), Is.Null, "the choice is made");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void NeedsReview_KeepAsIs_StoresTheChoice()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.NeedsReview, null, Studio, Radio);
        try
        {
            Find<Button>(sheet, "MusicBrainzKeep").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => State(sheet) == "Оставлено как есть");

            Assert.That(actions.Calls, Is.EqualTo(new[] { "keep" }));
            Assert.That(Maybe<Button>(sheet, "MusicBrainzCandidate0"), Is.Null);
            Assert.That(Find<Button>(sheet, "MusicBrainzSearchAgain").Content, Is.EqualTo("Искать снова"), "the owner can still ask again");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Disabled_SaysSo_AndOffersToSwitchItOn()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.Disabled);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Выключено"));
            var enable = Find<Button>(sheet, "MusicBrainzEnable");
            Assert.That(enable.Content, Is.EqualTo("Включить"));

            enable.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => State(sheet) == "Ожидает");

            Assert.That(actions.Calls, Is.EqualTo(new[] { "enable" }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void TheRow_FollowsWhatHappensInTheBackground_WhileTheSheetIsOpen()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.Pending);
        try
        {
            Assert.That(State(sheet), Is.EqualTo("Ожидает"));

            actions.Status = actions.Status! with { Outcome = EnrichmentOutcome.Found, Summary = "OK Computer (1997)" };
            actions.Raise();
            ShellHarness.PumpUntil(() => State(sheet) == "Найдено");

            actions.Status = actions.Status! with { Outcome = EnrichmentOutcome.Unavailable };
            actions.Raise();
            ShellHarness.PumpUntil(() => State(sheet) == "Недоступен, попробуем позже");
        }
        finally
        {
            window.Close();
        }

        // A closed sheet no longer listens.
        actions.Status = actions.Status! with { Outcome = EnrichmentOutcome.NotFound };
        actions.Raise();
    }

    [AvaloniaTest]
    public void TheSecondTap_WhileAnActionRuns_IsIgnored_AndTheChoiceNamesTheCandidate()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.NeedsReview, null, Studio, Radio);
        try
        {
            actions.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Find<Button>(sheet, "MusicBrainzCandidate1");
            first.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => actions.Calls.Count == 1);

            Find<Button>(sheet, "MusicBrainzCandidate0").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Find<Button>(sheet, "MusicBrainzKeep").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            actions.Gate.SetResult();
            ShellHarness.PumpUntil(() => State(sheet) == "Найдено");

            Assert.That(actions.Calls, Is.EqualTo(new[] { "choose:1" }), "the actions did not overlap");
            Assert.That(actions.Chosen, Is.EqualTo(Radio));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void AChoiceThatCannotBeApplied_SaysSo_UntilTheNextOne()
    {
        var (window, actions, sheet) = Show(EnrichmentOutcome.NeedsReview, null, Studio, Radio);
        try
        {
            actions.Refuse = true;
            Find<Button>(sheet, "MusicBrainzCandidate1").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => Maybe<TextBlock>(sheet, "MusicBrainzFailure") is not null);
            Assert.That(Maybe<TextBlock>(sheet, "MusicBrainzFailure")?.Text, Is.EqualTo("Не удалось выполнить действие. Повторите."));
            Assert.That(Maybe<Button>(sheet, "MusicBrainzCandidate1"), Is.Not.Null, "the candidates stay");

            actions.Refuse = false;
            Find<Button>(sheet, "MusicBrainzCandidate1").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => State(sheet) == "Найдено");
            Assert.That(Maybe<TextBlock>(sheet, "MusicBrainzFailure"), Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void FoundWithoutACover_SaysWhyAndOffersToSwitchTheArchiveOn()
    {
        var actions = new FakeEnrichment { Status = new EnrichmentStatus(1, EnrichmentOutcome.Found, "OK Computer (1997)", [], CoverPending: true) };
        var info = TrackInfo.Build(null, null, PocketMusic.Core.Playback.LoudnessMode.Off) with { MusicBrainz = new MusicBrainzRowModel(7, actions.Status, actions) };
        var sheet = PlayerSheets.About(info);
        var window = DesignTestApp.Show(sheet);
        try
        {
            Assert.That(Find<TextBlock>(sheet, "MusicBrainzCoverState").Text, Is.EqualTo("Не загружена: Cover Art Archive выключен"));
            var enable = Find<Button>(sheet, "MusicBrainzEnableCover");
            Assert.That(enable.Content, Is.EqualTo("Включить"));

            enable.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => Maybe<TextBlock>(sheet, "MusicBrainzCoverState") is null);

            Assert.That(actions.Calls, Is.EqualTo(new[] { "enable-cover" }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void NoRow_ForATrackTheEnrichmentDoesNotConcern()
    {
        var info = TrackInfo.Build(null, null, PocketMusic.Core.Playback.LoudnessMode.Off);
        var sheet = PlayerSheets.About(info);
        var window = DesignTestApp.Show(sheet);
        try
        {
            Assert.That(Maybe<StackPanel>(sheet, "MusicBrainzRow"), Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void TextsHaveNoLongDash()
    {
        var all = new[]
        {
            PocketMusic.Texts.ShellTexts.MusicBrainzPending, PocketMusic.Texts.ShellTexts.MusicBrainzFound, PocketMusic.Texts.ShellTexts.MusicBrainzNotFound,
            PocketMusic.Texts.ShellTexts.MusicBrainzUnavailable, PocketMusic.Texts.ShellTexts.MusicBrainzNeedsReview, PocketMusic.Texts.ShellTexts.MusicBrainzDisabled,
            PocketMusic.Texts.ShellTexts.MusicBrainzKept, PocketMusic.Texts.ShellTexts.MusicBrainzSearchAgain, PocketMusic.Texts.ShellTexts.MusicBrainzKeep,
            PocketMusic.Texts.ShellTexts.MusicBrainzEnable, PocketMusic.Texts.ShellTexts.MusicBrainzCoverOff, PocketMusic.Texts.ShellTexts.MusicBrainzStatusLabel,
            PocketMusic.Texts.ShellTexts.MusicBrainzRecordingLabel, PocketMusic.Texts.ShellTexts.MusicBrainzReleaseLabel, PocketMusic.Texts.ShellTexts.MusicBrainzCoverLabel,
        };

        Assert.That(all, Has.None.Contain('—'));
        Assert.That(all, Has.None.Contain('!'));
    }

    [AvaloniaTest]
    public async Task TheSheetOfTheNowPlayingViewModel_ReadsTheStateOfTheTrack()
    {
        await using var shell = ShellHarness.Create();
        var actions = new FakeEnrichment { Status = new EnrichmentStatus(1, EnrichmentOutcome.Found, "OK Computer (1997)", []) };
        var model = new NowPlayingViewModel(shell.Session, shell.NowPlaying.Favorite, shell.Navigator, shell.Queue, shell.Facts, shell.Haptics, shell.Menu, shell.Announcer, enrichment: actions);

        var info = await model.LoadTrackInfoAsync(5);

        Assert.That(info.MusicBrainz, Is.Not.Null);
        Assert.That(info.MusicBrainz!.TrackId, Is.EqualTo(5));
        Assert.That(MusicBrainzRow.StateText(info.MusicBrainz.Status), Is.EqualTo("Найдено"));
    }
}
