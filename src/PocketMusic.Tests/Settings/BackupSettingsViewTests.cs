using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Settings;

public sealed class BackupSettingsViewTests
{
    private static readonly DateTimeOffset Success = new(2026, 12, 9, 3, 12, 0, TimeSpan.Zero);

    [AvaloniaTest]
    public void FreshInstallAndSuccessfulBackupsShowBothStatuses()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        var page = new BackupSettingsView(fixture.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            Assert.That(Row(page, "Библиотека и плейлисты").Description, Is.EqualTo("Ещё не было"));
            Assert.That(Row(page, "История и профиль").Description, Is.EqualTo("Ещё не было"));
            Assert.That(Row(page, "Папка копий").Value, Is.EqualTo("Music/\u2060PocketMusic/.backup"));
            Assert.That(Row(page, "Сделать сейчас").IsEnabled, Is.True);
            var about = new AboutSettingsView(fixture.Model);
            window.Content = about;
            window.UpdateLayout();
            Assert.That(Row(about, "Версия").Value, Is.EqualTo("0.2.0 (85880f0d)"));
            window.Content = page;
            window.UpdateLayout();

            fixture.Backup.SetPassword("abcdefghij", "abcdefghij");
            fixture.Backup.Status = [ new(SnapshotPart.Open, Success, Success, null), new(SnapshotPart.Private, Success, Success, null) ];
            _ = fixture.Model.RefreshBackupAsync();
            Assert.That(Row(page, "Библиотека и плейлисты").Description, Is.EqualTo("Последняя: Сегодня, 03:12"));
            Assert.That(Row(page, "История и профиль").Description, Is.EqualTo("Последняя: Сегодня, 03:12"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(BackupCodes.NoAccess, "Нет доступа к файлам", "Дать доступ")]
    [TestCase(BackupCodes.NoSpace, "Не хватает места", null)]
    [TestCase(BackupCodes.NeedPassword, "Нужен пароль закрытой копии", "Ввести пароль")]
    [TestCase(BackupCodes.IoError, "Ошибка записи", "Повторить")]
    [TestCase(BackupCodes.Disabled, null, null)]
    public void BackupFailuresKeepTheLastSuccessAndOfferTheRelevantAction(string code, string? reason, string? action)
    {
        using var fixture = new SettingsViewFixture();
        fixture.Clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        fixture.Backup.Status[1] = new BackupPartStatus(SnapshotPart.Private, Success, Success, code);
        var page = new BackupSettingsView(fixture.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            var status = Row(page, "История и профиль");
            Assert.That(status.Value, Is.Null);
            Assert.That(status.Description, Is.EqualTo(reason is null ? "Последняя: Сегодня, 03:12" : $"Последняя: Сегодня, 03:12 · {reason}"));
            Assert.That(Names(page).Count(name => name?.Contains("Задать пароль", StringComparison.Ordinal) == true), Is.EqualTo(1));
            var buttons = status.GetVisualDescendants().OfType<Button>().ToList();
            if (action is null) Assert.That(buttons, Is.Empty);
            else Assert.That(ButtonNamed(status, action).Focusable, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task StartingABackupTwiceJoinsOneRunAndFailureAppearsAfterReopening()
    {
        using var fixture = new SettingsViewFixture();
        fixture.Backup.Pending = new();
        var page = new BackupSettingsView(fixture.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            var progress = page.GetVisualDescendants().OfType<ProgressIndicator>().Single();
            List<string> announced = [];
            progress.Announced += announced.Add;
            Assert.That(progress.IsVisible, Is.False);
            var running = fixture.Model.MakeBackupAsync();
            await fixture.Model.MakeBackupAsync();
            Assert.That(fixture.Backup.Calls, Is.EqualTo(1));
            Assert.That(Row(page, "Сделать сейчас").Value, Is.EqualTo("Создаётся копия…"));
            ShellHarness.PumpUntil(() => AutomationProperties.GetName(progress) == "Создаётся копия…, 10%");
            Assert.That(progress.IsVisible, Is.True);
            Assert.That(announced, Is.EqualTo(new[] { "Создаётся копия…, Начато" }), "the start is said, not every step");
            window.Content = new Border();
            fixture.Backup.Status[0] = new BackupPartStatus(SnapshotPart.Open, null, Success, BackupCodes.NoSpace);
            fixture.Backup.Pending.SetResult(new("test", new(false, BackupCodes.NoSpace), new(false, BackupCodes.Disabled)));
            await running;
            Assert.That(fixture.Backup.Calls, Is.EqualTo(1));
            var returned = new BackupSettingsView(fixture.Model);
            window.Content = returned;
            window.UpdateLayout();
            Assert.That(Row(returned, "Библиотека и плейлисты").Description, Is.EqualTo("Ещё не было · Не хватает места"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void PasswordSheetKeepsSaveAboveTheKeyboardAndEnablesItForMatchingLowercasePasswords()
    {
        using var fixture = new SettingsViewFixture();
        var page = new BackupSettingsView(fixture.Model);
        var host = new SheetHost { Page = page, KeyboardInset = 270 };
        var window = new Window { Width = 360, Height = 640, Content = host };
        PocketMusic.DesignSystem.Typography.Apply(window.Resources, new DesignControlTests.Font(2));
        window.Show();
        try
        {
            Assert.That(Row(page, "Закрытая копия").Value, Is.EqualTo("Выключена · Задать пароль"));
            Click((Button)Row(page, "Закрытая копия").FocusTarget);
            window.UpdateLayout();
            var sheet = Visible<BottomSheet>(host).Last();
            var fields = Visible<TextBox>(sheet).ToArray();
            Assert.That(fields, Has.Length.EqualTo(2));
            Assert.That(fields[0].IsFocused, Is.True);
            Assert.That(fields.All(field => field.PasswordChar != '\0'), Is.True);
            Assert.That(VisibleText(sheet).Select(label => label.Text), Does.Contain("Забытый пароль не восстановить: без него закрытые копии восстановить нельзя"));
            var save = ButtonNamed(sheet, "Сохранить");
            Assert.That(sheet.Body.Extent.Height, Is.GreaterThan(sheet.Body.Viewport.Height));
            Assert.That(save.Bounds.Height, Is.GreaterThanOrEqualTo(48));
            Assert.That(save.TranslatePoint(default, window)!.Value.Y + save.Bounds.Height,
                Is.LessThanOrEqualTo(window.Bounds.Height - host.KeyboardInset));

            fields[0].Text = "abcdefg";
            fields[1].Text = "abcdefg";
            Dispatcher.UIThread.RunJobs();
            Assert.That(save.IsEnabled, Is.False);
            Assert.That(VisibleText(sheet).Select(label => label.Text), Does.Contain("Не меньше 8 символов"));
            fields[1].Text = "bcdefgh";
            Dispatcher.UIThread.RunJobs();
            Assert.That(VisibleText(sheet).Select(label => label.Text), Does.Not.Contain("Пароли не совпадают"));
            Assert.That(fields[0].Classes.Contains("error"), Is.False);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.That(fields[0].Classes.Contains("error"), Is.True);
            Assert.That(VisibleText(sheet).Select(label => label.Text), Does.Contain("Пароли не совпадают"));
            Assert.That(save.IsEnabled, Is.False);
            Click((Button)Row(sheet, "Показать пароль").FocusTarget);
            Assert.That(fields.All(field => field.PasswordChar == '\0'), Is.True);

            fields[0].Text = fields[1].Text = "abcdefghij";
            Dispatcher.UIThread.RunJobs();
            Assert.That(save.IsEnabled, Is.True);
            Click(save);
            ShellHarness.PumpUntil(() => !host.IsOpen);
            Assert.That(host.IsOpen, Is.False);
            Assert.That(Names(page), Does.Contain("Закрытая копия, переключатель, включён"));
            Assert.That(Names(page), Does.Contain("Сменить пароль, действие"));

            Click((Button)Row(page, "Закрытая копия").FocusTarget);
            Assert.That(fixture.Backup.EnabledChanges, Is.EqualTo(new[] { false }));
            Assert.That(Row(page, "История и профиль").Description, Is.EqualTo("Выключена"));
            Assert.That(host.IsOpen, Is.False);
            Click((Button)Row(page, "Закрытая копия").FocusTarget);
            Assert.That(fixture.Backup.EnabledChanges, Is.EqualTo(new[] { false, true }));
            Assert.That(host.IsOpen, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void RestoreAndDiagnosticActionsUseTheirPorts()
    {
        using var fixture = new SettingsViewFixture();
        var page = new BackupSettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Восстановить").FocusTarget);
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Копий не найдено в Music/\u2060PocketMusic/.backup"));
            fixture.Restore.HasSnapshots = true;
            Click((Button)Row(page, "Восстановить").FocusTarget);
            Assert.That(fixture.Restore.Opens, Is.EqualTo(2));

            var about = new AboutSettingsView(fixture.Model);
            host.Page = about;
            window.UpdateLayout();
            Click((Button)Row(about, "Диагностика").FocusTarget);
            Assert.That(Names(host), Does.Contain("Убрать пути и имена каналов, переключатель, включён"));
            Assert.That(VisibleText(host).Select(text => text.Text), Does.Contain("Последние завершения").And.Contain("Завершений не было"));
            Click((Button)Row(host, "Убрать пути и имена каналов").FocusTarget);
            var share = ButtonNamed(host, "Поделиться журналом");
            Assert.That(share.Content, Is.EqualTo("Поделиться журналом"));
            Click(share);
            Assert.That(fixture.Diagnostics.Calls, Is.EqualTo(new[] { false }));
            Assert.That(host.IsOpen, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void DiagnosticsListsTheLatestEndsOfTheAppWithReasonAndTime()
    {
        using var fixture = new SettingsViewFixture();
        var now = fixture.Clock.GetUtcNow();
        for (var index = 0; index < 7; index++)
            fixture.Diagnostics.Exits.Add(new(now.AddMinutes(-index), 1000 + index, PocketMusic.Core.Diagnostics.ProcessExit.ExitSelf, 255, null, 1, 1, 100));
        fixture.Diagnostics.Exits[1] = fixture.Diagnostics.Exits[1] with { Reason = PocketMusic.Core.Diagnostics.ProcessExit.Signaled, Status = 6 };
        fixture.Diagnostics.Exits[2] = fixture.Diagnostics.Exits[2] with { Time = now.AddDays(-1), Reason = PocketMusic.Core.Diagnostics.ProcessExit.Anr };
        var page = new AboutSettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Диагностика").FocusTarget);
            var lines = host.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Name == "DiagnosticsExits")
                .Children.OfType<TextBlock>().Select(text => text.Text).ToList();
            var clock = now.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            Assert.That(lines, Has.Count.EqualTo(1 + 5));
            Assert.That(lines[0], Is.EqualTo("Последние завершения"));
            Assert.That(lines[1], Is.EqualTo("сегодня, " + clock + " · Приложение закрылось само, код 255"));
            Assert.That(lines[2], Does.EndWith(" · Аварийное завершение, сигнал 6"));
            Assert.That(lines[3], Is.EqualTo("вчера, " + clock + " · Приложение не отвечало"));
            Assert.That(string.Concat(lines), Does.Not.Contain("—").And.Not.Contain("→"));
            Assert.That(ButtonNamed(host, "Поделиться журналом"), Is.Not.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheAboutPageOpensTheSiteOfTheAppInTheBrowser()
    {
        using var fixture = new SettingsViewFixture();
        var browser = new RecordingBrowser();
        var page = new AboutSettingsView(fixture.Model, browser);
        var window = DesignTestApp.Show(new SheetHost { Page = page });
        try
        {
            var site = Row(page, "Сайт");
            Assert.That(site.Value, Is.EqualTo("tsarev-is.github.io/PocketMusic"));
            Click((Button)site.FocusTarget);
            Assert.That(browser.Opened, Is.EqualTo(new[] { new Uri("https://tsarev-is.github.io/PocketMusic/") }));
        }
        finally { window.Close(); }
    }

    private sealed class RecordingBrowser : PocketMusic.Core.Platform.ISourceLinkLauncher
    {
        public List<Uri> Opened { get; } = [];

        public bool Works { get; init; } = true;

        public bool Open(Uri address)
        {
            Opened.Add(address);
            return Works;
        }
    }

    private sealed class Facts : PocketMusic.Core.Platform.ISystemFacts
    {
        public string Describe() => "Android 17 (API 37)\nNothing A069";
    }

    [AvaloniaTest]
    [TestCase(true, "Android")]
    [TestCase(false, "desktop")]
    public void AReportAboutABugOpensOnGitHubWithTheVersionAndTheDevice(bool phone, string part)
    {
        HostFeatures.Current = new(IsPhone: phone);
        using var fixture = new SettingsViewFixture();
        var browser = new RecordingBrowser();
        var page = new AboutSettingsView(fixture.Model, browser, new Facts());
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Сообщить об ошибке").FocusTarget);
            Assert.That(browser.Opened, Is.Empty, "the owner is told first that the report is public");
            Click(ButtonNamed(host, "Открыть GitHub"));
            Assert.That(Uri.UnescapeDataString(browser.Opened.Single().Query), Does.StartWith("?template=bug.yml&environment=Pocket Music " + fixture.Model.Version + ", " + part)
                .And.Contain("Android 17 (API 37)\nNothing A069"));
            Assert.That(host.IsOpen, Is.False);
        }
        finally
        {
            window.Close();
            HostFeatures.Current = new();
        }
    }

    [AvaloniaTest]
    public void AReportWithoutABrowserStaysOpenAndOffersTheLink()
    {
        using var fixture = new SettingsViewFixture();
        var page = new AboutSettingsView(fixture.Model, new RecordingBrowser { Works = false }, new Facts());
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Сообщить об ошибке").FocusTarget);
            Click(ButtonNamed(host, "Открыть GitHub"));
            var result = host.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "ReportResult");
            Assert.That((host.IsOpen, result.Text), Is.EqualTo((true, "Не удалось открыть браузер. Скопируйте ссылку и откройте её сами")));
            Click(ButtonNamed(host, "Скопировать ссылку"));
            Assert.That(result.Text, Is.EqualTo("Ссылка скопирована в буфер обмена"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ShareLabelTakesTheAccentLabelColorOnTheFilledButton()
    {
        using var fixture = new SettingsViewFixture();
        var page = new AboutSettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Диагностика").FocusTarget);
            var share = ButtonNamed(host, "Поделиться журналом");
            // The label is plain content, so the primary button style gives it Accent.Label (no TextBlock with Text.Primary).
            Assert.That(share.Content, Is.TypeOf<string>());
            Assert.That(share.TryFindResource("Accent.Label", share.ActualThemeVariant, out var accentLabel), Is.True);
            Assert.That(share.TryFindResource("Text.Primary", share.ActualThemeVariant, out var textPrimary), Is.True);
            Assert.That(accentLabel, Is.Not.EqualTo(textPrimary));
            Assert.That(share.Foreground, Is.EqualTo(accentLabel));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AnOpenDiagnosticsSheetShowsExitsRecordedAfterItOpened()
    {
        using var fixture = new SettingsViewFixture();
        var page = new AboutSettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Диагностика").FocusTarget);
            IReadOnlyList<string?> Lines() => host.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Name == "DiagnosticsExits")
                .Children.OfType<TextBlock>().Select(text => text.Text).ToList();
            Assert.That(Lines(), Does.Contain("Завершений не было"));

            // The startup recording finishes while the sheet is open, on its own thread.
            fixture.Diagnostics.Exits.Add(new(fixture.Clock.GetUtcNow(), 7, PocketMusic.Core.Diagnostics.ProcessExit.Signaled, 6, null, 1, 1, 100));
            Task.Run(fixture.Diagnostics.RaiseExitsChanged).Wait();
            Dispatcher.UIThread.RunJobs();

            Assert.That(Lines(), Does.Not.Contain("Завершений не было"));
            Assert.That(Lines().Last(), Does.EndWith(" · Аварийное завершение, сигнал 6"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheRestorePageShowsThatItChecksTheBackupsAndCanBeLeftMeanwhile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var model = new RestoreViewModel(RestoreRig.For(fixture).Service, NullLogger<RestoreViewModel>.Instance);
        Assert.That(await model.OpenLatestAsync(), Is.False);
        Assert.That(model.IsOpen, Is.False, "there is nothing to show");

        await fixture.Service.RunNowAsync();
        using var storage = new ManualResetEventSlim();
        fixture.Data.Files.ReadFailure = _ =>
        {
            storage.Wait(TimeSpan.FromSeconds(30));
            return null;
        };
        var window = DesignTestApp.Show(new PocketMusic.Views.RestoreView { DataContext = model });
        try
        {
            var opening = model.OpenLatestAsync();
            Dispatcher.UIThread.RunJobs();
            var progress = window.GetVisualDescendants().OfType<ProgressIndicator>().Single(p => p.Name == "Progress");
            Assert.That((model.IsOpen, progress.IsVisible, model.ProgressText), Is.EqualTo((true, true, PocketMusic.Resources.Strings.ExtractorChecking)));

            Assert.That(model.HandleBack(), Is.True);
            Assert.That(model.IsOpen, Is.False);
            Assert.That(await model.OpenLatestAsync(), Is.True, "the same check goes on");
            Assert.That(model.IsOpen, Is.True);

            storage.Set();
            Assert.That(await opening, Is.True);
            Dispatcher.UIThread.RunJobs();
            Assert.That(model.Snapshots, Has.Count.EqualTo(1));
            Assert.That((progress.IsVisible, model.ProgressText), Is.EqualTo((false, (string?)null)));
        }
        finally
        {
            storage.Set();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ABackupThatCannotBeReadNowIsNotCalledDamaged()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var model = new RestoreViewModel(RestoreRig.For(fixture).Service, NullLogger<RestoreViewModel>.Instance);
        var text = PocketMusic.Resources.Strings.DataSafety_NotReadable;

        fixture.Data.Files.ReadFailure = path => path.EndsWith(".pmbak", StringComparison.Ordinal) ? new IOException("the storage is busy") : null;
        await model.OpenLatestAsync();
        Assert.That(model.Warnings, Is.EqualTo(new[] { text }));
        Assert.That(model.Snapshots.Select(s => s.Label), Has.One.Contains(text));
        Assert.That(model.CanRestore, Is.False);

        // The access goes after the list was read: the files of the collection cannot be counted, which is no fault of the backup.
        fixture.Data.Files.ReadFailure = null;
        await model.OpenLatestAsync();
        await WaitAsync(() => model.CanRestore);
        fixture.Data.Library.Storage.HasCollectionAccess = false;
        var item = model.Selected;
        model.Selected = null;
        model.Selected = item;
        await WaitAsync(() => model.Warnings.Count > 0);
        Assert.That(model.Warnings, Is.EqualTo(new[] { text }));

        static async Task WaitAsync(Func<bool> done)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!done()) await Task.Delay(5, limit.Token);
        }
    }

    [AvaloniaTest]
    public async Task APrivatePartThatCannotBeReadNowIsNamedAloneAndIsNoDamage()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Files.ReadFailure = path => path.EndsWith(".pmenc", StringComparison.Ordinal) ? new IOException("the storage is busy") : null;
        var entry = fixture.Catalog.Scan(fixture.BackupDirectory).Single();

        Assert.That(SettingsText.SnapshotDetails(entry), Does.Contain(PocketMusic.Resources.Strings.DataSafety_PrivateNotReadable));
        Assert.That(SettingsText.SnapshotDetails(entry with { Open = null }), Does.Contain(PocketMusic.Resources.Strings.DataSafety_NotReadable)
            .And.Not.Contain(PocketMusic.Resources.Strings.DataSafety_Corrupt));

        var model = new RestoreViewModel(RestoreRig.For(fixture).Service, NullLogger<RestoreViewModel>.Instance);
        await model.OpenLatestAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!model.CanRestore) await Task.Delay(5, limit.Token);
        Assert.That(model.Warnings, Does.Contain(PocketMusic.Resources.Strings.DataSafety_PrivateNotReadable));
        Assert.That(model.Warnings, Does.Not.Contain(PocketMusic.Resources.Strings.DataSafety_NotReadable));
    }

    [AvaloniaTest]
    public async Task RestoreListPrefersTheNewestGoodPairAndShowsTimeSizeAndTrackCountForEach()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromMinutes(90));
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var model = new RestoreViewModel(rig.Service, NullLogger<RestoreViewModel>.Instance);
        Assert.That(await model.OpenLatestAsync(), Is.True);
        Assert.That(model.Selected!.Entry.Id, Is.EqualTo(rig.Latest().Id));
        Assert.That(model.Snapshots, Has.Count.EqualTo(2));
        Assert.That(model.Snapshots.Select(s => s.Label).Distinct().Count(), Is.EqualTo(2));
        foreach (var item in model.Snapshots)
        {
            var time = item.Entry.CreatedAt.ToLocalTime().ToString("HH:mm");
            Assert.That(item.Label, Does.Contain(time).And.Contain("3 трека").And.Contain("Б"));
        }
    }
}
