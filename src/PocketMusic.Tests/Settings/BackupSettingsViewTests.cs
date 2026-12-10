using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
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
        var page = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            Assert.That(Row(page, "Библиотека и плейлисты").Description, Is.EqualTo("Ещё не было"));
            Assert.That(Row(page, "История и профиль").Description, Is.EqualTo("Ещё не было"));
            Assert.That(Row(page, "Папка копий").Value, Is.EqualTo("Music/\u2060PocketMusic/.backup"));
            Assert.That(Row(page, "Сделать сейчас").IsEnabled, Is.True);
            Assert.That(Row(page, "Версия").Value, Is.EqualTo("0.2.0 (200)"));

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
        var page = new SettingsView(fixture.Model);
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
        var page = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(page);
        try
        {
            var running = fixture.Model.MakeBackupAsync();
            await fixture.Model.MakeBackupAsync();
            Assert.That(fixture.Backup.Calls, Is.EqualTo(1));
            Assert.That(Row(page, "Сделать сейчас").Value, Is.EqualTo("Создаётся копия…"));
            window.Content = new Border();
            fixture.Backup.Status[0] = new BackupPartStatus(SnapshotPart.Open, null, Success, BackupCodes.NoSpace);
            fixture.Backup.Pending.SetResult(new("test", new(false, BackupCodes.NoSpace), new(false, BackupCodes.Disabled)));
            await running;
            Assert.That(fixture.Backup.Calls, Is.EqualTo(1));
            var returned = new SettingsView(fixture.Model);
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
        var page = new SettingsView(fixture.Model);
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
        var page = new SettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            Click((Button)Row(page, "Восстановить").FocusTarget);
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Копий не найдено в Music/\u2060PocketMusic/.backup"));
            fixture.Restore.HasSnapshots = true;
            Click((Button)Row(page, "Восстановить").FocusTarget);
            Assert.That(fixture.Restore.Opens, Is.EqualTo(2));

            Click((Button)Row(page, "Экспорт диагностики").FocusTarget);
            Assert.That(Names(host), Does.Contain("Убрать пути и имена каналов, переключатель, включён"));
            Click((Button)Row(host, "Убрать пути и имена каналов").FocusTarget);
            Click(ButtonNamed(host, "Поделиться"));
            Assert.That(fixture.Diagnostics.Calls, Is.EqualTo(new[] { false }));
            Assert.That(host.IsOpen, Is.False);
        }
        finally { window.Close(); }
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
