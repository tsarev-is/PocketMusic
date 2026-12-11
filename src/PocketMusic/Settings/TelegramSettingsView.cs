using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// «Настройки → Источники → Telegram»: the sign-in by the data of the app, the phone number, the code and the cloud password, then the
/// channels, the switches and «Выйти».
/// </summary>
/// <param name="session">
/// The account.
/// </param>
/// <param name="navigator">
/// Opens «Мои каналы» after the sign-in.
/// </param>
public sealed class TelegramSettingsViewModel(TelegramSession session, INavigator? navigator = null) : ObservableObject
{
    private bool _busy;
    private string? _message;
    private TelegramLoginResult? _last;

    internal TelegramSession Session => session;

    internal bool Busy
    {
        get => _busy;
        private set => SetProperty(ref _busy, value);
    }

    /// <summary>
    /// What went wrong at the last step, or what the owner must do after «Выйти» without a network.
    /// </summary>
    internal string? Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    /// <summary>
    /// The outcome of the last step: «Код устарел» offers «Отправить код ещё раз».
    /// </summary>
    internal TelegramLoginResult? Last
    {
        get => _last;
        private set => SetProperty(ref _last, value);
    }

    internal Task SubmitAppDataAsync(string apiId, string apiHash, CancellationToken token) =>
        StepAsync(() => session.SubmitAppDataAsync(apiId, apiHash, token));

    internal Task SubmitPhoneAsync(string phone, CancellationToken token) => StepAsync(() => session.SubmitPhoneAsync(phone, token));

    internal Task SubmitCodeAsync(string code, CancellationToken token) => StepAsync(() => session.SubmitCodeAsync(code, token));

    internal Task SubmitPasswordAsync(string password, CancellationToken token) => StepAsync(() => session.SubmitPasswordAsync(password, token));

    internal Task ResendAsync(CancellationToken token) => StepAsync(() => session.ResendCodeAsync(token));

    internal void ChangePhone()
    {
        Clear();
        session.RestartLogin();
    }

    internal void ChangeAppData()
    {
        Clear();
        session.ChangeAppData();
    }

    internal Task SetGlobalSearchAsync(bool enabled) => session.SetGlobalSearchAsync(enabled);

    internal Task SetBackgroundRefreshAsync(bool enabled) => session.SetBackgroundRefreshAsync(enabled);

    internal void OpenChannels() => navigator?.Open(new SettingsTelegramChannelsRef());

    /// <summary>
    /// «Выйти» after the confirmation.
    /// </summary>
    /// <returns>
    /// A task that completes when the phone forgot the session.
    /// </returns>
    internal async Task SignOutAsync()
    {
        if (Busy)
            return;
        Busy = true;
        Clear();
        try
        {
            var outcome = await session.SignOutAsync();
            Message = outcome == TelegramSignOut.LocalOnly ? TelegramTexts.SignedOutLocally : null;
        }
        finally
        {
            Busy = false;
        }
    }

    private void Clear()
    {
        Message = null;
        Last = null;
    }

    private async Task StepAsync(Func<Task<TelegramLoginResult>> step)
    {
        if (Busy)
            return;
        Busy = true;
        Message = null;
        try
        {
            var result = await step();
            Last = result;
            Message = result switch
            {
                TelegramLoginResult.AppDataRejected => TelegramTexts.AppDataRejected,
                TelegramLoginResult.PhoneInvalid => TelegramTexts.PhoneInvalid,
                TelegramLoginResult.CodeInvalid => TelegramTexts.CodeInvalid,
                TelegramLoginResult.CodeExpired => TelegramTexts.CodeExpired,
                TelegramLoginResult.PasswordInvalid => TelegramTexts.PasswordInvalid(session.PasswordHint),
                TelegramLoginResult.Unreachable => TelegramTexts.Unreachable,
                _ => null,
            };
            if (result == TelegramLoginResult.Done)
                OpenChannels();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Message = TelegramTexts.Unreachable;
        }
        finally
        {
            Busy = false;
        }
    }
}

/// <summary>
/// The page of the Telegram account.
/// </summary>
public sealed class TelegramSettingsView : UserControl
{
    /// <summary>
    /// Builds the page.
    /// </summary>
    /// <param name="model">
    /// The model.
    /// </param>
    public TelegramSettingsView(TelegramSettingsViewModel model)
    {
        var session = model.Session;
        var lifetime = new CancellationTokenSource();
        var status = SettingsLayout.Text("", "Headline");
        status.Name = "TelegramStatus";
        var message = SettingsLayout.Text("");
        message.Name = "TelegramMessage";
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var wait = SettingsLayout.Text("");
        wait.Name = "TelegramWait";
        AutomationProperties.SetLiveSetting(wait, AutomationLiveSetting.Polite);

        // The data of the app.
        var appHint = SettingsLayout.Text(TelegramTexts.AppDataHint, "Subhead");
        var apiId = Field("TelegramApiId", TelegramTexts.ApiId);
        var apiHash = Field("TelegramApiHash", TelegramTexts.ApiHash);
        var site = SettingsLayout.TextAction(TelegramTexts.OpenSite, () => _ = OpenSiteAsync());
        site.Name = "TelegramOpenSite";
        var proceed = SettingsLayout.Button(TelegramTexts.Continue, () => _ = model.SubmitAppDataAsync(apiId.Text ?? "", apiHash.Text ?? "", lifetime.Token), "primary");
        proceed.Name = "TelegramContinue";
        var appData = Panel(appHint, site, apiId, apiHash, proceed);

        // The phone number.
        var phone = Field("TelegramPhone", TelegramTexts.Phone);
        var phoneHint = SettingsLayout.Text(TelegramTexts.PhoneHint, "Subhead");
        var sendCode = SettingsLayout.Button(TelegramTexts.SendCode, () => _ = model.SubmitPhoneAsync(phone.Text ?? "", lifetime.Token), "primary");
        sendCode.Name = "TelegramSendCode";
        var changeApp = SettingsLayout.TextAction(TelegramTexts.ChangeAppData, model.ChangeAppData);
        var phoneStep = Panel(phone, phoneHint, sendCode, changeApp);

        // The code.
        var code = Field("TelegramCode", TelegramTexts.Code);
        var submitCode = SettingsLayout.Button(TelegramTexts.SignIn, () => _ = model.SubmitCodeAsync(code.Text ?? "", lifetime.Token), "primary");
        submitCode.Name = "TelegramSubmitCode";
        var resend = SettingsLayout.TextAction(TelegramTexts.ResendCode, () =>
        {
            code.Text = "";
            _ = model.ResendAsync(lifetime.Token);
        });
        resend.Name = "TelegramResend";
        var changePhone = SettingsLayout.TextAction(TelegramTexts.ChangePhone, model.ChangePhone);
        var codeStep = Panel(code, submitCode, resend, changePhone);

        // The cloud password: kept only in the field, and the field is cleared when the page closes.
        var passwordNote = SettingsLayout.Text(TelegramTexts.PasswordNote, "Subhead");
        var hint = SettingsLayout.Text("", "Subhead");
        hint.Name = "TelegramPasswordHint";
        var password = Field("TelegramPassword", TelegramTexts.Password);
        password.PasswordChar = '●';
        var submitPassword = SettingsLayout.Button(TelegramTexts.SignIn, async () =>
        {
            var secret = password.Text ?? "";
            await model.SubmitPasswordAsync(secret, lifetime.Token);
            if (session.SignedIn)
                password.Text = "";
        }, "primary");
        submitPassword.Name = "TelegramSubmitPassword";
        var passwordStep = Panel(passwordNote, hint, password, submitPassword);

        // A session another client ended.
        var again = SettingsLayout.Button(TelegramTexts.SignInAgain, () =>
        {
            model.ChangePhone();
        }, "primary");
        again.Name = "TelegramSignInAgain";

        // Signed in.
        var channels = new SettingsRow(TelegramTexts.Channels, PocketMusic.Resources.Strings.SettingsOpen, model.OpenChannels) { Name = "TelegramChannels" };
        var global = SettingsView.Toggle(TelegramTexts.GlobalSearch, () => _ = model.SetGlobalSearchAsync(!session.Preferences.GlobalSearch));
        global.Name = "TelegramGlobalSearch";
        global.Description = TelegramTexts.GlobalSearchHint;
        var background = SettingsView.Toggle(TelegramTexts.BackgroundRefresh,
            () => _ = model.SetBackgroundRefreshAsync(!session.Preferences.BackgroundRefresh));
        background.Name = "TelegramBackgroundRefresh";
        background.Description = TelegramTexts.BackgroundRefreshHint;
        SettingsRow signOut = null!;
        signOut = new SettingsRow(TelegramTexts.SignOut, activate: () => ConfirmSignOut()) { Name = "TelegramSignOut" };
        var ready = Panel(channels, global, background, signOut);

        Content = SettingsLayout.Page(TelegramTexts.Title, status, wait, message, appData, phoneStep, codeStep, passwordStep, again, ready);

        // The countdown of a wait ticks on the clock of the session.
        var ticking = false;
        ITimer ticker = null!;
        ticker = session.Clock.CreateTimer(_ => Dispatcher.UIThread.Post(Render), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        foreach (var box in new[] { apiId, apiHash, phone, code, password })
            box.TextChanged += (_, _) => Render();
        AttachedToVisualTree += (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                lifetime.Dispose();
                lifetime = new();
            }
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
            ticker.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ticking = false;
            lifetime.Cancel();
            password.Text = "";
            code.Text = "";
        };
        Render();

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();

        void Render()
        {
            var step = session.Step;
            var left = session.WaitLeft;
            var signedIn = session.SignedIn;
            status.Text = signedIn ? TelegramTexts.Ready(session.Preferences.AccountName)
                : session.Status == TelegramStatus.SessionEnded ? TelegramTexts.SessionEnded : TelegramTexts.SignedOut;
            appData.IsVisible = step == TelegramLoginStep.AppData;
            phoneStep.IsVisible = step == TelegramLoginStep.Phone && session.Status != TelegramStatus.SessionEnded;
            codeStep.IsVisible = step == TelegramLoginStep.Code;
            passwordStep.IsVisible = step == TelegramLoginStep.Password;
            again.IsVisible = session.Status == TelegramStatus.SessionEnded;
            ready.IsVisible = signedIn;
            hint.Text = TelegramTexts.Hint(session.PasswordHint);
            hint.IsVisible = hint.Text.Length > 0;
            resend.IsVisible = model.Last == TelegramLoginResult.CodeExpired;

            // A wait asked by Telegram: a countdown, and nothing of the sign-in is sent until it ends.
            wait.Text = left is { } term ? signedIn ? TelegramTexts.Asked(term) : TelegramTexts.LoginWait(term) : "";
            wait.IsVisible = left is not null;
            if (left is null == ticking)
            {
                ticking = left is not null;
                var period = ticking ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan;
                ticker.Change(period, period);
            }

            message.Text = model.Message;
            message.IsVisible = !string.IsNullOrEmpty(model.Message);
            var idle = !model.Busy && left is null;
            proceed.IsEnabled = idle && TelegramSession.IsAppDataComplete(apiId.Text, apiHash.Text);
            sendCode.IsEnabled = idle && !string.IsNullOrWhiteSpace(phone.Text);
            submitCode.IsEnabled = idle && !string.IsNullOrWhiteSpace(code.Text);
            submitPassword.IsEnabled = idle && !string.IsNullOrEmpty(password.Text);
            resend.IsEnabled = idle;
            again.IsEnabled = !model.Busy;
            signOut.IsEnabled = !model.Busy;
            global.IsOn = session.Preferences.GlobalSearch;
            background.IsOn = session.Preferences.BackgroundRefresh;
        }

        void ConfirmSignOut()
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var confirm = SettingsLayout.Button(TelegramTexts.SignOut, () =>
            {
                host.TryCloseTop();
                _ = model.SignOutAsync();
            }, "primary");
            confirm.Name = "TelegramConfirmSignOut";
            confirm.HorizontalAlignment = HorizontalAlignment.Stretch;
            var cancel = SettingsLayout.Button(TelegramTexts.Cancel, () => host.TryCloseTop());
            cancel.Name = "TelegramCancelSignOut";
            cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
            host.Show(new BottomSheet(SettingsLayout.Heading(TelegramTexts.SignOutTitle), SettingsLayout.Text(TelegramTexts.SignOutText),
                new StackPanel { Spacing = 4, Children = { confirm, cancel } }), signOut.FocusTarget);
        }

        async Task OpenSiteAsync()
        {
            // The site opens in the external browser; the app sends nothing itself.
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
                await launcher.LaunchUriAsync(new Uri(TelegramTexts.SiteAddress));
        }
    }

    private static TextBox Field(string name, string label)
    {
        var box = new TextBox { Name = name, PlaceholderText = label };
        AutomationProperties.SetName(box, label);
        return box;
    }

    private static StackPanel Panel(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.AddRange(children);
        return panel;
    }
}
