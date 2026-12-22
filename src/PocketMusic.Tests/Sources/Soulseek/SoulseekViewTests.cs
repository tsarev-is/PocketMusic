using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Sources.Soulseek;

public sealed class SoulseekViewTests
{
    [AvaloniaTest]
    public async Task RejectedPasswordKeepsTheEnteredNameAndShowsTheSignInError()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.Session.Ready;
        fixture.Wire.LoginResult = SoulseekLoginResult.WrongPassword;
        fixture.BuildRunner();

        var page = new SoulseekSettingsView(new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator));
        var window = DesignTestApp.Show(page);
        try
        {
            var fields = page.GetVisualDescendants().OfType<TextBox>().ToList();
            var name = fields.Single(field => field.Name == "SoulseekName");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(name.IsFocused, Is.True);
            name.Text = "fake-owner";
            fields.Single(field => field.Name == "SoulseekPassword").Text = "fake-pass";
            Assert.That(page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SoulseekSignIn").IsEnabled, Is.True);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await DownloadHarness.WaitUntilAsync(() => page.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => label.Text?.StartsWith("Неверный пароль Soulseek", StringComparison.Ordinal) == true), "login error");
            Assert.That(name.Text, Is.EqualTo("fake-owner"));
            Assert.That(fixture.Secrets.Values, Is.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SignInFormSaysThatTheFirstSignInCreatesTheAccount()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.Session.Ready;
        fixture.Wire.LoginResult = SoulseekLoginResult.Created;
        fixture.BuildRunner();

        var page = new SoulseekSettingsView(new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator));
        var window = DesignTestApp.Show(page);
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var hint = page.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Name == "SoulseekNewAccount");
            Assert.That(hint.IsEffectivelyVisible, Is.True);
            Assert.That(hint.Text, Does.Contain("учётная запись создастся при первом входе"));

            var fields = page.GetVisualDescendants().OfType<TextBox>().ToList();
            fields.Single(field => field.Name == "SoulseekName").Text = "fake-owner";
            fields.Single(field => field.Name == "SoulseekPassword").Text = "fake-pass";
            page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SoulseekSignIn")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await DownloadHarness.WaitUntilAsync(() => fixture.Session.SignedIn, "sign-in");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.That(hint.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ASignInOrSignOutThatCouldNotBeSavedDoesNotBlameTheNetwork()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        fixture.BuildRunner();
        fixture.Session.SetForeground(true);
        var model = new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator);
        Task FullPhoneAsync(string change) => fixture.Library.Writer.ExecuteAsync(c => c.Execute(
            $"CREATE TRIGGER full_phone_{change} BEFORE {change} ON source_account BEGIN SELECT RAISE(ABORT, 'full'); END"));

        await FullPhoneAsync("INSERT");
        await model.SignInAsync("fake-owner", "secret-password", default);
        Assert.That(model.Message, Is.EqualTo(PocketMusic.Resources.Strings.SettingsFailed), "sign in");

        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER full_phone_INSERT"));
        await fixture.SignInAsync();
        await FullPhoneAsync("UPDATE");
        await FullPhoneAsync("DELETE");
        await model.SignOutAsync();
        Assert.That(model.Message, Is.EqualTo(PocketMusic.Resources.Strings.SettingsFailed), "sign out");
    }

    [AvaloniaTest]
    public async Task ALimitThatCouldNotBeSavedDoesNotBlameTheNetwork()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var model = new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator);
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TRIGGER full_phone BEFORE UPDATE ON source_account BEGIN SELECT RAISE(ABORT, 'full'); END"));

        await model.LimitsAsync(fixture.Session.Preferences.Slots + 1, 0);

        Assert.That(model.Message, Is.EqualTo(PocketMusic.Resources.Strings.SettingsFailed));
    }

    [AvaloniaTest]
    public async Task DoneAppliesTheTypedLimit()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var page = new SoulseekSettingsView(new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator));
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            var slots = page.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Label == "Одновременные отдачи");
            Click((Button)slots.FocusTarget);
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var box = host.Current!.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(box.IsFocused, Is.True);
            Assert.That(box.Bounds.Height, Is.GreaterThanOrEqualTo(48));
            Assert.That(TextInputOptions.GetReturnKeyType(box), Is.EqualTo(TextInputReturnKeyType.Done));
            box.Text = "4";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await DownloadHarness.WaitUntilAsync(() => !host.IsOpen, "saved limit");
            Assert.That(fixture.Session.Preferences.Slots, Is.EqualTo(4));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ShareRowStartsOffAndOnlyConfirmationChangesIt()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();

        var model = new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator);
        var page = new SoulseekSettingsView(model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            var row = page.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "SoulseekShare");
            Assert.That(row.IsOn, Is.False);
            Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.Contain("Некоторые пиры не отдают файлы"));
            Click((Button)row.FocusTarget);
            Assert.That(host.IsOpen, Is.True);
            Assert.That(row.IsOn, Is.False);
            host.TryCloseTop();
            Assert.That(row.IsOn, Is.False);
            Assert.That(fixture.Session.Preferences.ShareConfirmed, Is.False);

            Click((Button)row.FocusTarget);
            var confirm = host.GetVisualDescendants().OfType<Button>().Last(b => b.Name == "SoulseekConfirmShare" && b.IsEffectivelyVisible);
            await DownloadHarness.WaitUntilAsync(() => confirm.IsEnabled, "share summary");
            Assert.That(host.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Name == "SoulseekShareSummary" &&
                label.Text?.Contains("0 файлов", StringComparison.Ordinal) == true), Is.True);
            Click(confirm);
            await DownloadHarness.WaitUntilAsync(() => row.IsOn, "confirmed share switch");
            Assert.That(fixture.Session.Preferences.ShareConfirmed, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PeerFolderShowsLoadingUnavailableAndEmptyStatesThenAudioRows()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var result = new TaskCompletionSource<IReadOnlyList<SoulseekFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Folder = (_, _, token) => result.Task.WaitAsync(token);

        var hit = SoulseekFixture.Hit();
        using var token = new CancellationTokenSource();
        var model = new SoulseekFolderViewModel(hit, fixture.Search, null!);
        var view = new SoulseekFolderView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Assert.That(Visible(view, "SoulseekFolderLoading"), Is.True);
            result.SetException(new TimeoutException());
            await DownloadHarness.WaitUntilAsync(() => Visible(view, "SoulseekFolderUnavailable"), "folder error");
            Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Повторить")), Is.True);

            fixture.Wire.Folder = (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([new("image.jpg", 100)]);
            await model.LoadAsync(token.Token);
            Assert.That(Visible(view, "SoulseekFolderEmpty"), Is.True);
            Assert.That(view.GetVisualDescendants().OfType<SettingsRow>(), Is.Empty);

            fixture.Wire.Folder = (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([hit.File, new("cover.jpg", 100)]);
            await model.LoadAsync(token.Token);
            var rows = view.GetVisualDescendants().OfType<SettingsRow>().ToArray();
            Assert.That(AutomationProperties.GetName(rows.Single(row => row.FocusTarget is Button).FocusTarget),
                Does.Contain("1. Title").And.Contain("MP3 320"));
            Assert.That(AutomationProperties.GetName(rows.Single(row => row.FocusTarget is not Button).FocusTarget),
                Does.Contain("cover.jpg"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AFileThatCannotBeQueued_SaysSo()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var hit = SoulseekFixture.Hit();
        fixture.Wire.Folder = (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([hit.File]);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        await using var services = new ServiceCollection().AddSingleton(messages).BuildServiceProvider();
        var original = App.Services;
        App.Services = services;
        // Without the actions of the downloads every press fails.
        var view = new SoulseekFolderView(new SoulseekFolderViewModel(hit, fixture.Search, null!));
        var window = DesignTestApp.Show(view);
        try
        {
            await DownloadHarness.WaitUntilAsync(() => view.GetVisualDescendants().OfType<SettingsRow>().Any(), "the file");
            Click((Button)view.GetVisualDescendants().OfType<SettingsRow>().Single().FocusTarget);
            await DownloadHarness.WaitUntilAsync(() => messages.Current is not null, "the message");
            Assert.That(messages.Current!.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        }
        finally
        {
            window.Close();
            App.Services = original;
        }
    }

    private static bool Visible(Control view, string name) =>
        view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsEffectivelyVisible);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
