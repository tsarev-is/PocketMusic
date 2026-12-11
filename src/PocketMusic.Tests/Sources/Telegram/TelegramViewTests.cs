using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.Sources.Telegram;

public sealed class TelegramViewTests
{
    private static readonly TelegramChannel Channel = TelegramFixture.Channel();

    [AvaloniaTest]
    public async Task TheFirstStepAsksForTheDataOfTheAppAndContinueWaitsForBothFields()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        var page = new TelegramSettingsView(new TelegramSettingsViewModel(fixture.Session));
        var window = DesignTestApp.Show(page);
        try
        {
            Assert.That(Text(page, "TelegramStatus"), Is.EqualTo("Не выполнен вход"));
            Assert.That(page.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "TelegramOpenSite" && b.IsEffectivelyVisible &&
                AutomationProperties.GetName(b) == "Открыть my.telegram.org"), Is.True);
            Assert.That(page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains("my.telegram.org") == true), Is.True);
            var proceed = Find<Button>(page, "TelegramContinue");
            Assert.That(proceed.IsEnabled, Is.False);
            Find<TextBox>(page, "TelegramApiId").Text = "12345";
            Dispatcher.UIThread.RunJobs();
            Assert.That(proceed.IsEnabled, Is.False);
            Find<TextBox>(page, "TelegramApiHash").Text = TelegramFixture.ApiHash;
            Dispatcher.UIThread.RunJobs();
            Assert.That(proceed.IsEnabled, Is.True);

            Click(proceed);
            await DownloadHarness.WaitUntilAsync(() => Visible(page, "TelegramPhone"), "the phone step");
            Assert.That(Visible(page, "TelegramApiId"), Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AWrongCodeIsExplainedAndTheCodeStepStays()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        fixture.Wire.SignIn = _ => throw new TelegramException(TelegramProblem.CodeInvalid, "PHONE_CODE_INVALID");
        var page = new TelegramSettingsView(new TelegramSettingsViewModel(fixture.Session));
        var window = DesignTestApp.Show(page);
        try
        {
            Find<TextBox>(page, "TelegramCode").Text = "00000";
            Dispatcher.UIThread.RunJobs();
            Click(Find<Button>(page, "TelegramSubmitCode"));
            await DownloadHarness.WaitUntilAsync(() => Text(page, "TelegramMessage") == "Неверный код. Проверьте сообщение от Telegram", "the error");
            Assert.That(Visible(page, "TelegramCode"), Is.True);
            Assert.That(Visible(page, "TelegramResend"), Is.False);

            fixture.Wire.SignIn = _ => throw new TelegramException(TelegramProblem.CodeExpired, "PHONE_CODE_EXPIRED");
            Click(Find<Button>(page, "TelegramSubmitCode"));
            await DownloadHarness.WaitUntilAsync(() => Text(page, "TelegramMessage") == "Код устарел", "the expired code");
            Assert.That(Visible(page, "TelegramResend"), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AWaitAtSignInCountsDownAndKeepsTheButtonsOffAtDoubleFontSize()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        fixture.Wire.SendCode = _ => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_720", TimeSpan.FromMinutes(12));
        var page = new TelegramSettingsView(new TelegramSettingsViewModel(fixture.Session));
        var window = DesignTestApp.Show(page, font: new DesignControlTests.Font(2));
        try
        {
            Find<TextBox>(page, "TelegramPhone").Text = "+79000000000";
            Dispatcher.UIThread.RunJobs();
            Click(Find<Button>(page, "TelegramSendCode"));
            await DownloadHarness.WaitUntilAsync(() => Text(page, "TelegramWait") == "Telegram просит подождать 12 мин перед следующей попыткой", "the wait");
            Assert.That(Find<Button>(page, "TelegramSendCode").IsEnabled, Is.False);

            fixture.Library.Time.Advance(TimeSpan.FromMinutes(3));
            await DownloadHarness.WaitUntilAsync(() => Text(page, "TelegramWait") == "Telegram просит подождать 9 мин перед следующей попыткой", "the countdown");

            window.UpdateLayout();
            var wait = Find<TextBlock>(page, "TelegramWait");
            Assert.That(wait.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(wait.TextLayout.TextLines.Count, Is.GreaterThan(1), "the text wraps at 200 %");
            Assert.That(wait.Bounds.Width, Is.LessThanOrEqualTo(window.Width));

            fixture.Library.Time.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(1));
            await DownloadHarness.WaitUntilAsync(() => !Visible(page, "TelegramWait"), "the end of the wait");
            Assert.That(Find<Button>(page, "TelegramSendCode").IsEnabled, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SignOutAsksInASheetAndBackKeepsTheSession()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var page = new TelegramSettingsView(new TelegramSettingsViewModel(fixture.Session));
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(Text(page, "TelegramStatus"), Is.EqualTo("Вход выполнен · Владелец"));
            var signOut = Find<SettingsRow>(page, "TelegramSignOut");
            Click((Button)signOut.FocusTarget);
            Assert.That(host.IsOpen, Is.True);
            Assert.That(host.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Выйти из Telegram?"), Is.True);
            host.TryCloseTop();
            Assert.That(host.IsOpen, Is.False);
            Assert.That(fixture.Session.SignedIn, Is.True);
            Assert.That(fixture.Wire.Calls, Does.Not.Contain("logout"));

            fixture.Wire.LogOut = () => throw new TelegramException(TelegramProblem.Unreachable, "SocketException");
            Click((Button)signOut.FocusTarget);
            Click(host.GetVisualDescendants().OfType<Button>().Last(b => b.Name == "TelegramConfirmSignOut"));
            await DownloadHarness.WaitUntilAsync(() => Text(page, "TelegramMessage")?.StartsWith("Сессия удалена с телефона", StringComparison.Ordinal) == true,
                "the local sign-out");
            Assert.That(fixture.Session.SignedIn, Is.False);
            Assert.That(Text(page, "TelegramMessage"), Does.Not.Contain("→").And.Not.Contain("—"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnEndedSessionOffersToSignInAgain()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var session = fixture.Restart();
        await session.Ready;
        fixture.Wire.Resume = () => throw new TelegramException(TelegramProblem.SessionEnded, "SESSION_REVOKED");
        Assert.ThrowsAsync<TelegramException>(() => new TelegramFeed(session, fixture.Library.Writer, fixture.Library.Log.For<TelegramFeed>())
            .ChannelsAsync(CancellationToken.None));
        var page = new TelegramSettingsView(new TelegramSettingsViewModel(session));
        var window = DesignTestApp.Show(page);
        try
        {
            Assert.That(Text(page, "TelegramStatus"), Is.EqualTo("Сессия завершена"));
            Click(Find<Button>(page, "TelegramSignInAgain"));
            await DownloadHarness.WaitUntilAsync(() => Visible(page, "TelegramPhone"), "the phone step");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task MyChannelsShowsSkeletonsThenTheEmptyState()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var answer = new TaskCompletionSource<IReadOnlyList<TelegramChannel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = fixture.Feed;
        var model = new TelegramChannelsViewModel(feed, fixture.Library.Time);
        fixture.Wire.ChannelsLater = () => answer.Task;
        var view = new TelegramChannelsView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await Task.Delay(50);
            Assert.That(Visible(view, "TelegramChannelsLoading"), Is.False, "no skeleton before 150 ms");
            fixture.Library.Time.Advance(TimeSpan.FromMilliseconds(150));
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "TelegramChannelsLoading"), "the skeleton");
            answer.SetResult([]);
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "TelegramChannelsEmpty"), "the empty state");
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Нет каналов"), Is.True);
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.Text == "Подпишитесь на музыкальные каналы в Telegram, и они появятся здесь"), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AFailedListKeepsTheSelectionAndAGoneChannelCanBeRemoved()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var kept = TelegramFixture.Channel(1, "Оставшийся");
        var gone = TelegramFixture.Channel(2, "Удалённый");
        await fixture.SelectAsync(kept, gone);
        fixture.Wire.Channels = () => throw new TelegramException(TelegramProblem.Unreachable, "SocketException");
        var model = new TelegramChannelsViewModel(fixture.Feed, fixture.Library.Time);
        var view = new TelegramChannelsView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "TelegramChannelsFailed"), "the error");
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Не удалось загрузить каналы. Проверьте сеть"), Is.True);
            Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Повторить") && b.IsEffectivelyVisible), Is.True);
            Assert.That(Visible(view, "TelegramSelected1") && Visible(view, "TelegramSelected2"), Is.True, "the selection stays");

            fixture.Wire.Channels = () => [kept, TelegramFixture.Channel(3, "Новый")];
            await model.LoadAsync(CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var row = Find<SettingsRow>(view, "TelegramSelected2");
            Assert.That(row.Description, Is.EqualTo("Канал недоступен"));
            Assert.That(row.Opacity, Is.LessThan(1));
            Assert.That(Find<SettingsRow>(view, "TelegramChannel3").IsOn, Is.False);
            Assert.That(Find<SettingsRow>(view, "TelegramChannel1").IsOn, Is.True);
            Click(row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TelegramDeselect"));
            await DownloadHarness.WaitUntilAsync(() => fixture.Session.Preferences.Channels.Count == 1, "the channel removed");
            Assert.That(fixture.Session.Preferences.Channels.Single().Id, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task NewMessagesWaitBehindShowSoVisibleRowsDoNotMove()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel);
        // Message 1 is a RAR archive, then audio messages 2, 3, 4; later 5 and 6 come.
        var newest = 4;
        fixture.Wire.Search = (channel, _, filter, minId, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music
            ? Enumerable.Range(Math.Max(minId, 1) + 1, newest - Math.Max(minId, 1)).Reverse()
                .Select(id => TelegramFixture.Audio(channel, id, title: "Трек " + id)).ToList()
            : minId == 0 ? [TelegramFixture.Audio(channel, 1, performer: null, title: null, seconds: null, mime: "application/x-rar-compressed",
                fileName: "album.rar", audioAttribute: false)] : []);
        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        var view = new TelegramChannelView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Rows(view).Count == 4, "the feed");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.That(Rows(view)[3].Label(), Is.EqualTo("album"));
            Assert.That(Rows(view)[3].Value, Is.EqualTo("Формат не поддерживается"));
            Assert.That(Rows(view)[3].FocusTarget, Is.Not.InstanceOf<Button>());
            Assert.That(Rows(view)[0].Label(), Is.EqualTo("Трек 4"));
            Assert.That(Rows(view)[0].Value, Is.EqualTo("Скачать"));
            Assert.That(Rows(view)[0].FocusTarget, Is.InstanceOf<Button>(), "the whole row is the press");
            Assert.That(Rows(view)[0].Description, Does.Contain("новое").And.Contain("MP3 ≈320"));
            Assert.That(Visible(view, "TelegramShowNew"), Is.False);

            newest = 6;
            await model.RefreshAsync(CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            Assert.That(Rows(view), Has.Count.EqualTo(4), "nothing moves under the finger");
            Assert.That(Visible(view, "TelegramShowNew"), Is.True);
            Assert.That(AutomationProperties.GetName(Find<Button>(view, "TelegramShowNew")), Is.EqualTo("Новые: 2 · Показать"));

            Click(Find<Button>(view, "TelegramShowNew"));
            Dispatcher.UIThread.RunJobs();
            Assert.That(Rows(view), Has.Count.EqualTo(6));
            Assert.That(Visible(view, "TelegramShowNew"), Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task WithoutANetworkTheSavedFeedShowsWithItsAgeAndAnEmptyChannelSaysSo()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel);
        fixture.Wire.Search = (channel, _, filter, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(
            filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, 1)] : []);
        await fixture.Feed.RefreshAsync(Channel, CancellationToken.None);
        fixture.Library.Time.Advance(TimeSpan.FromHours(3));
        fixture.Network.IsConnected = false;

        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        var view = new TelegramChannelView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Text(view, "TelegramFeedNote") == "Обновлено 3 ч назад · нет сети", "the offline note");
            Assert.That(Rows(view), Has.Count.EqualTo(1));
        }
        finally
        {
            window.Close();
        }

        var empty = TelegramFixture.Channel(5, "Пустой");
        fixture.Network.IsConnected = true;
        fixture.Wire.Search = (_, _, _, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>([]);
        var emptyView = new TelegramChannelView(new TelegramChannelViewModel(empty, fixture.Feed, fixture.Network, fixture.Library.Time));
        window = DesignTestApp.Show(emptyView);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Visible(emptyView, "TelegramFeedEmpty"), "the empty channel");
            Assert.That(emptyView.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "В канале пока нет музыки"), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AFeedSwitchedOffShowsTheSavedFeedWithTheWayToTheSetting()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Services.SetTelegramFeedEnabled(false);
        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        var view = new TelegramChannelView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Text(view, "TelegramFeedNote") == "Обновление ленты отключено", "the note");
            Assert.That(Visible(view, "TelegramFeedSettings"), Is.True);
            Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("search", StringComparison.Ordinal)), Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ASearchWithoutResultsOffersToSearchEverywhere()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        string? everywhere = null;
        var view = new TelegramChannelView(model);
        model.SearchEverywhereRequested += text => everywhere = text;
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "TelegramFeedEmpty"), "the feed");
            await model.SearchAsync("Город золотой", CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            Assert.That(Visible(view, "TelegramNothingFound"), Is.True);
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "В этом канале ничего не найдено"), Is.True);
            view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Искать во всех источниках")).Command!.Execute(null);
            Assert.That(everywhere, Is.EqualTo("Город золотой"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ARefreshInTheBackgroundShowsItsRowsBehindShowWithoutRebuildingTheVisibleOnes()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel);
        var newest = 4;
        fixture.Wire.Search = (channel, _, filter, minId, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music
            ? Enumerable.Range(minId + 1, newest - minId).Reverse().Select(id => TelegramFixture.Audio(channel, id, title: "Трек " + id)).ToList()
            : []);
        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        var view = new TelegramChannelView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Rows(view).Count == 4, "the feed");
            var before = Rows(view);

            // The background refresh has its own feed object; the open screen hears of it through the session.
            newest = 6;
            await fixture.Feed.RefreshAsync(Channel, CancellationToken.None);
            await DownloadHarness.WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return Visible(view, "TelegramShowNew");
            }, "the new rows");
            Assert.That(AutomationProperties.GetName(Find<Button>(view, "TelegramShowNew")), Is.EqualTo("Новые: 2 · Показать"));
            var after = Rows(view);
            Assert.That(after, Has.Count.EqualTo(4));
            Assert.That(after.Zip(before).All(pair => ReferenceEquals(pair.First, pair.Second)), Is.True,
                "the banner changed, the visible rows kept their controls");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnEarlierSearchThatAnswersLateNeverReplacesTheLatestOne()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (channel, query, filter, _, _) =>
        {
            if (filter != TelegramFilter.Music || query.Length == 0)
                return [];
            if (query == "первый")
            {
                // An answer that ignores the cancel and comes after the second search.
                await slow.Task;
                return [TelegramFixture.Audio(channel, 1, title: "Первый")];
            }
            return [TelegramFixture.Audio(channel, 2, title: "Второй")];
        };
        var model = new TelegramChannelViewModel(Channel, fixture.Feed, fixture.Network, fixture.Library.Time);
        var view = new TelegramChannelView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "TelegramFeedEmpty"), "the feed");
            var first = model.SearchAsync("первый", CancellationToken.None);
            await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Count(call => call.StartsWith("search", StringComparison.Ordinal)) >= 1,
                "the first search");
            await model.SearchAsync("второй", CancellationToken.None);
            slow.SetResult();
            await first;
            Dispatcher.UIThread.RunJobs();

            Assert.That(model.Results!.Select(entry => entry.Track.Title), Is.EqualTo(new[] { "Второй" }));
            Assert.That(Rows(view).Select(row => row.Label()), Is.EqualTo(new[] { "Второй" }));
            Assert.That(model.Searching, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    // The realized rows of the virtualized list, top to bottom.
    private static List<SettingsRow> Rows(Control view)
    {
        var list = Find<ItemsControl>(view, "TelegramFeedRows");
        list.UpdateLayout();
        return list.GetVisualDescendants().OfType<SettingsRow>().Where(row => row.IsEffectivelyVisible)
            .OrderBy(row => row.TranslatePoint(default, list)?.Y ?? 0).ToList();
    }

    private static T Find<T>(Control view, string name) where T : Control =>
        view.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static string? Text(Control view, string name) => Find<TextBlock>(view, name) is { IsEffectivelyVisible: true } block ? block.Text : null;

    private static bool Visible(Control view, string name) =>
        view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsEffectivelyVisible);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}

internal static class SettingsRowText
{
    internal static string? Label(this SettingsRow row) => row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text;
}
