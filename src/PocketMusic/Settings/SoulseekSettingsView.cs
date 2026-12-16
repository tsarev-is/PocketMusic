using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

public sealed class SoulseekSettingsViewModel(SoulseekSession session, DownloadCoordinator downloads) : ObservableObject
{
    internal SoulseekSession Session => session;
    private bool _busy;
    private string? _message;

    internal bool Busy { get => _busy; private set => SetProperty(ref _busy, value); }
    internal string? Message { get => _message; private set => SetProperty(ref _message, value); }

    internal Task SignInAsync(string name, string password, CancellationToken token) => ApplyAsync(async () =>
    {
        var result = await session.SignInAsync(name, password, token);
        Message = result switch
        {
            SoulseekSignIn.Created => Strings.Settings_SoulseekCreated,
            SoulseekSignIn.InvalidUsername => Strings.Settings_SoulseekInvalidName,
            SoulseekSignIn.WrongPassword => Strings.Settings_SoulseekWrongPassword,
            SoulseekSignIn.Unreachable => Strings.Settings_SoulseekUnreachable,
            _ => null,
        };
        if (result is SoulseekSignIn.Connected or SoulseekSignIn.Created)
            await downloads.RefreshSoulseekJobsAsync();
    });

    internal Task SignOutAsync() => ApplyAsync(async () =>
    {
        await session.SignOutAsync();
        await downloads.RefreshSoulseekJobsAsync();
    });

    internal Task EnableAsync() => ApplyAsync(() => downloads.SetSoulseekAsync(!session.Preferences.Enabled));

    internal Task ShareAsync(bool enabled, bool confirmed = false) => ApplyAsync(() => session.SetShareAsync(enabled, confirmed));

    internal Task LimitsAsync(int slots, int speed) => ApplyAsync(() => session.SetLimitsAsync(slots, speed));

    internal Task RetryAsync() => ApplyAsync(() => session.RetryAsync());

    private async Task ApplyAsync(Func<Task> action)
    {
        if (Busy)
            return;
        Busy = true;
        Message = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Message = Strings.Settings_SoulseekUnreachable;
        }
        finally
        {
            Busy = false;
        }
    }
}

public sealed class SoulseekSettingsView : UserControl
{
    private static string ShareLabel => Strings.Settings_SoulseekShare;
    private static string ShareHint => Strings.Settings_SoulseekShareHint;
    private static string SlotsLabel => Strings.Settings_SoulseekSlots;
    private static string SpeedLabel => Strings.Settings_SoulseekSpeed;

    public SoulseekSettingsView(SoulseekSettingsViewModel model)
    {
        var session = model.Session;
        var lifetime = new CancellationTokenSource();
        var status = SettingsLayout.Text("");
        var message = SettingsLayout.Text("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        // Soulseek has no sign-up page: the first sign-in with a free name creates the account, which nobody would guess.
        var newAccount = SettingsLayout.Text(Strings.Settings_SoulseekNewAccount, "Subhead");
        newAccount.Name = "SoulseekNewAccount";
        var name = new TextBox { Name = "SoulseekName", PlaceholderText = Strings.Settings_SoulseekAccountName };
        var password = new TextBox { Name = "SoulseekPassword", PlaceholderText = Strings.Settings_SoulseekPassword, PasswordChar = '●' };
        AutomationProperties.SetName(name, name.PlaceholderText);
        AutomationProperties.SetName(password, password.PlaceholderText);
        uint attempt = 0;
        var enter = SettingsLayout.Button(Strings.Settings_SoulseekSignIn, async () =>
        {
            var current = ++attempt;
            var secret = password.Text ?? "";
            await model.SignInAsync(name.Text ?? "", secret, lifetime.Token);
            if (current == attempt && session.SignedIn)
                password.Text = "";
        }, "primary");
        enter.Name = "SoulseekSignIn";
        name.FocusOnOpen();
        name.SubmitWith(enter);
        password.SubmitWith(enter);
        var retry = SettingsLayout.Button(Strings.Settings_SoulseekRetry, () =>
        {
            if (session.SignedIn)
                _ = model.RetryAsync();
            else
                enter.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        });
        var signOut = new SettingsRow(Strings.Settings_SoulseekSignOut, activate: () => _ = model.SignOutAsync());
        var enabled = SettingsLayout.Toggle("Soulseek", () => _ = model.EnableAsync());
        var share = SettingsLayout.Toggle(ShareLabel, () =>
        {
            if (session.Preferences.Share || session.Preferences.ShareConfirmed)
                _ = model.ShareAsync(!session.Preferences.Share);
            else if (this.FindAncestorOfType<SheetHost>() is { } host)
                ShowShareConfirmation(host, model);
        });
        share.Name = "SoulseekShare";
        share.Description = ShareHint;
        var sharing = SettingsLayout.Text("", "Subhead");
        var slots = new SettingsRow(SlotsLabel, activate: () => ShowLimits(slots: true));
        var speed = new SettingsRow(SpeedLabel, activate: () => ShowLimits(slots: false));
        status.Margin = sharing.Margin = new Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 12);
        Content = SettingsLayout.CardPage("Soulseek", new SettingsCard(enabled, status, signOut), newAccount, name, password, enter, message, retry,
            new SettingsCard(share, sharing, slots, speed));

        name.TextChanging += (_, _) => Render();
        password.TextChanging += (_, _) => Render();
        AttachedToVisualTree += async (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                lifetime.Dispose();
                lifetime = new();
            }
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            await session.Ready;
            if (string.IsNullOrEmpty(name.Text))
                name.Text = session.Preferences.Name;
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
            lifetime.Cancel();
            password.Text = "";
        };
        Render();

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();

        void Render()
        {
            var preferences = session.Preferences;
            enabled.IsOn = preferences.Enabled;
            share.IsOn = preferences.Share;
            slots.Value = preferences.Slots.ToString(System.Globalization.CultureInfo.InvariantCulture);
            speed.Value = preferences.Speed == 0 ? Strings.Settings_SoulseekNoLimit : Loc.Format(Strings.Settings_SoulseekSpeedValue, preferences.Speed);
            sharing.IsVisible = preferences.Share;
            sharing.Text = session.SharingUnavailable ? Strings.Settings_SoulseekSharingUnavailable :
                session.SharingActive ? Strings.Settings_SoulseekSharingActive : Strings.Settings_SoulseekSharingInactive;
            status.Text = !preferences.Enabled ? Strings.Settings_SoulseekOff : session.Status switch
            {
                SoulseekAccountStatus.Connected => Loc.Format(Strings.Settings_SoulseekConnected, preferences.Name),
                SoulseekAccountStatus.Connecting => Strings.Settings_SoulseekConnecting,
                SoulseekAccountStatus.ConnectionLost => Strings.Settings_SoulseekConnectionLost,
                SoulseekAccountStatus.Idle => Strings.Settings_SoulseekIdle,
                _ => Strings.Settings_SoulseekSignedOut,
            };
            message.Text = model.Message;
            message.IsVisible = !string.IsNullOrEmpty(model.Message);
            var showLogin = preferences.Enabled && !session.SignedIn;
            newAccount.IsVisible = name.IsVisible = password.IsVisible = enter.IsVisible = showLogin;
            signOut.IsVisible = preferences.Enabled && session.SignedIn;
            name.IsEnabled = password.IsEnabled = enabled.IsEnabled = signOut.IsEnabled = !model.Busy;
            share.IsEnabled = slots.IsEnabled = speed.IsEnabled = preferences.Enabled && session.SignedIn && !model.Busy;
            enter.IsEnabled = !model.Busy && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrEmpty(password.Text);
            retry.IsVisible = preferences.Enabled && !model.Busy && (session.Status == SoulseekAccountStatus.ConnectionLost ||
                model.Message == Strings.Settings_SoulseekUnreachable);
            retry.IsEnabled = session.SignedIn || enter.IsEnabled;
        }

        void ShowLimits(bool slots)
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var current = session.Preferences;
            var title = slots ? SlotsLabel : SpeedLabel;
            var value = new NumericUpDown
            {
                Minimum = slots ? 1 : 100, Maximum = slots ? 5 : int.MaxValue, Increment = slots ? 1 : 100,
                ShowButtonSpinner = false, FormatString = "0", Value = slots ? current.Slots : current.Speed == 0 ? 500 : current.Speed,
            };
            AutomationProperties.SetName(value, slots ? title : Loc.Format(Strings.Settings_SoulseekSpeedName, title));
            var save = SettingsLayout.Button(Strings.Settings_SoulseekSave, async () =>
            {
                if (value.Value is not { } selected)
                    return;
                await model.LimitsAsync(slots ? (int)selected : current.Slots, slots ? current.Speed : (int)selected);
                host.TryCloseTop();
            }, "primary");
            value.TemplateApplied += (_, e) =>
            {
                if (e.NameScope.Find<TextBox>("PART_TextBox") is not { } field) return;
                AutomationProperties.SetName(field, AutomationProperties.GetName(value));
                TextInputOptions.SetReturnKeyType(field, TextInputReturnKeyType.Done);
                field.FocusOnOpen();
            };
            // NumericUpDown first commits the number and handles Enter itself if the input is invalid.
            value.KeyDown += (_, e) =>
            {
                if (e.Key != Avalonia.Input.Key.Enter || !save.IsEffectivelyEnabled) return;
                e.Handled = true;
                save.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            };
            var body = new StackPanel { Spacing = 8, Children = { value } };
            if (!slots)
                body.Children.Add(new SettingsRow(Strings.Settings_SoulseekNoLimit, activate: async () =>
                {
                    await model.LimitsAsync(current.Slots, 0);
                    host.TryCloseTop();
                }));
            host.Show(new BottomSheet(SettingsLayout.Heading(title), body, save));
        }
    }

    internal static BottomSheet ShowShareConfirmation(SheetHost host, SoulseekSettingsViewModel model)
    {
        var stop = new CancellationTokenSource();
        var count = SettingsLayout.Text("");
        count.Name = "SoulseekShareSummary";
        var skeletons = new StackPanel { Spacing = 8, Children = { new Skeleton { Width = 128, Height = 14, HorizontalAlignment = HorizontalAlignment.Left },
            new Skeleton { Width = 88, Height = 14, HorizontalAlignment = HorizontalAlignment.Left } } };
        AutomationProperties.SetAccessibilityView(skeletons, AccessibilityView.Raw);
        var folder = SettingsLayout.Text(Strings.Settings_SoulseekLibraryFolder, "Headline");
        var body = new StackPanel { Spacing = 12, Children =
        {
            folder, skeletons, count,
            SettingsLayout.Text(Strings.Settings_SoulseekPeersSee),
            SettingsLayout.Text(Strings.Settings_SoulseekSharingWifi),
        } };
        var confirm = new Button { Name = "SoulseekConfirmShare", Content = Strings.Settings_SoulseekConfirmShare, IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        confirm.Classes.Add("primary");
        var cancel = SettingsLayout.Button(Strings.Settings_SoulseekNotNow, () => host.TryCloseTop(), "link");
        var buttons = new StackPanel { Spacing = 4, Children = { confirm, cancel } };
        var sheet = new BottomSheet(SettingsLayout.Heading(ShareLabel), body, buttons);
        confirm.Click += async (_, _) =>
        {
            confirm.IsEnabled = false;
            host.TryCloseTop();
            await model.ShareAsync(true, confirmed: true);
        };
        host.Closed += Closed;
        host.Show(sheet);
        _ = CountAsync();
        return sheet;

        async Task CountAsync()
        {
            try
            {
                var summary = await model.Session.ShareSummaryAsync(stop.Token);
                if (stop.IsCancellationRequested)
                    return;
                count.Text = $"{Nouns.File.Count(summary.Files)} · {SettingsText.Size(summary.Bytes)}";
                AutomationProperties.SetAccessibilityView(folder, AccessibilityView.Raw);
                AutomationProperties.SetName(count, Loc.Format(Strings.Settings_SoulseekShareSummaryName, Nouns.File.Count(summary.Files), SettingsText.Size(summary.Bytes)));
                confirm.IsEnabled = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                count.Text = Strings.Settings_SoulseekCountFailed;
            }
            finally
            {
                skeletons.IsVisible = false;
            }
        }

        void Closed(BottomSheet closing)
        {
            if (closing != sheet)
                return;
            host.Closed -= Closed;
            stop.Cancel();
            stop.Dispose();
        }
    }
}
