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
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Upgrades;

namespace PocketMusic.Settings;

public sealed class SoulseekSettingsViewModel(SoulseekSession session, DownloadCoordinator downloads, SoulseekMarks? marks = null, INavigator? navigator = null)
    : ObservableObject
{
    internal SoulseekSession Session => session;

    /// <summary>
    /// «Отметки Soulseek»: the tracks the owner asked to find in better quality.
    /// </summary>
    internal SoulseekMarks? Marks => marks;

    internal void OpenMarks() => navigator?.Open(new SoulseekMarksRef());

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

    internal Task ForgetAsync() => ApplyAsync(async () =>
    {
        await session.ForgetAsync();
        await downloads.RefreshSoulseekJobsAsync();
    });

    internal Task EnableAsync() => ApplyAsync(() => downloads.SetSoulseekAsync(!session.Preferences.Enabled));

    internal Task ShareAsync(bool enabled, bool confirmed = false) => ApplyAsync(() => session.SetShareAsync(enabled, confirmed));

    internal Task LimitsAsync(int slots, int speed) => ApplyAsync(() => session.SetLimitsAsync(slots, speed));

    internal Task RetryAsync() => ApplyAsync(async () =>
    {
        try
        {
            await session.RetryAsync();
        }
        catch (IOException) when (session.Status == SoulseekAccountStatus.SecretUnavailable)
        {
            // The status says it.
        }
        catch (IOException)
        {
            Message = Strings.Settings_SoulseekUnreachable;
        }
    });

    // Only a lost connection is the fault of the network; the sign-in tells one by its result. What throws here failed on the phone.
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
            Message = Strings.SettingsFailed;
        }
        finally
        {
            Busy = false;
        }
    }
}

/// <summary>
/// The name and the password of Soulseek with the sign-in, seen while nobody is signed in, and what came of it.
/// </summary>
internal sealed class SoulseekSignInForm : StackPanel
{
    private readonly SoulseekSettingsViewModel _model;
    private readonly TextBlock _newAccount, _message;
    private readonly TextBox _name, _password;
    private readonly Button _enter, _retry;
    private CancellationTokenSource _lifetime = new();

    /// <summary>
    /// Creates the form.
    /// </summary>
    /// <param name="model">
    /// The Soulseek settings.
    /// </param>
    /// <param name="takesFocus">
    /// Whether the keyboard opens with the page.
    /// </param>
    internal SoulseekSignInForm(SoulseekSettingsViewModel model, bool takesFocus)
    {
        _model = model;
        Name = "SoulseekSignInForm";
        Spacing = 12;
        var session = model.Session;
        // Soulseek has no sign-up page: the first sign-in with a free name creates the account, which nobody would guess.
        _newAccount = SettingsLayout.Text(Strings.Settings_SoulseekNewAccount, "Subhead");
        _newAccount.Name = "SoulseekNewAccount";
        _message = SettingsLayout.Text("");
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        _name = new TextBox { Name = "SoulseekName", PlaceholderText = Strings.Settings_SoulseekAccountName };
        _password = new TextBox { Name = "SoulseekPassword", PlaceholderText = Strings.Settings_SoulseekPassword, PasswordChar = '●' };
        AutomationProperties.SetName(_name, _name.PlaceholderText);
        AutomationProperties.SetName(_password, _password.PlaceholderText);
        uint attempt = 0;
        _enter = SettingsLayout.Button(Strings.Settings_SoulseekSignIn, async () =>
        {
            var current = ++attempt;
            var secret = _password.Text ?? "";
            await model.SignInAsync(_name.Text ?? "", secret, _lifetime.Token);
            if (current == attempt && session.SignedIn)
                _password.Text = "";
        }, "primary");
        _enter.Name = "SoulseekSignIn";
        if (takesFocus)
            _name.FocusOnOpen();
        _name.SubmitWith(_enter);
        _password.SubmitWith(_enter);
        _retry = SettingsLayout.Button(Strings.Settings_SoulseekRetry, () =>
        {
            if (session.SignedIn)
                _ = model.RetryAsync();
            else
                _enter.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        });
        Children.AddRange([_newAccount, _name, _password, _enter, _message, _retry]);
        _name.TextChanging += (_, _) => Render();
        _password.TextChanging += (_, _) => Render();
        AttachedToVisualTree += async (_, _) =>
        {
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new();
            }
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            await session.Ready;
            if (string.IsNullOrEmpty(_name.Text))
                _name.Text = session.Preferences.Name;
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
            _lifetime.Cancel();
            _password.Text = "";
        };
        Render();

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();
    }

    private void Render()
    {
        var session = _model.Session;
        var enabled = session.Preferences.Enabled;
        _message.Text = _model.Message;
        _message.IsVisible = !string.IsNullOrEmpty(_model.Message);
        _newAccount.IsVisible = _name.IsVisible = _password.IsVisible = _enter.IsVisible = enabled && !session.SignedIn;
        _name.IsEnabled = _password.IsEnabled = !_model.Busy;
        _enter.IsEnabled = !_model.Busy && !string.IsNullOrWhiteSpace(_name.Text) && !string.IsNullOrEmpty(_password.Text);
        _retry.IsVisible = enabled && !_model.Busy && (session.Status is SoulseekAccountStatus.ConnectionLost or SoulseekAccountStatus.SecretUnavailable ||
            _model.Message == Strings.Settings_SoulseekUnreachable);
        _retry.IsEnabled = session.SignedIn || _enter.IsEnabled;
        IsVisible = Children.Any(child => child.IsVisible);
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
        var status = SettingsLayout.Text("");
        var form = new SoulseekSignInForm(model, takesFocus: true);
        var signOut = new SettingsRow(Strings.Settings_SoulseekSignOut, activate: () => _ = model.SignOutAsync());
        // The other way out when the password store of the system is gone for good.
        var forget = new SettingsRow(Strings.Settings_SoulseekForget, activate: ConfirmForget) { Name = "SoulseekForget" };
        var enabled = SettingsLayout.Toggle("Soulseek", () => _ = model.EnableAsync());
        var share = ShareRow(model);
        var sharing = SettingsLayout.Text("", "Subhead");
        var slots = new SettingsRow(SlotsLabel, activate: () => ShowLimits(slots: true));
        var speed = new SettingsRow(SpeedLabel, activate: () => ShowLimits(slots: false));
        status.Margin = sharing.Margin = new Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 12);
        List<Control> cards = [new SettingsCard(enabled, status, signOut, forget), form, new SettingsCard(share, sharing, slots, speed)];
        SettingsRow? marks = null;
        if (model.Marks is not null)
            cards.Add(new SettingsCard(marks = new SettingsRow(UpgradeTexts.Marks, Strings.SettingsOpen, model.OpenMarks)
            {
                Name = "SoulseekMarksRow", Description = UpgradeTexts.MarksHint, PlaceValueBelowLabel = true, OpensPage = true,
            }));
        Content = SettingsLayout.CardPage("Soulseek", [.. cards]);

        ViewLifetime.While(this, () =>
        {
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            if (model.Marks is { } shown)
                shown.Changed += MarksChanged;
            Render();
            // Both are read once after the start of the app.
            _ = RenderWhenReadAsync();
        }, () =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
            if (model.Marks is { } shown)
                shown.Changed -= MarksChanged;
        });
        Render();

        async Task RenderWhenReadAsync()
        {
            await session.Ready;
            if (model.Marks is { } shown)
                await shown.Ready;
            Render();
        }

        void MarksChanged() => Dispatcher.UIThread.Post(Render);

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();

        void Render()
        {
            var preferences = session.Preferences;
            enabled.IsOn = preferences.Enabled;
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
                SoulseekAccountStatus.SecretUnavailable => Strings.Settings_SoulseekSecretUnavailable,
                SoulseekAccountStatus.Idle => Strings.Settings_SoulseekIdle,
                _ => Strings.Settings_SoulseekSignedOut,
            };
            var unreadable = session.Status == SoulseekAccountStatus.SecretUnavailable;
            signOut.IsVisible = preferences.Enabled && session.SignedIn && !unreadable;
            forget.IsVisible = preferences.Enabled && unreadable;
            forget.IsEnabled = !model.Busy;
            enabled.IsEnabled = signOut.IsEnabled = !model.Busy;
            slots.IsEnabled = speed.IsEnabled = preferences.Enabled && session.SignedIn && !model.Busy;
            if (marks is not null && model.Marks is { Ready.IsCompletedSuccessfully: true } shown)
                marks.Value = UpgradeTexts.MarksValue(shown.Enabled, shown.StoppedForYield);
        }

        void ConfirmForget()
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var confirm = SettingsLayout.Button(Strings.Settings_SoulseekForgetConfirm, () =>
            {
                host.TryCloseTop();
                _ = model.ForgetAsync();
            }, "primary");
            confirm.Name = "SoulseekForgetConfirm";
            host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Settings_SoulseekForget), SettingsLayout.Text(Strings.Settings_SoulseekForgetText),
                SettingsLayout.Answers(confirm, SettingsLayout.Button(Strings.Settings_SoulseekNotNow, () => host.TryCloseTop(), "secondary"))));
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

    /// <summary>
    /// «Отдавать коллекцию»: the first time it asks with what others will see.
    /// </summary>
    internal static SettingsRow ShareRow(SoulseekSettingsViewModel model)
    {
        var session = model.Session;
        SettingsRow? share = null;
        share = SettingsLayout.Toggle(ShareLabel, () =>
        {
            if (session.Preferences.Share || session.Preferences.ShareConfirmed)
                _ = model.ShareAsync(!session.Preferences.Share);
            else if (share!.FindAncestorOfType<SheetHost>() is { } host)
                ShowShareConfirmation(host, model);
        });
        share.Name = "SoulseekShare";
        share.Description = ShareHint;
        ViewLifetime.While(share, () =>
        {
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            _ = RenderWhenReadAsync();
        }, () =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
        });
        Render();
        return share;

        async Task RenderWhenReadAsync()
        {
            await session.Ready;
            Render();
        }

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();

        void Render()
        {
            share!.IsOn = session.Preferences.Share;
            share.IsEnabled = session.Preferences.Enabled && session.SignedIn && !model.Busy;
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
        var confirm = new Button { Name = "SoulseekConfirmShare", Content = Strings.Settings_SoulseekConfirmShare, IsEnabled = false };
        confirm.Classes.Add("primary");
        var cancel = SettingsLayout.Button(Strings.Settings_SoulseekNotNow, () => host.TryCloseTop(), "secondary");
        var buttons = SettingsLayout.Answers(confirm, cancel);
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
